using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fari.Interop;

internal static class Program
{
    private static Guid Id(int n) => Guid.Parse($"8fa64dc0-1f12-4aa3-926f-{n:x12}");
    private const int Frames = 48_000;
    private const double Lead = 1.0 / Frames;
    private static readonly double[] Times = [0, Lead, 1.0 / 3, 0.123456789, 1];

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(".NET: " + message);
    }

    private static RecorderSession Fixture(bool old)
    {
        var mic = RecorderSource.Mic("fixture.mic", "Микрофон");
        mic.Id = Id(old ? 12 : 10);
        mic.Gain = 1.25;
        mic.Effects = RecorderEffects.Voice with
        {
            Bass = .5, Treble = -.25,
            Order = [RecorderStage.Tone, RecorderStage.HighPass, RecorderStage.Compression, RecorderStage.NoiseReduction]
        };
        var app = RecorderSource.App("fixture.app", "Приложение");
        app.Id = Id(11);
        app.OutputUids = ["fixture.headphones", "fixture.speakers"];
        app.ExcludeIds = ["fixture.excluded"];
        app.Redirect = true;
        RecorderSource[] sources = old ? [mic] : [mic, app];
        var row = new RecorderSession
        {
            Id = Id(old ? 4 : 3), Title = old ? "Старая запись" : "Разговор",
            Date = DateTimeOffset.UnixEpoch.AddTicks(old ? 16_900_001_230_000_000L : 17_900_001_234_567_890L),
            Mode = old ? RecorderMode.Voice : RecorderMode.Conversation, FolderId = Id(old ? 1 : 2),
            Duration = 1, Quality = RecorderQuality.Wav,
            Tracks = sources.Select(source => new RecorderTrack
            {
                Source = source, File = source.Filename, Bytes = 96_080, Duration = 1,
                Waveform = [0, .03125f, .015625f]
            }).ToList()
        };
        if (old) return row;
        row.Model = "giga";
        row.Pending = new RecorderPreparation { Model = "gigaMultilingual", Speakers = true };
        row.Pinned = true;
        row.SuggestedTitle = "Встреча в среду";
        row.Notes = "Строка 1\nЗвук / музыка 🎵";
        row.Bookmarks = [new RecorderBookmark { Id = Id(20), Time = .123456789, Title = "Точка входа" }];
        row.Events = [new RecorderEvent { Id = Id(21), Time = .25, SourceId = app.Id, Message = "Подключен вход" }];
        row.Phrases = [
            new() { Id = Id(30), SourceId = mic.Id, Start = Lead, End = .5, Text = "Ёмкость системы", Speaker = 2 },
            new() { Id = Id(31), SourceId = app.Id, Start = 1.0 / 3, End = .9, Text = "Одновременная речь" }
        ];
        return row;
    }

    private static void Links(string root, RecorderSession row) =>
        File.WriteAllText(root + ".dotnet.links", string.Join('\n', Times.Select(row.Link)));

    private static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static void CodecChecks()
    {
        // Pre-exchange Windows identifiers and private future model names
        // must still be readable after adopting the shared on-disk spellings.
        foreach (string model in new[] { "tiny", "giga", "gigaMultilingual", "future.engine" })
        {
            var old = Encoding.UTF8.GetBytes($"{{\"model\":\"{model}\",\"pending\":{{\"model\":\"{model}\"}}}}");
            var row = RecorderCodec.Deserialize<RecorderSession>(old);
            var copy = RecorderCodec.Deserialize<RecorderSession>(RecorderCodec.Serialize(row));
            Check(copy.Model == model && copy.Pending?.Model == model, "previous or unknown model lost");
        }
        foreach (var date in new[] { DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddTicks(-23),
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue })
            Check(RecorderCodec.Deserialize<DateTimeOffset>(RecorderCodec.Serialize(date)) == date, "fractional date");
        foreach (string bad in new[] { "-62135596800000.1", "253402300800000", "253402300799999.99999", "1e90" })
        {
            try { RecorderCodec.Deserialize<DateTimeOffset>(Encoding.UTF8.GetBytes(bad)); }
            catch (JsonException) { continue; }
            throw new InvalidDataException("out-of-range date: " + bad);
        }
        foreach (string bad in new[] { "1e9999", "-1e-05", "1e", "1,5", "NaN", "1e-6&t=0" })
            Check(!RecorderSession.ParseLink($"fari://recording/{Id(3):D}?t={bad}", out _, out _), "invalid time " + bad);
    }

    private static void Create(RecordingLibrary library)
    {
        library.SetFolder(new RecorderFolder { Id = Id(1), Name = "Учеба" });
        library.SetFolder(new RecorderFolder { Id = Id(2), Name = "Встречи", ParentId = Id(1) });
        foreach (bool old in new[] { false, true })
        {
            var row = Fixture(old);
            string directory = library.Create(row);
            foreach (var (index, track) in row.Tracks.Index())
            {
                string file = Path.Combine(directory, track.File);
                short[] samples = [.. Enumerable.Range(0, Frames).Select(i => (short)((i * 37 + index * 89) % 2048 - 1024))];
                using (var wav = new RecordingWav(file)) wav.Write(samples, 0);
                if (!old) track.Sha256 = Digest(file);
            }
            row.Finished = true;
            library.Save(row);
            library.Release(row.Id);
            if (!old) Links(library.Root, row);
        }
    }

    private static void Read(RecordingLibrary library, bool rename)
    {
        var rows = library.Sessions;
        Check(rows.Select(s => s.Id).SequenceEqual([Id(3), Id(4)]) && library.Notices.Count == 0,
            "catalog " + string.Join(", ", library.Notices));
        Check(!library.FoldersReadOnly && library.FolderPath(Id(2)) == (rename ? "Учеба / Встречи" : "Материалы / Встречи") &&
            library.Search("емкость", Id(1)).Single().Id == Id(3), "folders or search");
        foreach (var (index, row) in rows.Index())
        {
            var expected = Fixture(index == 1) with { Finished = true };
            if (!rename) { expected.Title += " · Проверено"; expected.ManuallyNamed = true; }
            string directory = library.DirectoryFor(row.Id);
            foreach (var (i, track) in row.Tracks.Index())
            {
                string path = MediaTools.TrackPath(directory, track);
                var bytes = File.ReadAllBytes(path);
                Check(bytes.Length == 96_080 && bytes.AsSpan(0, RecordingWav.HeaderBytes)
                    .SequenceEqual(RecordingWav.Header(Frames)), "WAV");
                if (index == 0) expected.Tracks[i].Sha256 = Digest(path);
            }
            Check((row.Date - expected.Date).Duration().Ticks < 10, $"submillisecond date {row.Date:O}");
            expected.Date = row.Date;
            Check(row.Model == expected.Model && row.Pending?.Model == expected.Pending?.Model, "recognizer model");
            Check(RecorderCodec.Serialize(row).SequenceEqual(RecorderCodec.Serialize(expected)), "fields, routing, digest or phrases");
            if (index != 0) continue;
            var phrases = RecorderCodec.Deserialize<List<RecorderPhrase>>(File.ReadAllBytes(Path.Combine(directory, "transcript.json")));
            Check(phrases.SequenceEqual(row.Phrases) && File.ReadAllText(Path.Combine(directory, "transcript.txt")) == row.Transcript,
                "transcript sidecars");
            var links = File.ReadAllLines(library.Root + ".swift.links");
            Check(links.Length == Times.Length, "link count");
            foreach (var (link, time) in links.Zip(Times))
                Check(RecorderSession.ParseLink(link, out var id, out var instant) && id == row.Id &&
                    Math.Abs(instant - time) < 1e-14, "Swift deep link " + link);
        }
        if (!rename) return;
        library.SetFolder(new RecorderFolder { Id = Id(1), Name = "Материалы" });
        foreach (var row in rows) library.Update(row.Id, s => { s.Title += " · Проверено"; s.ManuallyNamed = true; });
        Links(library.Root, rows[0]);
    }

    public static async Task<int> Main(string[] args)
    {
        try
        {
            Check(args is ["create" or "rename" or "verify" or "mcp", _], "arguments");
            string root = Path.GetFullPath(args[1]);
            string parent = Path.GetDirectoryName(root)!;
            Check(Path.GetFileName(root) is "mac" or "windows" &&
                Path.GetFileName(parent).StartsWith("fari-interop.", StringComparison.Ordinal) &&
                File.Exists(Path.Combine(parent, ".fixture")), "isolated root required");
            if (args[0] == "mcp")
            {
                var mcp = new McpServer(root, (_, _, _) => throw new InvalidOperationException(), () => []);
                await mcp.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput());
                return 0;
            }
            using var library = new RecordingLibrary(root);
            library.Load();
            if (args[0] == "create") { CodecChecks(); Create(library); }
            else Read(library, args[0] == "rename");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
