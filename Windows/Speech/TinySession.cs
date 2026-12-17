using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fari;

// Single-owner native session. Resolve the C ABI from the application's absolute
// path only. JSON pointers belong to tinyASR and expire on its next call.
internal sealed unsafe class TinySession : IDisposable
{
    internal const double LeadSeconds = 0.2;
    private const int Padding = 3200;
    private const int Rate = 16_000;
    private readonly float[] lead = new float[Padding];
    private readonly SpeechTimeline? timeline;
    private readonly StringBuilder committed = new(), pending = new();
    private readonly bool captureText;
    private readonly TinyBoundary? boundary;
    private readonly uint beam;
    private readonly byte[]? hint, langs;
    private long supplied, segmentStart;
    [ThreadStatic] private static double mediaTime;
    private nint library, models, session;
    private delegate* unmanaged[Cdecl]<nint, nint, nint, nint, uint, nint> create;
    private delegate* unmanaged[Cdecl]<nint, float*, nuint, nint> push;
    private delegate* unmanaged[Cdecl]<nint, nint> finish;
    private delegate* unmanaged[Cdecl]<nint, void> freeSession, freeModels;
    public string Text { get; private set; } = "";

    // tinyASR v3 measures the cost of each full pass using this synchronous
    // callback on the push/finish thread. Wall time suppresses later passes on
    // a busy machine, potentially losing the first language in a mixed turn.
    // Buffered PCM has a stable clock, paused while the decoder is running.
    // The dictation queue separately handles real-time backpressure.
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static double AudioClock() => mediaTime;

    internal static string Library(string root)
    {
        if (OperatingSystem.IsMacOS()) return Path.Combine(root, "libtinyasr.dylib");
        // The managed runtime checks CPU and OS vector support. Never try to
        // load the AVX2 build on an older processor, even as a feature probe.
        // A 32-bit process may report AVX2 on a 64-bit host. Its only
        // compatible build is the i686 SSE2 DLL, including under WOW64.
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
            System.Runtime.Intrinsics.X86.Avx2.IsSupported)
        {
            string accelerated = Path.Combine(root, "tinyasr-avx2.dll");
            if (File.Exists(accelerated)) return accelerated;
        }
        return Path.Combine(root, "tinyasr.dll");
    }

    internal static bool Available(string root) =>
        File.Exists(Library(root)) && File.Exists(Path.Combine(root, "Speech", "en-ru-uk.tzf"))
                                   && File.Exists(Path.Combine(root, "Speech", "silero_vad.onnx"));

    private static byte[] LoadWeight(string root, string name, string checksum)
    {
        string path = Path.Combine(root, "Speech", name);
        if (!File.Exists(path) || new FileInfo(path).Length is <= 0 or > 50_000_000)
            throw new InvalidDataException($"Файл {name} недоступен. Проверь комплект Fari.");
        var bytes = File.ReadAllBytes(path);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(checksum)))
            throw new InvalidDataException($"Файл {name} поврежден. Проверь комплект Fari.");
        return bytes;
    }

    public TinySession(string root, SpeechTimeline? timeline, bool captureText, string language, uint? beamWidth = null)
    {
        this.timeline = timeline;
        this.captureText = captureText;
        var asr = LoadWeight(root, "en-ru-uk.tzf", "78ab8bfdf294829dcc804ec9403283bb9ce4e69483ea59812c49ea5934b7ee69");
        var vad = LoadWeight(root, "silero_vad.onnx", "1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3");
        try
        {
            library = NativeLibrary.Load(Library(root));
            nint Symbol(string name) => NativeLibrary.GetExport(library, "tinyasr_" + name);
            var version = (delegate* unmanaged[Cdecl]<uint>)Symbol("version");
            if (version() != 3) throw new InvalidDataException("Установлена несовместимая версия tinyASR.");
            var load = (delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, byte*, nuint, nint>)Symbol("load");
            var threads = (delegate* unmanaged[Cdecl]<nint, uint, void>)Symbol("set_threads");
            create = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, uint, nint>)Symbol("session_new");
            push = (delegate* unmanaged[Cdecl]<nint, float*, nuint, nint>)Symbol("session_push");
            finish = (delegate* unmanaged[Cdecl]<nint, nint>)Symbol("session_finish");
            freeSession = (delegate* unmanaged[Cdecl]<nint, void>)Symbol("session_free");
            freeModels = (delegate* unmanaged[Cdecl]<nint, void>)Symbol("free");
            byte[] error = new byte[512];
            fixed (byte* a = asr, b = vad, e = error)
                models = load(a, (nuint)asr.Length, b, (nuint)vad.Length, e, (nuint)error.Length);
            if (models == 0)
                throw new InvalidDataException("Не удалось открыть tinyASR. " + Encoding.UTF8.GetString(error).TrimEnd('\0'));
            threads(models, (uint)Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
            // tinyASR silently widens an empty/unknown allowlist to all
            // languages. Validate it before starting a live or file session.
            var count = (delegate* unmanaged[Cdecl]<nint, uint>)Symbol("lang_count");
            var code = (delegate* unmanaged[Cdecl]<nint, uint, nint>)Symbol("lang");
            var supported = new HashSet<string>(StringComparer.Ordinal);
            for (uint i = 0, n = count(models); i < n; i++)
                if (Marshal.PtrToStringUTF8(code(models, i)) is { Length: > 0 } value) supported.Add(value);
            string[] requested = language == "auto" ? [] : language.Split(',');
            if (supported.Count == 0 || requested.Any(name => !supported.Contains(name)))
                throw new InvalidDataException("Выбранный язык недоступен в этой модели tinyASR.");
            string initial = requested.FirstOrDefault() ??
                System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            hint = supported.Contains(initial) ? Encoding.ASCII.GetBytes(initial + "\0") : null;
            langs = requested.Length == 0 ? null : Encoding.ASCII.GetBytes(language + "\0");
            // Width 8 improves bilingual full-context decoding at roughly
            // the cost of the old three-language pass. Streaming stays greedy.
            beam = beamWidth ?? (language == "ru,en" ? 8u : 4u);
            if (language == "ru,en") boundary = new(initial);
            if (beam is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(beamWidth));
            StartSegment();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void StartSegment()
    {
        supplied = 0;
        mediaTime = 0;
        fixed (byte* first = hint, allowed = langs)
            session = create(models, (nint)allowed, (nint)first,
                (nint)(delegate* unmanaged[Cdecl]<double>)&AudioClock, beam);
        if (session == 0) throw new InvalidOperationException("Не удалось начать распознавание.");
        Feed(lead);
    }

    public void Push(ReadOnlySpan<float> pcm)
    {
        ObjectDisposedException.ThrowIf(session == 0, this);
        // A bilingual re-decode can erase a complete turn on a language
        // change. Reuse the weights but close the turn before the next
        // onset, retaining the actual quiet lead-in on its original clock.
        int count;
        while (boundary != null && (count = boundary.FindTurn(pcm)) >= 0)
        {
            Feed(pcm[..count]);
            pcm = pcm[count..];
            if (!boundary.CanEndTurn) continue;
            FinishSegment();
            freeSession(session);
            session = 0;
            segmentStart += supplied - Padding;
            boundary.Reset(lead);
            pending.Clear();
            if (captureText) Text = committed.ToString();
            StartSegment();
        }
        Feed(pcm);
    }

    private void Feed(ReadOnlySpan<float> pcm)
    {
        if (pcm.IsEmpty) return;
        supplied += pcm.Length;
        boundary?.Remember(pcm);
        mediaTime = supplied / (double)Rate;
        fixed (float* input = pcm) Receive(push(session, input, (nuint)pcm.Length));
    }

    public string Finish()
    {
        ObjectDisposedException.ThrowIf(session == 0, this);
        string previous = Text;
        FinishSegment();
        if (Text.Length == 0) Text = previous;
        return Text;
    }

    private void FinishSegment()
    {
        mediaTime = supplied / (double)Rate;
        Receive(finish(session), finishing: true);
    }

    private JsonElement? VerifyGap(float[] audio, string expectedLanguage)
    {
        var create = (delegate* unmanaged[Cdecl]<nint, float*, nuint, byte*, uint, nint>)NativeLibrary.GetExport(library, "tinyasr_file_new");
        var next = (delegate* unmanaged[Cdecl]<nint, nint>)NativeLibrary.GetExport(library, "tinyasr_file_next");
        var language = (delegate* unmanaged[Cdecl]<nint, nint>)NativeLibrary.GetExport(library, "tinyasr_file_lang");
        var free = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(library, "tinyasr_file_free");
        nint file;
        fixed (float* pcm = audio)
        fixed (byte* both = "ru,en\0"u8)
            file = create(models, pcm, (nuint)audio.Length, both, beam);
        if (file == 0) return null;
        try
        {
            string? chunk = Marshal.PtrToStringUTF8(next(file));
            if (chunk == null || Marshal.PtrToStringUTF8(language(file)) != expectedLanguage || next(file) != 0)
                return null;
            using var parsed = JsonDocument.Parse(chunk);
            return parsed.RootElement.Clone();
        }
        finally { free(file); }
    }

    private void Receive(nint pointer, bool finishing = false)
    {
        string json = Marshal.PtrToStringUTF8(pointer) ?? throw new InvalidDataException("Нет ответа tinyASR.");
        if (json == "[]") return;
        using var document = JsonDocument.Parse(json);
        var ending = finishing ? boundary?.ConfirmEnding(document.RootElement, VerifyGap) : null;
        bool changed = false;
        void AppendFinal(JsonElement words)
        {
            timeline?.Append(words, segmentStart / (double)Rate);
            if (!captureText) return;
            SpeechTimeline.AppendText(committed, words);
            pending.Clear();
            changed = true;
        }
        foreach (var item in document.RootElement.EnumerateArray())
        {
            switch (item.GetProperty("type").GetString())
            {
                case "language":
                    boundary?.Changed(item.GetProperty("lang").GetString()!);
                    break;
                case "commit":
                    var words = item.GetProperty("words");
                    if (boundary?.Commit(words, VerifyGap) is { } confirmed) AppendFinal(confirmed);
                    AppendFinal(words);
                    break;
                case "partial":
                    boundary?.Partial(item.GetProperty("open"), item.GetProperty("tail"));
                    if (!captureText) break;
                    pending.Clear();
                    SpeechTimeline.AppendText(pending, item.GetProperty("open"));
                    SpeechTimeline.AppendText(pending, item.GetProperty("tail"));
                    changed = true;
                    break;
            }
        }
        if (ending is { } final) AppendFinal(final);
        if (changed) Text = committed.Length == 0 ? pending.ToString()
            : pending.Length == 0 ? committed.ToString() : committed + " " + pending;
    }

    private void Close()
    {
        Array.Clear(lead);
        boundary?.Clear();
        if (session != 0) { freeSession(session); session = 0; }
        if (models != 0) { freeModels(models); models = 0; }
        if (library != 0) { NativeLibrary.Free(library); library = 0; }
    }

    ~TinySession() => Close();
    public void Dispose()
    {
        Close();
        GC.SuppressFinalize(this);
    }
}

// One stream per live dictation. Push is synchronous and belongs on the
// recognition worker, never inside a WASAPI callback.
public sealed class SpeechStream : IDisposable
{
    private readonly TinySession session;
    private readonly SpeechDecimator decimator = new();
    private readonly float[] buffer = new float[SpeechWave.Block];
    private readonly object gate = new();
    private bool disposed, finished;

    internal SpeechStream(string root, string language) => session = new(root, null, true, language);

    public string Push(ReadOnlySpan<float> pcm48kMono)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (finished) throw new InvalidOperationException("Диктовка уже завершена.");
            while (!pcm48kMono.IsEmpty)
            {
                int count = Math.Min(pcm48kMono.Length, buffer.Length * 3);
                int n = decimator.Convert(pcm48kMono[..count], buffer);
                session.Push(buffer.AsSpan(0, n));
                pcm48kMono = pcm48kMono[count..];
            }
            return session.Text;
        }
    }

    public string Finish()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (finished) return session.Text;
            finished = true;
            session.Push(buffer.AsSpan(0, decimator.Finish(buffer)));
            return session.Finish();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            session.Dispose();
        }
    }
}
