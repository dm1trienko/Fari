using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fari;

internal sealed partial class GigaModels(string root, string directory)
{
    internal static readonly string[] Names = ["giga", "gigaMultilingual"];
    private const string RuntimeHash = "78fe63a9520fcd70047f89b83b6429ce638f95ad9c7767d118e811e6e150b2a5";
    private const string WorkerHash = "8b65650ac0d23c1e911627b8e3460651f50ede909ca72f935db5f82faf6f95c8";
    private const string ManifestHash = "215f3900fa000dee97b258691a9e725555693b918ab786a955e0b4745a6a93fa";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Asset(string Name, long Size, string Sha256, string? Url);
    private sealed record Model(string Repository, string Revision, Asset[] Files);
    private sealed record Runtime(Asset Python, Asset[] Wheels);

    private string RuntimeDir => Path.Combine(directory, "runtime-" + RuntimeHash[..12]);
    private string Worker => Path.Combine(root, "Speech", "giga_worker.py");
    private static string Python(string runtime) => OperatingSystem.IsWindows()
        ? Path.Combine(runtime, "python", "python.exe")
        : Path.Combine(runtime, "bin", "python");
    private string ModelDir(Model model) => Path.Combine(directory, "model-" + model.Revision[..12]);
    private static string Id(string name) => name switch
    {
        "giga" => "gigaam-v4",
        "gigaMultilingual" => "gigaam-multilingual-v2",
        "tiny" => throw new InvalidOperationException("tinyASR входит в состав приложения."),
        _ => throw new ArgumentOutOfRangeException(nameof(name), "Неизвестная модель распознавания.")
    };

    private static byte[] Verified(string path, string checksum)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > 1_000_000)
            throw new InvalidDataException("Проверь комплект файлов GigaAM в приложении.");
        byte[] bytes = File.ReadAllBytes(path);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(checksum)))
            throw new InvalidDataException("Файлы GigaAM в приложении повреждены.");
        return bytes;
    }

    private Model Snapshot(string name)
    {
        string key = Id(name);
        TranscriptModels.RequireOptional();
        using var manifest = JsonDocument.Parse(Verified(Path.Combine(root, "Speech", "giga-manifest.json"), ManifestHash));
        return manifest.RootElement.GetProperty(key).Deserialize<Model>(Json)!;
    }

    private static bool Owned(string folder, string id)
    {
        string receipt = Path.Combine(folder, ".fari-model");
        return File.Exists(receipt) && new FileInfo(receipt).Length < 100 && File.ReadAllText(receipt) == id;
    }

    internal bool Available(string name)
    {
        if (TranscriptModels.TinyOnly) return false;
        try
        {
            if (!File.Exists(Python(RuntimeDir)) || !Owned(RuntimeDir, RuntimeHash)) return false;
            Model model = Snapshot(name);
            string folder = ModelDir(model);
            return File.Exists(Worker) && Owned(folder, model.Revision) &&
                model.Files.All(asset => new FileInfo(Path.Combine(folder, asset.Name)) is { Exists: true } file && file.Length == asset.Size);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    private FileStream Acquire(bool write)
    {
        string path = Path.Combine(directory, ".models.lock");
        try
        {
            return write ? new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                         : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (IOException error)
        {
            throw new InvalidOperationException("Модели используются или обновляются. Повтори попытку позже.", error);
        }
    }

    private static ProcessStartInfo Command(string runtime, params string[] arguments)
    {
        var info = new ProcessStartInfo(Python(runtime))
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = runtime,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in new[] { "-I", "-B", "-X", "utf8" }.Concat(arguments)) info.ArgumentList.Add(arg);
        // Keep caches private and offline. No user site packages or inherited Python search path.
        info.Environment["HF_HUB_OFFLINE"] = "1";
        info.Environment["TRANSFORMERS_OFFLINE"] = "1";
        info.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        info.Environment["HF_HOME"] = Path.Combine(runtime, "cache");
        info.Environment["TOKENIZERS_PARALLELISM"] = "false";
        return info;
    }

    private static void Stop(Process child)
    {
        try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    internal async Task<IReadOnlyList<RecorderPhrase>> RecognizeAsync(string name, SpeechWave wave, Guid sourceId,
        IProgress<double>? progress, IProgress<string>? partial, CancellationToken token)
    {
        Model model = Snapshot(name);
        if (!Available(name)) throw new InvalidOperationException("Сначала установи выбранную модель GigaAM.");
        using var lease = Acquire(write: false);
        _ = Verified(Worker, WorkerHash);
        string folder = ModelDir(model);
        // The upstream model has an executable Python module. Recheck it and
        // all metadata on every start, even after a verified installation.
        foreach (Asset asset in model.Files.Where(a => !a.Name.EndsWith(".safetensors", StringComparison.Ordinal)))
            _ = Verified(Path.Combine(folder, asset.Name), asset.Sha256);
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(Command(RuntimeDir, Worker, "--mode", "file", "--model-dir", folder, "--word-timestamps"))
            ?? throw new InvalidOperationException("Не удалось запустить GigaAM.");
        using var cancel = token.Register(() => Stop(child));
        Task drain = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
        Task? input = null;
        var timeline = new SpeechTimeline(sourceId, wave.Duration, 0);
        var text = new StringBuilder();
        bool finished = false;
        try
        {
            while (await child.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is string line)
            {
                using var message = JsonDocument.Parse(line);
                var result = message.RootElement;
                if (result.TryGetProperty("error", out var error))
                    throw new InvalidOperationException("Ошибка GigaAM. " + error.GetString());
                if (result.TryGetProperty("ready", out _))
                {
                    if (input != null) throw new InvalidDataException("Неожиданный ответ GigaAM.");
                    input = SendPcmAsync(child.StandardInput.BaseStream, wave, progress, token);
                }
                else if (result.TryGetProperty("words", out var words))
                {
                    timeline.Append(words);
                    if (partial != null)
                    {
                        SpeechTimeline.AppendText(text, words);
                        partial.Report(text.ToString());
                    }
                }
                else if (result.TryGetProperty("final", out var final))
                {
                    finished = true;
                    if (partial != null) partial.Report(final.GetString() ?? "");
                }
            }
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            if (input != null) await input.ConfigureAwait(false);
            if (child.ExitCode != 0 || !finished || input == null)
                throw new InvalidOperationException("Не удалось завершить распознавание GigaAM. Проверь установку модели.");
            return timeline.Finish();
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        finally
        {
            Stop(child);
            // Join before releasing the file lease or closing the input WAV.
            if (input != null) await input.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task SendPcmAsync(Stream destination, SpeechWave wave, IProgress<double>? progress,
        CancellationToken token)
    {
        var samples = new float[SpeechWave.Block];
        var pcm = new byte[samples.Length * 2];
        try
        {
            int length;
            while ((length = wave.Read(samples)) > 0)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < length; i++)
                {
                    var value = (short)Math.Clamp(MathF.Round(samples[i] * 32768), -32768, 32767);
                    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), value);
                }
                await destination.WriteAsync(pcm.AsMemory(0, length * 2), token).ConfigureAwait(false);
                progress?.Report(wave.Fraction * 0.97);
            }
        }
        finally { await destination.DisposeAsync().ConfigureAwait(false); }
    }
}
