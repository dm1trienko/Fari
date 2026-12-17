using Fari;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

if (args.Length < 2)
{
    Console.Error.WriteLine("SpeechQuality <assets> <wav-directory> [--stress] [auto ru,en live ...]\n" +
                            "SpeechQuality <assets> --rhvoice <russian-48.wav> [russian-16.wav]\n" +
                            "SpeechQuality <assets> --turns <turns-48.wav> [formant-48.wav]");
    return 2;
}

Console.OutputEncoding = new UTF8Encoding(false);
string assets = Path.GetFullPath(args[0]);
if (args[1] is "--rhvoice" or "--turns")
{
    Console.WriteLine($"Speech quality process={RuntimeInformation.ProcessArchitecture} OS={RuntimeInformation.OSArchitecture}");
    if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FARI_ARCH") is { } target &&
        !string.Equals(target, RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException($"Expected a {target} speech test process.");
    if (args[1] == "--turns" && args.Length is 3 or 4) await TestTurns(assets, args[2], args.ElementAtOrDefault(3));
    else if (args[1] == "--rhvoice" && args.Length is 3 or 4) await TestShortEnding(assets, args[2..]);
    else return 2;
    return 0;
}
string folder = Path.GetFullPath(args[1]);
using var sampleList = Assembly.GetExecutingAssembly().GetManifestResourceStream("samples.json")!;
using var corpus = JsonDocument.Parse(sampleList);
using var switches = Assembly.GetExecutingAssembly().GetManifestResourceStream("switches.json")!;
using var stress = JsonDocument.Parse(switches);
int firstMode = args.Length > 2 && args[2] == "--stress" ? 3 : 2;
string[] modes = args.Length > firstMode ? args[firstMode..] : ["auto", "auto-ru", "ru", "ru,en:4", "ru,en", "ru,en:12", "live", "uk"];
var entries = corpus.RootElement.EnumerateArray().AsEnumerable();
if (firstMode == 3) entries = entries.Concat(stress.RootElement.EnumerateArray());
foreach (var entry in entries)
{
    string sample = entry.GetProperty("key").GetString()!;
    bool ukrainian = entry.GetProperty("group").GetString() == "uk";
    string source = Path.Combine(folder, sample + ".wav");
    foreach (string mode in modes)
    {
        if (ukrainian && mode is not ("uk" or "auto" or "auto-ru") || !ukrainian && mode == "uk") continue;
        CultureInfo.CurrentUICulture = new CultureInfo(mode == "auto" ? "en-US" : "ru-RU");
        var timer = Stopwatch.StartNew();
        using var speech = new SpeechService(assets, Path.Combine(folder, "unused-models"));
        string result;
        if (mode == "live")
        {
            // Exercise the real 48 kHz dictation input and uneven sentence endings.
            using var stream = speech.OpenStream();
            float[] mono = ReadFixture(source);
            for (int i = 0; i < mono.Length; i += 960)
                stream.Push(mono.AsSpan(i, Math.Min(mono.Length - i, 960)));
            result = stream.Finish();
        }
        else if (mode.Contains(':'))
        {
            string[] parts = mode.Split(':');
            speech.Language = parts[0];
            result = CompareBeam(source, assets, speech.Language, uint.Parse(parts[1], CultureInfo.InvariantCulture));
        }
        else
        {
            speech.Language = mode == "auto-ru" ? "auto" : mode;
            var phrases = await speech.RecognizeAsync(source, Guid.Empty);
            result = string.Join(' ', phrases.Select(p => p.Text));
        }
        Console.WriteLine(JsonSerializer.Serialize(new { sample, mode, result, ms = timer.ElapsedMilliseconds }));
    }
}
return 0;

static string CompareBeam(string source, string assets, string language, uint width)
{
    using var wave = new SpeechWave(source);
    var timeline = new SpeechTimeline(Guid.Empty, wave.Duration, TinySession.LeadSeconds);
    using var session = new TinySession(assets, timeline, false, language, width);
    var block = new float[SpeechWave.Block];
    int count;
    while ((count = wave.Read(block)) > 0) session.Push(block.AsSpan(0, count));
    session.Finish();
    return string.Join(' ', timeline.Finish().Select(p => p.Text));
}

// The RHVoice Elena control from the Windows workflow must survive in file
// and streaming modes. Truncate in the silent gap to test false positives.
static async Task TestShortEnding(string assets, string[] paths)
{
    const string first = "Мы планируем поездку на поезде.";
    const string both = first + " Билеты на поезд покупаем завтра.";
    using var speech = new SpeechService(assets, Path.Combine(assets, "unused-models")) { Language = "ru,en" };
    var pcm = ReadFixture(paths[0]);
    if (pcm.Length != 210720) throw new InvalidDataException("Expected 4.39 s RHVoice Elena fixture.");
    foreach (string path in paths)
    {
        var phrases = await speech.RecognizeAsync(path, Guid.Empty);
        string text = string.Join(' ', phrases.Select(p => p.Text));
        if (text != both || phrases[0].Start > .2 || phrases[^1].End is < 3.8 or > 4.39)
            throw new InvalidDataException($"Missing or repeated words, or incorrect timing in {path}: {text}");
    }
    void Live(string expected)
    {
        using var stream = speech.OpenStream();
        for (int i = 0; i < pcm.Length; i += 960)
            stream.Push(pcm.AsSpan(i, Math.Min(pcm.Length - i, 960)));
        string text = stream.Finish();
        if (text != expected || stream.Finish() != expected)
            throw new InvalidDataException($"Wrong streaming ending: {text}");
    }
    Live(both);
    Array.Clear(pcm, 102720, pcm.Length - 102720); // 2.14 s, before the second sentence
    Live(first);
    Console.WriteLine("PASS bilingual RHVoice ending, file timestamps, repeated finish and trailing silence.");
}

// The same two turns repeat three times. A language switch used to erase
// the second Russian turn. Check the original clock as well as the words.
static async Task TestTurns(string assets, string path, string? formant)
{
    using var speech = new SpeechService(assets, Path.Combine(assets, "unused-models")) { Language = "ru,en" };
    var pcm = ReadFixture(path);
    double pair = pcm.Length / (3d * 48000);
    if (pair is < 13 or > 14) throw new InvalidDataException("Expected three padded Russian/English pairs.");
    var phrases = await speech.RecognizeAsync(path, Guid.Empty);
    string[] russian = ["планируем", "завтра"], english = ["meeting", "tickets"];
    string[] expected = [.. russian, .. english, .. russian, .. english, .. russian, .. english];
    string[] Markers(string text) => text.ToLowerInvariant().Split([' ', '.', ',', '?', '!'],
        StringSplitOptions.RemoveEmptyEntries).Where(expected.Contains).ToArray();
    for (int i = 0; i < 6; i++)
    {
        bool ru = i % 2 == 0;
        double start = pair * (i / 2) + (ru ? 0 : 6.39);
        double end = ru ? start + 4.39 : pair * (i / 2 + 1) - 2;
        var turn = phrases.Where(p => p.Start >= start - .2 && p.Start < end).ToArray();
        string text = string.Join(' ', turn.Select(p => p.Text));
        if (!Markers(text).SequenceEqual(ru ? russian : english) || turn[0].Start > start + 1 ||
            turn[^1].End < end - 1 || turn[^1].End > end + .3)
            throw new InvalidDataException($"Missing or mistimed turn {i + 1} near {start:F2}s: {text}");
    }
    if (!Markers(string.Join(' ', phrases.Select(p => p.Text))).SequenceEqual(expected))
        throw new InvalidDataException("Repeated turn outside the expected time range.");
    using var stream = speech.OpenStream();
    // Deliberately split both 48 kHz decimation groups and pause windows.
    for (int i = 0; i < pcm.Length; i += 959)
        stream.Push(pcm.AsSpan(i, Math.Min(pcm.Length - i, 959)));
    string live = stream.Finish();
    if (!Markers(live).SequenceEqual(expected) || live != stream.Finish())
        throw new InvalidDataException($"Missing or repeated streaming turn: {live}");
    Console.WriteLine("PASS six alternating Russian and English turns, original timestamps and streaming.");

    // The package test checks this voice from a file. Here the first short
    // sound has no full decode yet. Its pause must not wipe live context.
    if (formant == null) return;
    using var difficult = speech.OpenStream();
    var sample = ReadFixture(formant);
    for (int i = 0; i < sample.Length; i += 960)
        difficult.Push(sample.AsSpan(i, Math.Min(sample.Length - i, 960)));
    string words = difficult.Finish();
    if (words.Count(ch => ch is >= 'А' and <= 'я') < 8 || difficult.Finish() != words)
        throw new InvalidDataException("A pause before the first full decode erased the streaming context.");
    Console.WriteLine("PASS streaming context across pauses before the first full decode.");
}

// Only generated 48 kHz mono PCM16 clips are accepted.
static float[] ReadFixture(string path)
{
    using var reader = new BinaryReader(File.OpenRead(path));
    if (reader.ReadUInt32() != 0x46464952) throw new InvalidDataException(path);
    _ = reader.ReadUInt32();
    if (reader.ReadUInt32() != 0x45564157) throw new InvalidDataException(path);
    bool pcm = false;
    while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
    {
        uint tag = reader.ReadUInt32();
        int length = reader.ReadInt32();
        long next = reader.BaseStream.Position + length + (length & 1);
        if (length < 0 || next > reader.BaseStream.Length) throw new InvalidDataException(path);
        if (tag == 0x20746d66 && length >= 16)
            pcm = reader.ReadUInt16() == 1 && reader.ReadUInt16() == 1 && reader.ReadInt32() == 48000
                && reader.ReadInt32() == 96000 && reader.ReadUInt16() == 2 && reader.ReadUInt16() == 16;
        if (tag == 0x61746164 && pcm && length is > 0 and < 8_000_000 && length % 2 == 0)
            return MemoryMarshal.Cast<byte, short>(reader.ReadBytes(length)).ToArray().Select(x => x / 32768f).ToArray();
        reader.BaseStream.Position = next;
    }
    throw new InvalidDataException(path);
}
