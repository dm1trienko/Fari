using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Fari;

internal sealed partial class GigaModels
{
    // Called solely by an explicit install request. Stage in the same folder
    // as the destination, publish only verified files via directory rename.
    internal async Task InstallAsync(string name, IProgress<double>? progress, CancellationToken token)
    {
        Model model = Snapshot(name);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            != System.Runtime.InteropServices.Architecture.X64)
            throw new PlatformNotSupportedException("Установщик GigaAM предназначен для Windows x64.");
        _ = Verified(Worker, WorkerHash);
        var packages = JsonSerializer.Deserialize<Runtime>(
            Verified(Path.Combine(root, "Speech", "TinyGiga-runtime.json"), RuntimeHash), Json)!;
        Directory.CreateDirectory(directory);
        using var lease = Acquire(write: true);
        if (Available(name)) { progress?.Report(1); return; }
        bool needRuntime = !File.Exists(Python(RuntimeDir)) || !Owned(RuntimeDir, RuntimeHash);
        string destination = ModelDir(model);
        long total = model.Files.Sum(a => a.Size) + (needRuntime ? packages.Python.Size + packages.Wheels.Sum(a => a.Size) : 0);
        long received = 0, last = 0;
        progress?.Report(0);
        void Count(int count)
        {
            received += count;
            if (received - last < 1024 * 1024) return;
            last = received;
            progress?.Report(0.94 * received / total);
        }
        string stage = Path.Combine(directory, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Fari-Windows/1");
        try
        {
            string runtime = needRuntime ? Path.Combine(stage, "runtime") : RuntimeDir;
            if (needRuntime)
            {
                Directory.CreateDirectory(runtime);
                await InstallRuntime(client, stage, runtime, packages, Count, token);
                await File.WriteAllTextAsync(Path.Combine(runtime, ".fari-model"), RuntimeHash, token);
            }
            string incoming = Path.Combine(stage, "model");
            Directory.CreateDirectory(incoming);
            foreach (Asset item in model.Files)
            {
                string url = $"https://huggingface.co/{model.Repository}/resolve/{model.Revision}/{item.Name}";
                await Download(client, item with { Url = url }, incoming, Count, token);
            }
            progress?.Report(0.95);
            // Exercise the real offline loader before replacing anything.
            await Probe(Command(runtime, Worker, "--mode", "file", "--model-dir", incoming, "--word-timestamps"), token);
            await File.WriteAllTextAsync(Path.Combine(incoming, ".fari-model"), model.Revision, token);
            token.ThrowIfCancellationRequested();
            Publish(incoming, destination, model.Revision, stage, "previous-model");
            try
            {
                if (needRuntime) Publish(runtime, RuntimeDir, RuntimeHash, stage, "previous-runtime");
            }
            catch
            {
                Directory.Move(destination, incoming);
                string previous = Path.Combine(stage, "previous-model");
                if (Directory.Exists(previous)) Directory.Move(previous, destination);
                throw;
            }
            progress?.Report(1);
        }
        finally { Clean(stage); }
    }

    private static void Publish(string fresh, string destination, string marker, string stage, string oldName)
    {
        string previous = Path.Combine(stage, oldName);
        if (Directory.Exists(destination))
        {
            CheckOwnership(destination, marker);
            Directory.Move(destination, previous);
        }
        try { Directory.Move(fresh, destination); }
        catch
        {
            if (Directory.Exists(previous)) Directory.Move(previous, destination);
            throw;
        }
    }

    private static void CheckOwnership(string path, string marker)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || !Owned(path, marker))
            throw new IOException("Эта папка не принадлежит установщику Fari.");
    }

    internal void Remove(string name, CancellationToken token)
    {
        Model model = Snapshot(name);
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(directory)) return;
        using var lease = Acquire(write: true);
        string folder = ModelDir(model);
        if (Directory.Exists(folder))
        {
            CheckOwnership(folder, model.Revision);
            Directory.Delete(folder, recursive: true);
        }
        if (Directory.Exists(RuntimeDir) && !Names.Any(n => Directory.Exists(ModelDir(Snapshot(n)))))
        {
            CheckOwnership(RuntimeDir, RuntimeHash);
            Directory.Delete(RuntimeDir, recursive: true);
        }
    }

    private static void Clean(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<string> Download(HttpClient client, Asset asset, string folder,
        Action<int> received, CancellationToken token)
    {
        if (Path.GetFileName(asset.Name) != asset.Name || asset.Url is null || !asset.Url.StartsWith("https://", StringComparison.Ordinal))
            throw new InvalidDataException("Проверь список компонентов GigaAM.");
        string file = Path.Combine(folder, asset.Name);
        await DownloadVerified(client, new Uri(asset.Url), file, asset.Size, asset.Sha256, received, token);
        return file;
    }

    // Keep progress monotonic if a CDN ignores Range and resends the file.
    // Never concatenate bytes belonging to different revisions or publish
    // a response before checking its exact size and SHA-256.
    internal static async Task DownloadVerified(HttpClient client, Uri uri, string file, long size,
        string checksum, Action<int> received, CancellationToken token)
    {
        await using var local = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        long reported = 0;
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // Refresh the short-lived signed redirect on each attempt.
                var target = uri.Host == "huggingface.co"
                    ? new UriBuilder(uri) { Query = $"download=true&fari={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}" }.Uri
                    : uri;
                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                if (local.Position > 0) request.Headers.Range = new(local.Position, null);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == System.Net.HttpStatusCode.PartialContent)
                {
                    var range = response.Content.Headers.ContentRange;
                    if (range?.From != local.Position || range.Length != size)
                        throw new InvalidDataException("Сервер вернул неверный фрагмент модели.");
                }
                else if (local.Position != 0)
                {
                    local.SetLength(0);
                    local.Position = 0;
                    _ = hash.GetHashAndReset();
                }
                await using var remote = await response.Content.ReadAsStreamAsync(token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                while (local.Position < size)
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(2));
                    int length = await remote.ReadAsync(buffer, timeout.Token);
                    if (length == 0) throw new EndOfStreamException("Загрузка модели прервалась.");
                    if (local.Position + length > size) throw new InvalidDataException("Неверный размер файла модели.");
                    await local.WriteAsync(buffer.AsMemory(0, length), token);
                    hash.AppendData(buffer, 0, length);
                    if (local.Position <= reported) continue;
                    received((int)(local.Position - reported));
                    reported = local.Position;
                }
                if (!hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(checksum)))
                    throw new InvalidDataException($"Файл {Path.GetFileName(file)} поврежден.");
                return;
            }
            catch (Exception error) when (!token.IsCancellationRequested && attempt < 2 &&
                error is HttpRequestException or IOException or OperationCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), token);
            }
        }
    }

    private static async Task UnpackTar(string path, string target, CancellationToken token)
    {
        await using var source = File.OpenRead(path);
        await using var gzip = new GZipStream(source, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gzip, target, false, token);
    }

    internal static async Task UnpackPackage(string file, string site, string stage, CancellationToken token)
    {
        // The pinned ANTLR release publishes only a pure-Python sdist. Copy its
        // importable package without executing setup.py or invoking a resolver.
        if (Path.GetFileName(file) == "antlr4-python3-runtime-4.9.3.tar.gz")
        {
            await UnpackTar(file, stage, token);
            string source = Path.Combine(stage, "antlr4-python3-runtime-4.9.3", "src");
            foreach (string folder in Directory.EnumerateDirectories(source))
                Directory.Move(folder, Path.Combine(site, Path.GetFileName(folder)));
        }
        else await ZipFile.ExtractToDirectoryAsync(file, site, false, token);
    }

    private static async Task InstallRuntime(HttpClient client, string stage, string runtime,
        Runtime packages, Action<int> received, CancellationToken token)
    {
        string archive = await Download(client, packages.Python, stage, received, token);
        await UnpackTar(archive, runtime, token);
        File.Delete(archive);
        string site = Path.Combine(runtime, "python", "Lib", "site-packages");
        foreach (var package in packages.Wheels)
        {
            string file = await Download(client, package, stage, received, token);
            await UnpackPackage(file, site, stage, token);
            File.Delete(file);
        }
        await Probe(Command(runtime, "-c", "import numpy,torch,torchaudio,omegaconf,soundfile,sentencepiece,transformers,safetensors,tqdm"), token);
    }

    private static async Task Probe(ProcessStartInfo command, CancellationToken token)
    {
        bool worker = command.ArgumentList.Contains("--model-dir");
        using var child = Process.Start(command) ?? throw new InvalidOperationException("Не удалось проверить GigaAM.");
        child.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        using var cancel = timeout.Token.Register(() => Stop(child));
        // This is the installer probe with closed stdin, never an audio job.
        // Keep only a bounded diagnostic for the exception, not a disk log.
        static async Task<string> Tail(StreamReader input)
        {
            var buffer = new char[2048];
            string tail = "";
            int n;
            while ((n = await input.ReadAsync(buffer.AsMemory())) > 0)
            {
                tail += new string(buffer, 0, n);
                if (tail.Length > buffer.Length) tail = tail[^buffer.Length..];
            }
            return tail.Trim();
        }
        var drainOut = Tail(child.StandardOutput);
        var drainErr = Tail(child.StandardError);
        await child.WaitForExitAsync();
        await Task.WhenAll(drainOut, drainErr);
        token.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested)
            throw new TimeoutException("Проверка GigaAM не завершилась за четыре минуты.");
        if (child.ExitCode != 0)
        {
            string message = worker ? "Не удалось открыть языковую модель GigaAM." :
                "Не удалось запустить среду GigaAM. Проверь наличие Microsoft Visual C++ Redistributable x64.";
            throw new InvalidOperationException(message,
                new InvalidDataException($"GigaAM probe exit {child.ExitCode}. {await drainOut} {await drainErr}"));
        }
    }
}
