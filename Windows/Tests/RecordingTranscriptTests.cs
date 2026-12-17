using System.Text;
using System.Text.Json;
using static Fari.Tests.LibraryTests;

namespace Fari.Tests;

internal static class RecordingTranscriptTests
{
    private static RecorderPhrase Phrase(RecorderTrack track, double start, double end, string text, int? speaker = null) =>
        new() { SourceId = track.Id, Start = start, End = end, Text = text, Speaker = speaker };

    internal static async Task Run(string root)
    {
        var mic = new RecorderTrack { Source = RecorderSource.Mic("private-device"), File = "private-path.wav" };
        var app = new RecorderTrack { Source = RecorderSource.App("private-uid", "Zoom") };
        var unused = new RecorderTrack { Source = RecorderSource.Mic("private-unused", "Не используется") };
        var recording = new RecorderSession
        {
            Title = "План", Notes = "Личная заметка", Duration = 4200, Model = "tiny",
            Date = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_123_456).ToOffset(TimeSpan.FromHours(3)),
            Tracks = [unused, app, mic],
            Phrases = [Phrase(unused, 0, 0, " \r\n\t")]
        };
        Check(!RecordingTranscript.HasText(recording) && RecordingTranscript.Text(recording) == "" &&
            RecordingTranscript.Markdown(recording) == "", "empty transcript");
        recording.Phrases.AddRange([Phrase(mic, 2, 3, "да", 7), Phrase(mic, 1, 2, " да ", 7)]);
        Check(RecordingTranscript.Text(recording) == "да да" && RecordingTranscript.Text(recording, true) == "[00:01] да да",
            "single voice, repeated words, no source metadata");
        Check(RecordingTranscript.Markdown(recording) == $"# План\n\n[00:01]({recording.Link(1)}) да да",
            "single voice Markdown");
        foreach (var format in new[] { FileExportFormat.Srt, FileExportFormat.Vtt })
        {
            string subtitles = HistoryPage.RenderTranscript(recording, format);
            Check(!subtitles.Contains(mic.Source.Name) && !subtitles.Contains("Голос") &&
                subtitles.Split("\nда\n").Length == 3, "single voice captions omit repeated labels, retain repeated words");
        }

        recording.Phrases =
        [
            Phrase(app, 3, 5, "Вторая", 1), Phrase(mic, 1, 2, "Первая"),
            Phrase(unused, 0, 2, "   "), Phrase(mic, 3, 6, "Вторая"),
            Phrase(mic, 11, 12, "После паузы"), Phrase(mic, 12, 14, "еще")
        ];
        string original = recording.Transcript;
        const string prefix = "A = Системный микрофон\nB = Zoom · Голос 1\n\n";
        const string body = "A: Первая\n\nB: Вторая\n\nA: Вторая\n\nПосле паузы еще";
        Check(RecordingTranscript.Text(recording) == prefix + body, "first appearance, stable ties and overlapping repeats");
        Check(RecordingTranscript.Text(recording, true) == prefix +
            "[00:01] A: Первая\n\n[00:03] B: Вторая\n\n[00:03] A: Вторая\n\n[00:11] После паузы еще",
            "sparse timestamps and no duplicate speaker on pause");
        Check(RecordingTranscript.Markdown(recording) ==
            "# План\n\n**A** = Системный микрофон  \n**B** = Zoom · Голос 1\n\n" +
            $"[00:01]({recording.Link(1)}) **A:** Первая\n\n[00:03]({recording.Link(3)}) **B:** Вторая\n\n" +
            $"[00:03]({recording.Link(3)}) **A:** Вторая\n\n[00:11]({recording.Link(11)}) После паузы еще",
            "linked paragraphs");

        var json = RecordingTranscript.Json(recording);
        using (var doc = JsonDocument.Parse(json))
        {
            var value = doc.RootElement;
            var tracks = value.GetProperty("tracks");
            var phrases = value.GetProperty("phrases");
            Check(value.GetProperty("version").GetInt32() == 1 && value.GetProperty("recordingID").GetGuid() == recording.Id &&
                value.GetProperty("date").GetInt64() == recording.Date.ToUnixTimeMilliseconds() &&
                value.GetProperty("title").GetString() == recording.Title && value.GetProperty("model").GetString() == "tiny" &&
                value.GetProperty("duration").GetDouble() == recording.Duration, "recording JSON metadata");
            Check(tracks.GetArrayLength() == 2 && tracks[0].GetProperty("id").GetGuid() == app.Id &&
                tracks[1].GetProperty("name").GetString() == mic.Source.Name && phrases.GetArrayLength() == 5 &&
                phrases[1].GetProperty("id").GetGuid() == recording.Phrases[0].Id &&
                phrases[1].GetProperty("sourceID").GetGuid() == app.Id && phrases[1].GetProperty("speaker").GetInt32() == 1 &&
                !phrases[0].TryGetProperty("speaker", out _) && phrases[2].GetProperty("text").GetString() == "Вторая",
                "stable JSON IDs and ties");
            Check(!json.Contains("private-") && !json.Contains("Не используется") && !json.Contains(unused.Id.ToString()) &&
                !json.Contains(recording.Notes) && RecordingTranscript.Json(recording) == json, "minimal stable JSON");
        }
        await Files(root, recording);
        await Excerpts(root, mic, app);
        Check(original == recording.Transcript, "history exports must not change the stored transcript");

        recording.Phrases = [Phrase(mic, 0, 20, "да"), Phrase(mic, 1, 2, "да"), Phrase(mic, 10, 59, "да"),
            Phrase(mic, 59.99, 60, "да"), Phrase(mic, 60, 61, "да")];
        Check(RecordingTranscript.Text(recording) == "да да да да\n\nда", "overlap is not silence, exact minute boundary");
        string graphemes = string.Concat(Enumerable.Repeat("е\u0308", 598));
        recording.Phrases = [Phrase(mic, 0, 1, graphemes), Phrase(mic, 1, 2, "🚲"), Phrase(mic, 2, 3, "да")];
        Check(RecordingTranscript.Text(recording) == graphemes + " 🚲\n\nда", "600 Unicode graphemes including spaces");
        recording.Phrases = Enumerable.Range(0, 28).Select(n => Phrase(mic, n, n + 1, "слово", n)).ToList();
        Check(RecordingTranscript.Text(recording).EndsWith("Z: слово\n\nAA: слово\n\nAB: слово"),
            "one source, many voices, spreadsheet labels");
        recording.Phrases = [Phrase(mic, 0, 1, "один"), Phrase(mic, 1, 2, "два", 0), Phrase(app, 2, 3, "три", 0)];
        app.Source.Name = mic.Source.Name;
        Check(RecordingTranscript.Text(recording).EndsWith("A: один\n\nB: два\n\nC: три"),
            "null and zero differ, coincident display names are not identity");
        recording.Title = "План [1] & <тема>\r\n# заголовок";
        app.Source.Name = "A_*|!";
        recording.Phrases = [Phrase(app, 3661.25, 3662, "[ссылка](x) & <b>\r\n    # тест"), Phrase(mic, 3662, 3663, "слово")];
        string markdown = RecordingTranscript.Markdown(recording);
        Check(markdown.StartsWith("# План \\[1\\] &amp; \\<тема\\> \\# заголовок\n\n**A** = A\\_\\*\\|\\!") &&
            markdown.Contains($"[1:01:01](fari://recording/{recording.Id:D}?t=3661.25)") &&
            markdown.Contains("\\[ссылка\\](x) &amp; \\<b\\>\n\\# тест"), "Markdown escaping and fractional link");
        Check(RecordingTranscript.Text(recording).Contains("[ссылка](x) & <b>\n    # тест"), "plain text is not Markdown");
    }

    private static async Task Excerpts(string root, RecorderTrack mic, RecorderTrack app)
    {
        var source = new RecorderSession
        {
            Duration = 90, Title = "Название вне интервала", Notes = "Личная заметка",
            Tracks = [mic, app],
            Phrases =
            [
                Phrase(mic, 2, 10, "до"), Phrase(mic, 20, 25, "после"),
                Phrase(mic, 10, 10, "точка"), Phrase(mic, 8, 11, "начало"),
                Phrase(mic, 20, 20, "граница"), Phrase(mic, 19.9999, 19.9999, "край"),
                Phrase(app, 10.1, 15, "скрытая дорожка"), Phrase(mic, 16, 23, "конец"),
                Phrase(app, 52, 53, "  ")
            ]
        };
        var selected = new HashSet<Guid> { mic.Id };
        var piece = RecordingTranscript.Excerpt(source, 10, 20, selected);
        Check(piece.Title == "Фрагмент записи" && piece.Id == source.Id && piece.Tracks.Single().Id == mic.Id &&
            RecordingTranscript.Text(piece, true) == "[00:08] начало точка\n\n[00:16] конец край",
            "whole overlapping phrases, point on left edge, omitted right edge, only active tracks");
        string md = RecordingTranscript.Markdown(piece);
        Check(md.StartsWith($"# Фрагмент записи\n\n[00:08]({source.Link(8)})") && !md.Contains(source.Title),
            "fragment links use original timestamps and a neutral title");
        string json = RecordingTranscript.Json(piece);
        using (var doc = JsonDocument.Parse(json))
        {
            var phrases = doc.RootElement.GetProperty("phrases");
            Check(phrases.GetArrayLength() == 4 && phrases[0].GetProperty("start").GetDouble() == 8 &&
                phrases[2].GetProperty("end").GetDouble() == 23 && phrases[2].GetProperty("id").GetGuid() == source.Phrases[7].Id &&
                !json.Contains(app.Source.Name) && !json.Contains(source.Title) && !json.Contains(source.Notes),
                "clip JSON preserves original phrase identity and boundaries");
        }
        var subtitles = RecordingTranscript.Excerpt(source, 10, 20, selected, subtitles: true);
        string srt = HistoryPage.RenderTranscript(subtitles, FileExportFormat.Srt);
        Check(srt.StartsWith("1\n00:00:00,000 --> 00:00:01,000\nначало") && !srt.Contains(mic.Source.Name) &&
            srt.Contains("2\n00:00:00,000 --> 00:00:00,001\n") &&
            srt.Contains("3\n00:00:06,000 --> 00:00:10,000\n") &&
            srt.Contains("4\n00:00:09,999 --> 00:00:10,000\n") && !srt.Contains("скрытая"),
            "relative SRT, stable order before clipping, one millisecond minimum at both edges");
        Check(HistoryPage.RenderTranscript(subtitles, FileExportFormat.Vtt).Contains("00:00:06.000 --> 00:00:10.000") &&
            source.Phrases[3].Start == 8 && source.Phrases[7].End == 23, "relative WebVTT never mutates the recording");
        Check(!RecordingTranscript.HasText(source, 52, 53, new HashSet<Guid> { app.Id }) &&
            !RecordingTranscript.HasText(source, 10, 20, new HashSet<Guid>()) &&
            RecordingTranscript.HasText(source, 10, 20, selected), "text availability respects tracks and blank phrases");
        var empty = RecordingTranscript.Excerpt(source, 12, 14, selected);
        var target = Path.Combine(root, "fragment.txt");
        await File.WriteAllTextAsync(target, "untouched");
        try
        {
            await HistoryPage.SaveTranscriptAsync(empty, FileExportFormat.Txt, false, target, _ => { });
            throw new Exception("Empty selection exported");
        }
        catch (InvalidOperationException) { }
        Check(await File.ReadAllTextAsync(target) == "untouched", "empty range never falls back to full transcript");
        foreach (var (from, to) in new[] { (0d, 0d), (20d, 10d), (-1d, 5d), (1d, 91d), (double.NaN, 5d) })
        {
            try { RecordingTranscript.Excerpt(source, from, to, selected); throw new Exception("Invalid range"); }
            catch (ArgumentOutOfRangeException) { }
        }
    }

    private static async Task Files(string root, RecorderSession recording)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "Export")).FullName;
        var target = Path.Combine(directory, "текст.txt");
        foreach (var format in Enum.GetValues<FileExportFormat>())
        {
            string path = Path.Combine(directory, "текст." + format.Extension());
            string text = HistoryPage.RenderTranscript(recording, format);
            await HistoryPage.SaveTranscriptAsync(recording, format, false, path, _ => { });
            Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(text)), "copy and file bytes match");
            if (format == FileExportFormat.Srt)
                Check(text.StartsWith("1\n00:00:01,000 --> 00:00:02,000\nСистемный микрофон. Первая") &&
                    text.Contains("Zoom · Голос 1. Вторая"), "SRT per-phrase timing and full speaker names");
            if (format == FileExportFormat.Vtt)
                Check(text.StartsWith("WEBVTT\n\n00:00:01.000 --> 00:00:02.000"), "WebVTT cue timestamps");
        }
        async Task Reject(string path, Action<string> validate)
        {
            try { await HistoryPage.SaveTranscriptAsync(recording, FileExportFormat.Txt, true, path, validate); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException) { return; }
            throw new Exception("Transcript export bypassed destination protection");
        }
        await Reject(target, _ => throw new IOException("blocked"));
        Check(File.ReadAllText(target) == RecordingTranscript.Text(recording), "failed validation preserved existing output");
        await Reject(Path.Combine(directory, "bad.md"), _ => { });
        var folder = Directory.CreateDirectory(Path.Combine(directory, "folder.txt"));
        await Reject(folder.FullName, _ => { });
        var other = Path.Combine(directory, "concurrent.txt");
        await Reject(other, path => File.WriteAllText(path, "concurrent"));
        Check(File.ReadAllText(other) == "concurrent", "a new file after the dialog is not overwritten");
        await HistoryPage.SaveTranscriptAsync(recording, FileExportFormat.Txt, true, target, _ => { });
        Check(File.ReadAllText(target) == RecordingTranscript.Text(recording, true), "confirmed overwrite and timed TXT");
    }
}
