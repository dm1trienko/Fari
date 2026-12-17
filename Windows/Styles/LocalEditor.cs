using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Fari;

public enum TranscriptStyle { Original, Clean, Personal }

public sealed record StyleProfile
{
    public TranscriptStyle Style { get; set; }
    public string Rules { get; set; } = "";
}

// The only network path here is an explicit InstallAsync. The editor reads a
// pinned GGUF locally, never starts a server and has no access to the transcript database.
public sealed class LocalEditor : IDisposable
{
    internal sealed record Asset(string Name, long Size, string Digest, string Url);
    internal static readonly Asset Model = new("gemma-4-E4B-it-Q4_K_M.gguf", 4_977_171_584,
        "85a896a047553e842f25297ee5b031d64ff30147d9c4af17b1e4b394cd1fab87",
        "https://huggingface.co/unsloth/gemma-4-E4B-it-GGUF/resolve/bfc15c382204943c3a8fff0c750b94ae2364d7a3/gemma-4-E4B-it-Q4_K_M.gguf");
    private const string Release = "https://github.com/ggml-org/llama.cpp/releases/download/b12774/";
    internal static readonly Asset X64 = new("llama-b12774-bin-win-cpu-x64.zip", 25_288_075,
        "44b70b20f3374eec3d16a002beceefef33cc3565678caeb3eea5f6cacba61836", Release + "llama-b12774-bin-win-cpu-x64.zip");
    internal static readonly Asset Arm64 = new("llama-b12774-bin-win-cpu-arm64.zip", 13_357_105,
        "0ba8524390eee562ce196a5a901ea26cc4af1ea539b932fef0e91f4a5f7c8b3c", Release + "llama-b12774-bin-win-cpu-arm64.zip");
    private static Asset Runtime => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Arm64 : X64;
    public const int MaximumRuleBytes = 3000;
    public const string VisualCppHelp = "https://learn.microsoft.com/ru-ru/cpp/windows/latest-supported-vc-redist?view=msvc-170";
    public static long DownloadBytes => Model.Size + Runtime.Size;
    private readonly string folder;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim busy = new(1, 1);
    private int disposed;
    private DateTime? verifiedModel;

    public LocalEditor(string appDataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataPath);
        folder = Path.Combine(Path.GetFullPath(appDataPath), "Styles", "Gemma4-E4B");
    }

    private string Marker => Path.Combine(folder, ".installed");
    private static string Stamp => Model.Digest + "\n" + Runtime.Digest;
    private string PathFor(Asset asset) => Path.Combine(folder, asset.Name);

    public bool Installed
    {
        get
        {
            if (TranscriptModels.TinyOnly) return false;
            try
            {
                return new FileInfo(Marker) is { Exists: true, Length: 129 } && File.ReadAllText(Marker) == Stamp &&
                    new FileInfo(PathFor(Model)) is { Exists: true } model && model.Length == Model.Size &&
                    new FileInfo(PathFor(Runtime)) is { Exists: true } runtime && runtime.Length == Runtime.Size;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    public bool HasFiles => !TranscriptModels.TinyOnly && (File.Exists(Marker) || new[] { Model, X64, Arm64 }
        .Any(x => File.Exists(PathFor(x)) || File.Exists(PathFor(x) + ".part")));

    public Task InstallAsync(IProgress<double> progress, CancellationToken ct = default) =>
        Run(async token =>
        {
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
                throw new PlatformNotSupportedException("Локальная модель доступна для Windows x64 и ARM64.");
            using var guard = Acquire();
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false })
                { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Fari/1.0");
            progress.Report(0);
            long start = 0;
            foreach (var asset in new[] { Runtime, Model })
            {
                token.ThrowIfCancellationRequested();
                await Download(client, asset, PathFor(asset), transferred =>
                    progress.Report(Math.Min(0.999, (start + transferred) / (double)DownloadBytes)), token).ConfigureAwait(false);
                if (asset == Runtime)
                {
                    // Verify the actual Windows launcher before requesting 5 GB of model weights.
                    using var zip = ReadOnlyFile(PathFor(Runtime));
                    await Verify(zip, Runtime, token).ConfigureAwait(false);
                    var check = Path.Combine(folder, "probe-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(check);
                    try
                    {
                        await EditorProcess.ExtractAsync(zip, check, token).ConfigureAwait(false);
                        await EditorProcess.ProbeAsync(check, token).ConfigureAwait(false);
                    }
                    finally { RemoveSession(check); }
                }
                start += asset.Size;
            }
            token.ThrowIfCancellationRequested();
            await File.WriteAllTextAsync(Marker + ".part", Stamp, token).ConfigureAwait(false);
            File.Move(Marker + ".part", Marker, true);
            verifiedModel = File.GetLastWriteTimeUtc(PathFor(Model));
            progress.Report(1);
            return true;
        }, ct);

    public Task RemoveAsync(CancellationToken ct = default) => Run(token =>
    {
        if (!Directory.Exists(folder)) return Task.FromResult(true);
        using var guard = Acquire();
        token.ThrowIfCancellationRequested();
        // Delete only known model files. Do not sweep the parent or transcript folders.
        File.Delete(Marker);
        File.Delete(Marker + ".part");
        verifiedModel = null;
        foreach (var asset in new[] { Model, X64, Arm64 })
        {
            File.Delete(PathFor(asset));
            File.Delete(PathFor(asset) + ".part");
        }
        return Task.FromResult(true);
    }, ct);

    public Task<string> EditAsync(string text, string? rules = null, CancellationToken ct = default) =>
        Run(async token =>
        {
            if (string.IsNullOrWhiteSpace(text)) return text;
            if (!Installed) throw new InvalidOperationException("Сначала загрузи Gemma в настройках стиля.");
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Редактор работает в Windows.");
            using var guard = Acquire();
            using var model = ReadOnlyFile(PathFor(Model));
            var modified = File.GetLastWriteTimeUtc(PathFor(Model));
            if (modified != verifiedModel)
            {
                await Verify(model, Model, token).ConfigureAwait(false);
                verifiedModel = modified;
            }
            using var zip = ReadOnlyFile(PathFor(Runtime));
            await Verify(zip, Runtime, token).ConfigureAwait(false);
            var session = Path.Combine(folder, "session-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(session);
            try
            {
                await EditorProcess.ExtractAsync(zip, session, token).ConfigureAwait(false);
                return await StyleText.EditAsync(text, rules,
                    (prompt, cancel) => EditorProcess.GenerateAsync(session, prompt, cancel), token).ConfigureAwait(false);
            }
            finally { RemoveSession(session); }
        }, ct);

    private static void RemoveSession(string path)
    {
        try { Directory.Delete(path, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private FileStream Acquire()
    {
        Directory.CreateDirectory(folder);
        try { return new FileStream(Path.Combine(folder, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new InvalidOperationException("Редактор уже используется в другом окне.", ex); }
    }

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct);
        linked.Token.ThrowIfCancellationRequested();
        TranscriptModels.RequireOptional();
        await busy.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            return await Task.Run(() => action(linked.Token), linked.Token).ConfigureAwait(false);
        }
        finally { busy.Release(); }
    }

    private static FileStream ReadOnlyFile(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task Verify(Stream file, Asset asset, CancellationToken token)
    {
        if (file.Length != asset.Size || !CryptographicOperations.FixedTimeEquals(
            await SHA256.HashDataAsync(file, token).ConfigureAwait(false), Convert.FromHexString(asset.Digest)))
            throw new InvalidDataException("Проверка файлов Gemma не пройдена. Загрузи модель заново.");
        file.Position = 0;
    }

    internal static async Task Download(HttpClient client, Asset asset, string destination, Action<long> report,
        CancellationToken token)
    {
        if (File.Exists(destination))
        {
            try
            {
                using var file = ReadOnlyFile(destination);
                await Verify(file, asset, token).ConfigureAwait(false);
                report(asset.Size);
                return;
            }
            catch (InvalidDataException) { /* Refetch a damaged copy. */ }
        }
        var partial = destination + ".part";
        long existing = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (existing > asset.Size) { File.Delete(partial); existing = 0; }
        if (existing < asset.Size)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, asset.Url);
            if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("Не удалось проверить источник загрузки.");
            if (response.StatusCode == HttpStatusCode.OK) existing = 0;
            else if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != existing ||
                response.Content.Headers.ContentRange?.Length != asset.Size)
                throw new InvalidDataException("Сервер не подтвердил продолжение загрузки.");
            if (response.Content.Headers.ContentLength is long length && length != asset.Size - existing)
                throw new InvalidDataException("Размер загружаемого файла не совпадает.");
            await using var remote = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using var local = new FileStream(partial, existing == 0 ? FileMode.Create : FileMode.Append,
                FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
            var buffer = new byte[1 << 20];
            long reported = -1;
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                int count = await remote.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (existing + count > asset.Size) throw new InvalidDataException("Превышен размер файла Gemma.");
                await local.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                existing += count;
                if (existing - reported >= 1 << 20) { report(existing); reported = existing; }
            }
            await local.FlushAsync(token).ConfigureAwait(false);
            if (existing != asset.Size) throw new IOException("Загрузка прервалась. Ее можно продолжить.");
        }
        try
        {
            using var completed = ReadOnlyFile(partial);
            await Verify(completed, asset, token).ConfigureAwait(false);
        }
        catch (InvalidDataException) { File.Delete(partial); throw; }
        token.ThrowIfCancellationRequested();
        File.Move(partial, destination, true);
        report(asset.Size);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
