using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fari;

public enum AudioVersion { Original, Voice, Mixer }
public sealed record AudioInfo(double Seconds, int Channels, int Rate);
public sealed record AudioAnalysis(long Frames, float[] Peaks, string Digest)
{
    public double Seconds => Frames / (double)AudioClock.Rate;
}

// FFmpeg never receives a shell command, URL, user-supplied filter or output filename.
// The packaged build cannot fetch remote streams or open capture devices.
public sealed partial class MediaTools
{
    private readonly string ffmpeg, probe;
    private const int BlockFrames = 4800;
    public static readonly string[] Extensions =
    [".wav", ".m4a", ".mp3", ".mp4", ".aac", ".flac", ".mkv", ".webm", ".opus", ".ogg", ".oga", ".aiff", ".aif", ".caf", ".mov", ".wma", ".wmv", ".amr", ".m4v", ".mpeg", ".mpg", ".avi", ".ts", ".ac3", ".ape", ".wv"];
    public static bool Supported(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    public MediaTools(string? toolsDirectory = null)
    {
        string tools = Path.GetFullPath(toolsDirectory ?? Path.Combine(AppContext.BaseDirectory, "Media"));
        string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        ffmpeg = Path.Combine(tools, "ffmpeg" + suffix);
        probe = Path.Combine(tools, "ffprobe" + suffix);
    }
    public static bool IsLocalInputPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Any(char.IsControl) || path.StartsWith("//",StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(path)) return false;
        // Only a drive-qualified file is valid on Windows. Do not query
        // network shares, device namespaces or alternate data streams.
        return !OperatingSystem.IsWindows() || (path.Length >= 3 && char.IsAsciiLetter(path[0]) &&
            path[1]==':' && path[2] is '\\' or '/' && !path.AsSpan(2).Contains(':'));
    }
    public static string FileInput(string path)
    {
        if (!IsLocalInputPath(path)) throw new IOException("Выбери локальный файл.");
        path = Path.GetFullPath(path);
        if (!Supported(path)) throw new IOException("Этот формат файла не поддерживается.");
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0 || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Файл недоступен, пуст или является ссылкой.");
        return file.FullName;
    }
    public static string TrackPath(string directory, RecorderTrack track)
    {
        var ext = Path.GetExtension(track.File);
        if (ext is not (".wav" or ".flac" or ".m4a") || track.File != track.Id.ToString("D") + ext)
            throw new IOException("Имя файла не соответствует дорожке.");
        return FileInput(Path.Combine(directory, track.File));
    }
    private static string Time(double t) => t.ToString("0.######", CultureInfo.InvariantCulture);
    private sealed class Child : IDisposable
    {
        private readonly Process process;
        private readonly CancellationTokenRegistration registration;
        private readonly Task<string> errors;
        public Stream From => process.StandardOutput.BaseStream;
        public Stream To => process.StandardInput.BaseStream;
        public Child(string executable, IEnumerable<string> args, bool pipeInput, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(executable)) throw new IOException("Не удалось найти звуковые модули Fari. Установи приложение целиком.");
            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = !pipeInput, RedirectStandardInput = pipeInput,
                StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(executable)!
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            process = Process.Start(info) ?? throw new IOException("Не удалось запустить обработку звука.");
            errors = Drain(process.StandardError);
            registration = ct.Register(Stop);
        }
        private static async Task<string> Drain(StreamReader stream)
        {
            var result = new StringBuilder();
            var buffer = new char[1024];
            try
            {
                int n;
                while ((n = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                    if (result.Length < 4096) result.Append(buffer, 0, Math.Min(n, 4096 - result.Length));
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            return result.ToString();
        }
        private void Stop()
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        }
        public async Task Finish(CancellationToken ct)
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var error = await errors.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new InvalidDataException(error.Contains("No space left", StringComparison.OrdinalIgnoreCase)
                ? "Не хватает места на диске." : "Не удалось обработать звук. Проверь формат и целостность файла.");
        }
        public void Dispose()
        {
            registration.Dispose();
            Stop();
            process.Dispose();
        }
    }

    public async Task<AudioInfo> ProbeAsync(string input, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        input = FileInput(input);
        using (var wav = OpenOriginal(input))
            if (wav != null) return new(OriginalFrames(wav) / (double)AudioClock.Rate, 1, AudioClock.Rate);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        using var child = new Child(probe, ["-v","error","-protocol_whitelist","file,pipe","-select_streams","a:0",
            "-show_entries","stream=channels,sample_rate,duration:format=duration","-of","json","-i",input], false, limit.Token);
        using var json = await JsonDocument.ParseAsync(child.From, cancellationToken: limit.Token).ConfigureAwait(false);
        await child.Finish(limit.Token).ConfigureAwait(false);
        var root = json.RootElement;
        if (!root.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0)
            throw new InvalidDataException("В файле нет звуковой дорожки.");
        var stream = streams[0];
        static double Number(JsonElement e, string key) =>
            e.TryGetProperty(key, out var item) && double.TryParse(item.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            && double.IsFinite(v) && v >= 0 ? v : 0;
        var duration = Number(stream, "duration");
        if (duration == 0 && root.TryGetProperty("format", out var format)) duration = Number(format, "duration");
        return new(duration, (int)Number(stream, "channels"), (int)Number(stream, "sample_rate"));
    }

    public async IAsyncEnumerable<float[]> DecodeAsync(string path, double start = 0, double? end = null,
        int? channel = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!double.IsFinite(start) || start < 0 || end is double t && (!double.IsFinite(t) || t <= start) || channel is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(start));
        ct.ThrowIfCancellationRequested();
        path = FileInput(path);
        using (var wav = OpenOriginal(path))
        {
            if (wav != null)
            {
                if (channel is 1) throw new InvalidDataException("У этой дорожки только один канал.");
                await foreach (var packet in ReadOriginal(wav, start, end, ct).ConfigureAwait(false))
                    yield return packet;
                yield break;
            }
        }
        List<string> args = ["-nostdin", "-v","error","-xerror","-threads","1","-protocol_whitelist","file,pipe"];
        if (start > 0) args.AddRange(["-ss", Time(start)]);
        args.AddRange(["-i",path,"-vn","-sn","-dn","-map","0:a:0"]);
        if (end.HasValue) args.AddRange(["-t",Time(end.Value - start)]);
        if (channel is int c) args.AddRange(["-af","pan=mono|c0=c" + c]);
        args.AddRange(["-ac","1","-ar","48000","-f","f32le","pipe:1"]);
        using var child = new Child(ffmpeg, args, false, ct);
        var buffer = new byte[BlockFrames * sizeof(float)];
        while (true)
        {
            int n = await child.From.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (n == 0) break;
            if (n % 4 != 0) throw new InvalidDataException("Неполный аудиопакет.");
            float[] chunk = MemoryMarshal.Cast<byte,float>(buffer.AsSpan(0, n)).ToArray();
            for (int i=0; i<chunk.Length; i++)
                chunk[i] = float.IsFinite(chunk[i]) ? Math.Clamp(chunk[i], -1, 1) : 0;
            yield return chunk;
        }
        await child.Finish(ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<float[]> MixAsync(string directory, IReadOnlyList<RecorderTrack> tracks,
        AudioVersion version, double start = 0, double? end = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        tracks = tracks.Where(t => t.Duration <= 0 || t.Duration > start).ToArray();
        if (tracks.Count == 0) throw new InvalidOperationException("Выбери дорожку для прослушивания.");
        var streams = new List<IAsyncEnumerator<float[]>>();
        var processors = tracks.Select(_ => new RecorderDsp()).ToArray();
        var voice = RecorderEffects.Voice;
        try
        {
            foreach (var track in tracks)
            {
                var until = track.Duration > 0 ? Math.Min(track.Duration,end ?? track.Duration) : end;
                streams.Add(DecodeAsync(TrackPath(directory, track), start, until, ct: ct).GetAsyncEnumerator(ct));
            }
            var done = new bool[streams.Count];
            while (true)
            {
                var chunk = new float[BlockFrames];
                var count = 0;
                for (int n=0; n<streams.Count; n++)
                {
                    if (done[n]) continue;
                    if (!await streams[n].MoveNextAsync().ConfigureAwait(false)) { done[n] = true; continue; }
                    var input = streams[n].Current;
                    if (version != AudioVersion.Original)
                    {
                        var source = tracks[n].Source;
                        processors[n].Process(input, source.Gain, version == AudioVersion.Voice ? voice : source.Effects);
                    }
                    count = Math.Max(count, input.Length);
                    for (int i=0; i<input.Length; i++) chunk[i] += input[i];
                }
                if (count == 0) break;
                if (tracks.Count > 1)
                    for (int i=0; i<count; i++) chunk[i] = RecorderDsp.Limit(chunk[i]);
                yield return count == chunk.Length ? chunk : chunk[..count];
            }
        }
        finally
        {
            foreach (var stream in streams) await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string[] EncodeOptions(RecorderQuality quality) => quality switch
    {
        RecorderQuality.Wav => ["-c:a","pcm_s16le","-rf64","auto","-f","wav"],
        RecorderQuality.Lossless => ["-c:a","flac","-sample_fmt","s16","-f","flac"],
        _ => ["-c:a","aac","-b:a",quality switch { RecorderQuality.Compact => "32k", RecorderQuality.Speech => "64k", _ => "128k" },"-f","ipod"]
    };
    public static string Extension(RecorderQuality q) => q switch
    { RecorderQuality.Wav => ".wav", RecorderQuality.Lossless => ".flac", _ => ".m4a" };

    public async Task<long> EncodeAsync(IAsyncEnumerable<float[]> signal, string output, RecorderQuality quality,
        double length = 0, IProgress<double>? progress = null, CancellationToken ct = default, bool replace = false,
        Action<string>? encodedDigest = null)
    {
        output = Path.GetFullPath(output);
        if (!Path.GetExtension(output).Equals(Extension(quality), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Расширение файла не совпадает с форматом экспорта.");
        string stage = Path.Combine(Path.GetDirectoryName(output)!, "fari-" + Guid.NewGuid().ToString("N") + Extension(quality));
        try
        {
            long frames = 0;
            using var child = new Child(ffmpeg, ["-v","error","-nostdin","-n","-xerror","-protocol_whitelist","pipe",
                "-f","f32le","-ar","48000","-ac","1","-i","pipe:0","-threads","1",.. EncodeOptions(quality),stage],true,ct);
            await foreach (var chunk in signal.WithCancellation(ct).ConfigureAwait(false))
            {
                var bytes = MemoryMarshal.AsBytes(chunk.AsSpan()).ToArray();
                await child.To.WriteAsync(bytes,ct).ConfigureAwait(false);
                frames += chunk.Length;
                if (length > 0) progress?.Report(Math.Min(.99, frames/(length*AudioClock.Rate)));
            }
            child.To.Close();
            await child.Finish(ct).ConfigureAwait(false);
            if (frames == 0 || new FileInfo(stage).Length < 32)
                throw new InvalidDataException("В файле нет звука для экспорта.");
            var info = await ProbeAsync(stage,ct).ConfigureAwait(false);
            if (info.Rate != 48000 || info.Channels != 1 || Math.Abs(info.Seconds - frames/(double)AudioClock.Rate) > .15)
                throw new InvalidDataException("Длительность результата не совпала с исходным звуком.");
            ct.ThrowIfCancellationRequested();
            if (encodedDigest != null) encodedDigest(await HashAsync(stage,ct).ConfigureAwait(false));
            ct.ThrowIfCancellationRequested();
            File.Move(stage,output,replace);
            progress?.Report(1);
            return frames;
        }
        finally { TryRemove(stage); }
    }

    public async Task<AudioAnalysis> AnalyzeAsync(string path, CancellationToken ct = default)
    {
        var info = await ProbeAsync(path,ct).ConfigureAwait(false);
        var peaks = new List<float>(1200);
        long frames = 0, step = Math.Max(240, (long)Math.Ceiling(info.Seconds*AudioClock.Rate/1200));
        long next = step;
        float peak = 0;
        await foreach (var data in DecodeAsync(path,ct:ct).ConfigureAwait(false))
        {
            foreach (var sample in data)
            {
                peak = Math.Max(peak,Math.Abs(sample));
                if (++frames != next) continue;
                peaks.Add(peak);
                if (peaks.Count == 2400)
                {
                    for (int k = 0; k < 1200; k++) peaks[k] = Math.Max(peaks[k*2], peaks[k*2+1]);
                    peaks.RemoveRange(1200,1200);
                    step *= 2;
                }
                next += step;
                peak = 0;
            }
        }
        if (frames == 0) throw new InvalidDataException("Пустая аудиодорожка.");
        if (frames < next && next - frames < step) peaks.Add(peak);
        return new AudioAnalysis(frames, peaks.ToArray(), await HashAsync(path,ct).ConfigureAwait(false));
    }
    internal static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var input = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input,ct).ConfigureAwait(false));
    }
    internal static void TryRemove(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
