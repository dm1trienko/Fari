using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Fari;

/// Optional CPU-only diarization. Only InstallAsync is allowed to use the network.
/// Models and the runtime are independent of speech recognition and recordings.
public sealed class SpeakerService(string appDataPath) : IDisposable
{
    private const string Release = "sherpa-onnx-v2.0.3-win-x64-shared-MT-Release-no-tts";
    private const string Segment = "sherpa-onnx-pyannote-segmentation-3-0";
    private const string Exe = "sherpa-onnx-offline-speaker-diarization.exe";
    private const string BaseUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/";
    private const string Marker = ".fari-speakers";
    private const string Revision = "2.0.3-win-x64";
    private const int Rate = 16000;

    private sealed record Asset(string Name, long Size, string Digest, string? Url = null, string? Entry = null);

    private static readonly Asset Embedding = new("camplus.onnx", 28_281_165,
        "53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b",
        "speaker-recongition-models/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx");
    private static readonly Asset[] Downloads =
    [
        new("sherpa.tar.bz2", 30_850_705, "e1536db1fcd1dde829f3cf26dfdbf60909aee6984983f6cd16b03b1352ac43fc",
            $"v2.0.3/{Release}.tar.bz2"),
        new("pyannote.tar.bz2", 6_958_444, "24615ee884c897d9d2ba09bb4d30da6bb1b15e685065962db5b02e76e4996488",
            $"speaker-segmentation-models/{Segment}.tar.bz2"),
        Embedding
    ];
    private static readonly Asset[] Files =
    [
        new(Exe, 1_500_160, "c9eb229776d138fe88a5800a60aa483af9c8fccdf66be22feee1d7dfb5c60ebc", Entry: $"{Release}/bin/{Exe}"),
        new("onnxruntime.dll", 17_799_168, "7f66f939a881baf4f46a2216496798edf4a1429878b646d12674aa62f27d8a25",
            Entry: $"{Release}/bin/onnxruntime.dll"),
        new("onnxruntime_providers_shared.dll", 104_960, "551d0e1fe4c227d8542314ba718d52f4379e0c7bfe729a37c59833a884e27b4d",
            Entry: $"{Release}/bin/onnxruntime_providers_shared.dll"),
        new("pyannote.int8.onnx", 1_540_506, "d582f4b4c6b48205de7e0643c57df0df5615a3c176189be3fc461e9d18827b5d",
            Entry: $"{Segment}/model.int8.onnx"),
        new("LICENSE-pyannote.txt", 1_061, "14d7016ad68e7394d6e6b78d96cc2ae431c905287b89674cfdf021e79e62b8ba",
            Entry: $"{Segment}/LICENSE"),
        Embedding
    ];

    public static long DownloadSize => Downloads.Sum(a => a.Size);

    private readonly string root = Path.Combine(Path.GetFullPath(appDataPath), "Speaker Diarization");
    private string Installation => Path.Combine(root, Revision);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private int disposed;
    private volatile bool invalid;

    public bool Installed
    {
        get
        {
            if (TranscriptModels.TinyOnly || invalid) return false;
            try
            {
                return Owned(Installation) && Files.All(asset =>
                {
                    var info = new FileInfo(Path.Combine(Installation, asset.Name));
                    return info.Exists && info.Length == asset.Size;
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    private static bool Regular(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    private static bool Owned(string directory)
    {
        if (!Directory.Exists(directory) || !Regular(directory)) return false;
        string marker = Path.Combine(directory, Marker);
        var info = new FileInfo(marker);
        return info.Exists && info.Length == Release.Length && Regular(marker) && File.ReadAllText(marker) == Release &&
            Directory.EnumerateFileSystemEntries(directory).All(file => Regular(file) && !Directory.Exists(file) &&
                (Path.GetFileName(file) == Marker || Files.Any(asset => asset.Name == Path.GetFileName(file))));
    }

    private FileStream LockFiles()
    {
        Directory.CreateDirectory(root);
        string name = Path.Combine(root, ".lock");
        if (!Regular(root) || (File.Exists(name) && !Regular(name)))
            throw new IOException("Проверь папку модели голосов. Ссылки не поддерживаются.");
        var lease = new FileStream(name, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // Recover only scratch files bearing our marker after an unclean
            // shutdown. An active analysis holds this same exclusive lease.
            foreach (var work in Directory.EnumerateDirectories(root, ".analysis-*"))
            {
                string key = Path.GetFileName(work);
                if (!key.StartsWith(".analysis-", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(key.AsSpan(10), "N", out _) || !Regular(work)) continue;
                string marker = Path.Combine(work, ".scratch");
                if (!File.Exists(marker) || !Regular(marker) || new FileInfo(marker).Length != key.Length ||
                    File.ReadAllText(marker) != key) continue;
                string sample = Path.Combine(work, "voice.wav");
                if (File.Exists(sample) && Regular(sample)) File.Delete(sample);
                if (Directory.EnumerateFileSystemEntries(work).All(f => f == marker))
                {
                    File.Delete(marker);
                    Directory.Delete(work);
                }
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private async Task<T> Perform<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        using var tokens = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        var token = tokens.Token;
        token.ThrowIfCancellationRequested();
        TranscriptModels.RequireOptional();
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => operation(token), token).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public Task InstallAsync(IProgress<double> progress, CancellationToken ct = default) =>
        Perform(async token =>
        {
            using var lease = LockFiles();
            if (Installed && await Verify(Installation, null, token))
            {
                progress?.Report(1);
                return true;
            }

            if (Directory.Exists(Installation) && !Owned(Installation)) throw UnknownFolder();
            invalid = true;
            bool committed = false;
            string stage = Path.Combine(root, ".install-" + Guid.NewGuid().ToString("N"));
            string incoming = Path.Combine(stage, "incoming");
            Directory.CreateDirectory(incoming);
            string backup = Path.Combine(stage, "previous");
            long total = DownloadSize, received = 0, previous = 0;
            void Count(int count)
            {
                received += count;
                if (received - previous < 512 * 1024) return;
                previous = received;
                progress?.Report(0.90 * received / total);
            }
            try
            {
                progress?.Report(0);
                using var client = new HttpClient(new HttpClientHandler { UseCookies = false })
                    { Timeout = TimeSpan.FromMinutes(2) };
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Fari-Windows/1");
                foreach (var asset in Downloads)
                {
                    using var response = await client.GetAsync(BaseUrl + asset.Url,
                        HttpCompletionOption.ResponseHeadersRead, token);
                    response.EnsureSuccessStatusCode();
                    if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
                        throw new IOException("Небезопасный адрес загрузки модели.");
                    await using var remote = await response.Content.ReadAsStreamAsync(token);
                    string target = Path.Combine(asset == Embedding ? incoming : stage, asset.Name);
                    await CopyChecked(remote, target, asset.Size, asset.Digest, Count, token);
                }
                progress?.Report(0.91);
                await Unpack(stage, incoming, token);
                progress?.Report(0.97);
                if (!await Verify(incoming, null, token)) throw Integrity();
                await File.WriteAllTextAsync(Path.Combine(incoming, Marker), Release, token);
                token.ThrowIfCancellationRequested();
                if (Directory.Exists(Installation))
                {
                    if (!Owned(Installation)) throw UnknownFolder();
                    Directory.Move(Installation, backup);
                }
                try { Directory.Move(incoming, Installation); }
                catch
                {
                    if (Directory.Exists(backup)) Directory.Move(backup, Installation);
                    throw;
                }
                committed = true;
                invalid = false;
                progress?.Report(1);
                return true;
            }
            finally
            {
                // A failed rollback must never discard the previous installation.
                if (committed || !Directory.Exists(backup)) TryClean(stage);
            }
        }, ct);

    public Task RemoveAsync(CancellationToken ct = default) => Perform(token =>
    {
        if (!Directory.Exists(root)) return Task.FromResult(true);
        using var lease = LockFiles();
        token.ThrowIfCancellationRequested();
        if (Directory.Exists(Installation))
        {
            if (!Owned(Installation)) throw UnknownFolder();
            Directory.Delete(Installation, recursive: true);
        }
        invalid = false;
        return Task.FromResult(true);
    }, ct);

    private static InvalidDataException Integrity() =>
        new("Проверка SHA-256 компонентов различения голосов не прошла. Переустанови модуль.");
    private static IOException UnknownFolder() =>
        new("В папке модуля есть посторонние файлы. Fari оставила их без изменений.");

    private static void TryClean(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static async Task CopyChecked(Stream source, string destination, long expected, string digest,
        Action<int>? progress, CancellationToken ct)
    {
        await using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long total = 0;
        var block = new byte[128 * 1024];
        while (true)
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            int bytes = await source.ReadAsync(block, timeout.Token);
            if (bytes == 0) break;
            total += bytes;
            if (total > expected) throw Integrity();
            await file.WriteAsync(block.AsMemory(0, bytes), ct);
            sha.AppendData(block, 0, bytes);
            progress?.Invoke(bytes);
        }
        if (total != expected || Convert.ToHexStringLower(sha.GetHashAndReset()) != digest) throw Integrity();
    }

    private static async Task<bool> Verify(string directory, List<FileStream>? retain, CancellationToken ct)
    {
        foreach (var asset in Files)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(directory, asset.Name);
            if (!File.Exists(path) || !Regular(path)) return false;
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            try
            {
                if (stream.Length != asset.Size || Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)) != asset.Digest)
                    return false;
                retain?.Add(stream);
            }
            finally { if (retain == null || !retain.Contains(stream)) await stream.DisposeAsync(); }
        }
        return true;
    }

    private static async Task Unpack(string stage, string incoming, CancellationToken ct)
    {
        // inbox bsdtar on Windows 10/11. Ask only for named members on stdout,
        // never allow an archive to choose a destination or extract symlinks.
        string tar = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "tar.exe") : "/usr/bin/tar";
        if (!File.Exists(tar)) throw new IOException("Для распаковки нужен системный tar.exe.");
        foreach (var asset in Files)
        {
            if (asset.Entry == null) continue;
            string archive = asset.Entry.StartsWith(Release, StringComparison.Ordinal) ? Downloads[0].Name : Downloads[1].Name;
            await Execute(tar, stage, ["-xOf", archive, asset.Entry], output =>
                CopyChecked(output, Path.Combine(incoming, asset.Name), asset.Size, asset.Digest, null, ct), ct);
        }
    }

    private static async Task Execute(string program, string folder, string[] arguments,
        Func<Stream, Task> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(program)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string value in arguments) info.ArgumentList.Add(value);
        info.Environment.Remove("TAR_OPTIONS");
        if (OperatingSystem.IsWindows()) info.Environment["PATH"] = Environment.SystemDirectory;
        using var process = Process.Start(info) ?? throw new IOException("Не удалось запустить модуль голосов.");
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        // A native worker may be computing with no stdout for minutes. Do not
        // rely on cancellation of a synchronous anonymous-pipe read.
        using var cancellation = ct.Register(Stop);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            await read(process.StandardOutput.BaseStream);
            await process.WaitForExitAsync(ct);
            await stderr;
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidDataException($"Обработка голосов завершилась с ошибкой {process.ExitCode}.");
        }
        catch
        {
            Stop();
            try { await process.WaitForExitAsync(CancellationToken.None); await stderr; }
            catch (Exception) { }
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    public Task<IReadOnlyList<RecorderPhrase>> AssignAsync(string wavPath, IReadOnlyList<RecorderPhrase> phrases,
        CancellationToken ct = default) => Perform<IReadOnlyList<RecorderPhrase>>(async token =>
    {
        if (phrases.Count == 0) return [];
        if (!Installed) throw new InvalidOperationException("Сначала установи модуль различения голосов.");
        using var lease = LockFiles();
        var held = new List<FileStream>();
        string work = Path.Combine(root, ".analysis-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Pin all verified components against replacement until the native
            // process exits. No audio or transcript leaves this machine.
            if (!await Verify(Installation, held, token))
            {
                invalid = true;
                throw Integrity();
            }
            if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture is not (Architecture.X64 or Architecture.Arm64))
                throw new PlatformNotSupportedException("Для различения голосов нужна Windows с поддержкой x64.");
            Directory.CreateDirectory(work);
            await File.WriteAllTextAsync(Path.Combine(work, ".scratch"), Path.GetFileName(work), token);
            string sample = Path.Combine(work, "voice.wav");
            using var wave = new FileStream(sample, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 65536);
            double duration = WriteWave(wavPath, wave, token);
            wave.Flush();
            using var result = new MemoryStream();
            await Execute(Path.Combine(Installation, Exe), Installation,
                ["--segmentation.pyannote-model=pyannote.int8.onnx", "--embedding.model=camplus.onnx",
                 "--segmentation.num-threads=2", "--embedding.num-threads=2", "--clustering.cluster-threshold=0.5",
                 "--min-duration-on=0.3", "--min-duration-off=0.5", Path.GetRelativePath(Installation, sample)],
                async output =>
                {
                    var bytes = new byte[16384];
                    while (true)
                    {
                        int n = await output.ReadAsync(bytes, token);
                        if (n == 0) break;
                        if (result.Length + n > 4 * 1024 * 1024)
                            throw new InvalidDataException("Слишком большой ответ модуля голосов.");
                        result.Write(bytes, 0, n);
                    }
                }, token);
            string text = System.Text.Encoding.UTF8.GetString(result.GetBuffer(), 0, (int)result.Length);
            return SpeakerTurns.Assign(phrases, text, duration, token);
        }
        finally
        {
            foreach (var stream in held) stream.Dispose();
            TryClean(work);
        }
    }, ct);

    // Reuse the same 48 → 16 kHz FIR and clock as the speech engine. Limit the
    // duration because the external diarizer reads the entire file into memory.
    internal static double WriteWave(string path, Stream output, CancellationToken ct)
    {
        using var source = new SpeechWave(path);
        long memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long budget = Math.Max(0, memory / 3 - 384L * 1024 * 1024);
        long limit = Math.Min((uint.MaxValue - 36L) / 2, budget / 16);
        if (source.Duration * Rate > limit)
            throw new InvalidDataException("Запись слишком длинная для доступной памяти. Выбери фрагмент короче.");

        var frames = new float[SpeechWave.Block];
        var bytes = new byte[frames.Length * 2];
        long count = 0;
        output.Position = 44;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int received = source.Read(frames);
            if (received == 0) break;
            count += received;
            if (count > limit) throw new InvalidDataException("Превышен допустимый размер записи.");
            for (int i = 0; i < received; i++)
            {
                var value = (short)Math.Clamp(Math.Round(frames[i] * 32768), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), value);
            }
            output.Write(bytes, 0, received * 2);
        }
        if (count == 0) throw new InvalidDataException("Запись пуста.");
        output.Position = 0;
        using var writer = new BinaryWriter(output, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(checked((uint)(36 + 2 * count)));
        writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((ushort)1); writer.Write((ushort)1);
        writer.Write(Rate); writer.Write(Rate * 2);
        writer.Write((ushort)2); writer.Write((ushort)16);
        writer.Write("data"u8); writer.Write(checked((uint)(2 * count)));
        writer.Flush();
        output.SetLength(44 + 2 * count);
        return (double)count / Rate;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) lifetime.Cancel();
    }
}

internal static class SpeakerTurns
{
    private readonly record struct Turn(double Start, double End, int Speaker);
    private readonly record struct Edge(double Time, int Speaker, int Delta);

    // Numbers are local to this recording, ordered by when the voice first
    // appeared. Split at every endpoint; overlapping voices remain unassigned.
    private static List<Turn> Parse(string text, double duration)
    {
        var parsed = new List<Turn>();
        foreach (var line in text.EnumerateLines())
        {
            var fields = line.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || fields[1] != "--" ||
                !double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double start) ||
                !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double end) ||
                !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || Math.Min(duration, end) <= start ||
                !fields[3].StartsWith("speaker_", StringComparison.Ordinal) ||
                !int.TryParse(fields[3].AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                continue;
            parsed.Add(new Turn(start, Math.Min(duration, end), id));
        }

        Dictionary<int, int> names = [];
        List<Edge> edges = [];
        foreach (var turn in parsed.OrderBy(t => t.Start))
        {
            if (!names.TryGetValue(turn.Speaker, out int number)) names[turn.Speaker] = number = names.Count + 1;
            edges.Add(new Edge(turn.Start, number, 1));
            edges.Add(new Edge(turn.End, number, -1));
        }
        edges.Sort((left, right) => left.Time.CompareTo(right.Time));
        var active = new Dictionary<int, int>();
        var spans = new List<Turn>();
        double previous = 0;
        foreach (var edge in edges)
        {
            if (edge.Time > previous && active.Count == 1) spans.Add(new Turn(previous, edge.Time, active.First().Key));
            int next = active.GetValueOrDefault(edge.Speaker) + edge.Delta;
            if (next == 0) active.Remove(edge.Speaker);
            else active[edge.Speaker] = next;
            previous = edge.Time;
        }
        return spans;
    }

    internal static IReadOnlyList<RecorderPhrase> Assign(IReadOnlyList<RecorderPhrase> phrases, string text,
        double duration, CancellationToken ct = default)
    {
        var spans = Parse(text, duration);
        var output = new List<RecorderPhrase>(phrases.Count);
        foreach (var phrase in phrases)
        {
            ct.ThrowIfCancellationRequested();
            int? speaker = null;
            double start = phrase.Start, end = phrase.End;
            if (double.IsFinite(start) && double.IsFinite(end) && end > start)
            {
                int lo = 0, hi = spans.Count;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (spans[mid].End <= start) lo = mid + 1;
                    else hi = mid;
                }
                var totals = new Dictionary<int, double>();
                for (; lo < spans.Count && spans[lo].Start < end; lo++)
                {
                    var span = spans[lo];
                    double covered = Math.Min(end, span.End) - Math.Max(start, span.Start);
                    double total = totals.GetValueOrDefault(span.Speaker) + covered;
                    totals[span.Speaker] = total;
                    if (total >= 0.7 * (end - start)) { speaker = span.Speaker; break; }
                }
            }
            output.Add(phrase with { Speaker = speaker });
        }
        return output;
    }
}
