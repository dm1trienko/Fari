using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Security.Cryptography;

namespace Fari.Tests;

public static class FileTests
{
    private static void Check(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 1000 && !done(); i++) await Task.Delay(5);
        Check(done(), "Timed out waiting for the transcript queue");
    }

    private static string Wave(string folder, string? name = null)
    {
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, name ?? $"{Guid.NewGuid():D}.wav");
        using var output = new RecordingWav(file);
        output.Write(Enumerable.Repeat((short)300, 2048).ToArray(), 0);
        return file;
    }

    private static IReadOnlyList<RecorderPhrase> Phrases(string name)
    {
        List<RecorderPhrase> phrases = [
            new() { Start = 0.125, End = 1.125, Text = $"Текст из файла {name}.", Speaker = 1 },
            new() { Start = 2.25, End = 4, Text = "С чего начнем?", Speaker = 2 }
        ];
        if (name.Contains("выставки"))
        {
            string[] replies = [
                "У входа в зал мы поставим большую карту города. Если коснуться точки на карте, можно будет услышать, что там происходит ранним утром, днем и поздно вечером.",
                "Для начала давайте послушаем запись с набережной. Слышно, как вода плещется у каменной лестницы. Через несколько секунд на другой стороне реки начинает звонить колокол, а потом совсем рядом проезжает велосипед.",
                "В следующем зале мы соберем звуки из мастерских. Мне нравится идея дать посетителям возможность смешивать дорожки и следить за тем, как меняется общее впечатление.",
                "Еще хотим поставить будку для записи. Каждый сможет оставить короткую историю о своем районе и сохранить ее на телефон.",
                "Как лучше расположить наушники, чтобы за ними не приходилось тянуться? Предлагаю завтра проверить это на макете. Заодно посмотрим, сколько времени занимает переход между залами."
            ];
            for (int i = 0; i < 80; i++)
                phrases.Add(new RecorderPhrase { Start = 6 + i * 18, End = 20 + i * 18, Text = replies[i % replies.Length], Speaker = i % 2 + 1 });
        }
        return phrases;
    }

    public static async Task Run()
    {
        Dispatcher.UIThread.VerifyAccess();
        string root = Directory.CreateTempSubdirectory("fari-files-").FullName;
        try
        {
            await QueueAndViews(Path.Combine(root, "queue"));
            if (TranscriptModels.TinyOnly) await RetrySharedQueue(Path.Combine(root, "shared"));
            await VoiceAndRecovery(Path.Combine(root, "recovery"));
            await Revisions(Path.Combine(root, "style"));
            await FailedCommit(Path.Combine(root, "failure"));
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("PASS: file queue, cancel, retry, styles, subtitles, history, failed save, recovery and private WAV ownership");
    }

    private static async Task RetrySharedQueue(string folder)
    {
        string file = Wave(folder, "Разговор.wav");
        var notices = new List<string>();
        var archive = new FileArchive(folder, notices.Add);
        var saved = new FileTranscript {
            Model = "gigaMultilingual", Speakers = true, Name = Path.GetFileName(file),
            Source = file, Phase = FilePhase.Running
        };
        archive.Save(saved);
        using var ws = new FileWorkspace(folder, () => "gigaMultilingual", (_, model, _, _) =>
        {
            Check(model == "tiny", "x86 retried a file with the x64 model");
            return Task.FromResult<IReadOnlyList<RecorderPhrase>>([new() { Text = "Готово", End = 1 }]);
        }, notices.Add);
        Check(ws.Entries.Single() is { Phase: FilePhase.Interrupted, Speakers: true }, "x86 changed the queue without a retry");
        ws.Retry(saved.Id);
        await Until(() => !ws.Busy);
        Check(archive.Load("tiny").Single() is { Ready: true, Model: "tiny", Speakers: false } && notices.Count == 0,
            "x86 could not retry an interrupted x64 speaker job");
    }

    private static async Task QueueAndViews(string folder)
    {
        string first = Wave(folder, "Открытие выставки.wav");
        string second = Wave(folder, "Беседа о музыке.wav");
        string third = Wave(folder, "План занятия.wav");
        byte[] source = SHA256.HashData(File.ReadAllBytes(first));
        int calls = 0, concurrent = 0, maximum = 0;
        bool fail = true;
        string model = "tiny";
        var notices = new List<string>();
        async Task<IReadOnlyList<RecorderPhrase>> Recognize(string file, string selected, IProgress<double> progress, CancellationToken token)
        {
            calls++;
            maximum = Math.Max(maximum, ++concurrent);
            try
            {
                progress.Report(.37);
                if (calls == 1) await Task.Delay(Timeout.Infinite, token);
                if (file == second && fail) throw new InvalidDataException("Синтетический сбой");
                await Task.Delay(5, token);
                return Phrases(Path.GetFileName(file));
            }
            finally { concurrent--; }
        }
        using var ws = new FileWorkspace(folder, () => model, Recognize, notices.Add);
        if (!TranscriptModels.TinyOnly) ws.RecognizeSpeakers = Recognize;
        ws.EditText = (text, _) => Task.FromResult("Новая версия. " + text);
        (string, double)? heard = null;
        bool playing = false;
        ws.Listen = (path, seconds) => { heard = (path, seconds); playing = true; };
        ws.IsPlaying = () => playing;
        ws.StopListening = () => playing = false;
        var page = ws.FilesPage();
        var container = new Border { Background = Theme.Base, Padding = new Thickness(24, 18), Child = page };
        var window = new Window { Width = 1100, Height = 680, Content = container };
        window.Show();
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        T Find<T>(string id) where T : Control => window.GetVisualDescendants().OfType<T>()
            .FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == id)
            ?? throw new InvalidOperationException("Missing control " + id);
        void Click(string id)
        {
            Find<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
        }
        void Snapshot(string name)
        {
            Layout();
            string? directory = Environment.GetEnvironmentVariable("FARI_FILE_SNAPSHOTS");
            if (string.IsNullOrEmpty(directory)) return;
            Directory.CreateDirectory(directory);
            using var image = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame");
            image.Save(Path.Combine(directory, name + ".png"));
        }
        try
        {
            Layout();
            Snapshot("empty");
            if (!TranscriptModels.TinyOnly) Find<CheckBox>("fari.files.speakers").IsChecked = true;
            else Check(!window.GetVisualDescendants().OfType<CheckBox>()
                .Any(c => AutomationProperties.GetAutomationId(c) == "fari.files.speakers"), "x86 offered diarization");
            ws.Add([first, second, first, third]);
            await Until(() => ws.Progress >= .37);
            Layout();
            Check(ws.Entries.Count == 3 && ws.Entries[0].Speakers == !TranscriptModels.TinyOnly, "Duplicate queue row or lost diarization request");
            var firstId = ws.Entries[0].Id;
            var secondId = ws.Entries[1].Id;
            var thirdId = ws.Entries[2].Id;
            Snapshot("progress");
            Click("fari.files.pause");
            Click("fari.files.cancel");
            await Until(() => !ws.Busy);
            Check(calls == 1 && ws.Paused && ws.Entries[0].Phase == FilePhase.Cancelled, "Cancel affected waiting rows");
            ws.Cancel(thirdId);
            ws.SetPaused(false);
            await Until(() => !ws.Busy);
            Check(ws.Entries[1].Phase == FilePhase.Failed && ws.Entries[2].Phase == FilePhase.Cancelled, "Failed/cancelled queue states");
            fail = false;
            model = "giga";
            ws.Retry(firstId);
            ws.Retry(secondId);
            ws.Retry(thirdId);
            await Until(() => !ws.Busy);
            Check(maximum == 1 && ws.Entries.All(x => x.Ready && x.Model == (TranscriptModels.TinyOnly ? "tiny" : model)), "Parallel queue or wrong retry model");
            var row = ws.Entries[0];
            await ws.EditAsync(row.Id);
            var revised = ws.Entries[0];
            Check(revised.Revision == "Новая версия. " + row.Text && revised.Text == row.Text, "Style overwrote original");
            string srt = Path.Combine(folder, "result.srt");
            await ws.SaveAsync(srt, row, FileExportFormat.Srt);
            Check(File.ReadAllText(srt).Contains("00:00:00,125 --> 00:00:01,125"), "Subtitle precision");
            Check(FileFormats.Render(row, FileExportFormat.Vtt).StartsWith("WEBVTT\n\n00:00:00.125"), "WebVTT");
            Check(!FileFormats.Render(row, FileExportFormat.Json).Contains(folder), "Export leaked private path");
            Check(FileFormats.Render(revised, FileExportFormat.Txt, true) == revised.Revision, "Wrong copy version");
            try { await ws.SaveAsync(first, row, FileExportFormat.Txt); throw new Exception("Overwrote source file"); }
            catch (IOException) { }
            ws.ValidateDestination = path => { ws.CheckExport(path); throw new IOException("Protected"); };
            try { await ws.SaveAsync(srt, row, FileExportFormat.Srt); throw new Exception("Bypassed protected destination"); }
            catch (IOException ex) when (ex.Message == "Protected") { }
            finally { ws.ValidateDestination = null; }
            var queue = Find<ListBox>("fari.files.queue");
            queue.SelectedIndex = 0;
            foreach (var size in new[] { (700, 470), (820, 560), (1100, 680), (1440, 820), (2560, 1360) })
            {
                window.Width = size.Item1; window.Height = size.Item2;
                Layout();
                await Task.Delay(20);
                Snapshot("files-" + size.Item1);
                var text = Find<SelectableTextBlock>("fari.files.text");
                Check(text.Bounds.Width > size.Item1 * .38 && text.Bounds.Width < 1140 && text.Bounds.Height > 0,
                    "Transcript body lost at " + size.Item1);
                Check(Find<Button>("fari.files.copy").Bounds.Width > 60, "Copy button unavailable");
            }
            bool originalTheme = Theme.Dark;
            try
            {
                Theme.SetDark(!originalTheme);
                Layout();
                await Task.Delay(20);
                Snapshot("alternate-theme");
            }
            finally { Theme.SetDark(originalTheme); }
            Click("fari.files.copy");
            Check(window.Clipboard != null && await window.Clipboard.TryGetTextAsync() == row.Text, "Copied text differs from visible version");
            Click("fari.files.version.1");
            Snapshot("timed");
            Click("fari.files.cue." + row.Phrases[1].Id);
            Check(heard == (first, 2.25), "Wrong file or timestamp passed to player");
            Click("fari.files.listen");
            Check(!playing, "Stop button failed after a timestamp jump");
            Click("fari.files.version.2");
            Check(Find<SelectableTextBlock>("fari.files.text").Text == revised.Revision, "Revision tab not showing edited text");
            ws.RemoveFromQueue(firstId);
            Check(ws.Entries[0].Ready && !ws.Entries[0].InQueue, "Removing a row destroyed history");
            ws.AddDictation("Только текст в истории", model, null);
            container.Child = ws.HistoryPage();
            window.Width = 1100; window.Height = 680;
            Layout();
            Snapshot("history");
            var search = Find<TextBox>("fari.transcripts.search");
            search.Text = "открытие";
            Layout();
            var matches = Find<ListBox>("fari.transcripts.list");
            Check(matches.ItemCount == 1 && matches.SelectedItem is FileTranscript { Revision: not null }, "History search or revision lost");
            search.Text = "нет_совпадений";
            Layout();
            Check(matches.ItemCount == 0, "Empty query result");
            Click("fari.transcripts.reset");
            Check(matches.ItemCount == 4, "Search reset");
            container.Child = page;
            Layout();
            await ws.ShutdownAsync();
            using var again = new FileWorkspace(folder, () => model, Recognize, notices.Add);
            Check(again.Entries.Count == 4 && again.Entries.Single(x => x.Id == firstId).Revision == revised.Revision,
                "Files not restored");
            again.Delete(firstId);
            Check(source.SequenceEqual(SHA256.HashData(File.ReadAllBytes(first))), "User audio changed");
            Check(notices.Count == 0, string.Join("; ", notices));
        }
        finally { window.Close(); }
    }

    private static async Task VoiceAndRecovery(string root)
    {
        string folder = Path.Combine(root, "Dictations");
        var notices = new List<string>();
        int calls = 0;
        async Task<IReadOnlyList<RecorderPhrase>> Recognize(string path, string _, IProgress<double> p, CancellationToken token)
        {
            calls++;
            if (calls == 1) await Task.Delay(Timeout.Infinite, token);
            return Phrases("диктовка");
        }
        string temporary, kept, pending;
        using (var ws = new FileWorkspace(root, () => "tiny", Recognize, notices.Add))
        {
            temporary = Wave(folder);
            ws.AddDictation("Привет", "tiny", temporary);
            Check(!File.Exists(temporary) && ws.Entries.Single().Text == "Привет", "Default dictation audio did not retire");
            kept = Wave(folder);
            ws.KeepAudio = true;
            ws.AddDictation("Сохрани аудио", "tiny", kept);
            ws.KeepAudio = false;
            Check(File.Exists(kept), "Retained WAV disappeared");
            pending = Wave(folder);
            ws.AddFailedDictation(pending, "tiny", "Нужен повтор");
            Check(File.Exists(pending), "Failed dictation discarded");
            ws.Retry(ws.Entries.Last().Id);
            await Until(() => calls == 1);
            await ws.ShutdownAsync();
        }
        string crash = Wave(folder);
        using (var input = File.OpenWrite(crash)) input.Write(RecordingWav.Header(0));
        string malformed = Path.Combine(root, "Transcripts", $"{Guid.NewGuid():D}.json");
        File.WriteAllText(malformed, "{damaged");
        string external = Wave(root);
        using (var restored = new FileWorkspace(root, () => "tiny", Recognize, notices.Add))
        {
            Check(calls == 1 && !restored.Busy, "Restart silently processed private audio");
            Check(notices.Count == 1 && File.ReadAllText(malformed) == "{damaged", "Damaged row overwritten or not reported");
            Check(restored.Entries.Count(x => x.Phase == FilePhase.Interrupted) == 2, "Interrupted task or orphan missing");
            Check(RecordingWav.Header(2048).SequenceEqual(File.ReadAllBytes(crash).Take(80)), "Orphan header not repaired");
            foreach (var id in restored.Entries.Where(x => !x.Ready).Select(x => x.Id).ToArray()) restored.Retry(id);
            await Until(() => !restored.Busy);
            Check(restored.Entries.All(x => x.Ready) && !File.Exists(pending) && !File.Exists(crash), "Retry failed to persist text and retire temporary WAVs");
            restored.AddDictation("Проверка внешнего файла", "tiny", external);
            Check(File.Exists(external) && File.Exists(kept), "Unmanaged audio deleted");
            var retained = restored.Entries.Single(x => x.Retained);
            restored.Delete(retained.Id);
            Check(!File.Exists(kept), "Explicit deletion left retained audio");
            restored.KeepAudio = true;
            string changed = Wave(folder);
            restored.AddDictation("Текст", "tiny", changed);
            using (var append = File.Open(changed, FileMode.Append, FileAccess.Write)) append.Write([42, 0]);
            restored.Delete(restored.Entries.Last().Id);
            Check(File.Exists(changed), "A different WAV at the retained path was removed");
        }
    }

    private static async Task Revisions(string root)
    {
        FileWorkspace Open() => new(root, () => "tiny", (_, _, _, _) => throw new Exception(),
            message => throw new InvalidOperationException("Unexpected workspace error " + message));
        using var ws = Open();
        Guid Dictate(string text)
        {
            string path = Wave(Path.Combine(root, "Dictations"));
            ws.AddDictation(text, "tiny", path);
            return Guid.Parse(Path.GetFileNameWithoutExtension(path));
        }
        static async Task Rejected(Task task, string message)
        {
            try { await task; }
            catch (InvalidOperationException) { return; }
            throw new Exception(message);
        }

        var good = Dictate("Я иду домой");
        await ws.StoreRevisionAsync(good, "Я иду домой.", default);
        await Rejected(ws.StoreRevisionAsync(good, "Другая версия.", default), "Overwrote a revision");
        var deleted = Dictate("Удали до ответа");
        var pending = ws.StoreRevisionAsync(deleted, "Нельзя восстанавливать.", default);
        ws.Delete(deleted);
        await Rejected(pending, "A late response revived a deleted dictation");
        var changed = Dictate("Не изменять");
        using (var other = Open()) await other.StoreRevisionAsync(changed, "Ручная правка.", default);
        await Rejected(ws.StoreRevisionAsync(changed, "Устаревший ответ.", default), "An external edit was overwritten");
        var collision = Dictate("Два ответа");
        var simultaneous = new[] { ws.StoreRevisionAsync(collision, "Первая версия.", default),
            ws.StoreRevisionAsync(collision, "Вторая версия.", default) };
        try { await Task.WhenAll(simultaneous); }
        catch (InvalidOperationException) { }
        Check(simultaneous.Count(x => x.IsCompletedSuccessfully) == 1, "A stale response replaced a newer revision");
        var cancelled = Dictate("Отмена");
        using var stop = new CancellationTokenSource();
        var cancelledTask = ws.StoreRevisionAsync(cancelled, "Отмена.", stop.Token);
        stop.Cancel();
        try { await cancelledTask; throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { }
        await ws.ShutdownAsync();
        using var restored = Open();
        Check(restored.Entries.Single(x => x.Id == good) is { Revision: "Я иду домой.", Text: "Я иду домой" },
            "Automatic style did not persist alongside the original");
        Check(restored.Entries.All(x => x.Id != deleted), "Deleted revision returned on restart");
        Check(restored.Entries.Single(x => x.Id == changed).Revision == "Ручная правка.", "External change lost");
        Check(restored.Entries.Single(x => x.Id == cancelled).Revision == null, "Cancelled style was committed");
    }

    private static Task FailedCommit(string root)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Transcripts"), "blocked");
        var errors = new List<string>();
        using var ws = new FileWorkspace(root, () => "tiny", (_, _, _, _) => throw new Exception(), errors.Add);
        string wave = Wave(Path.Combine(root, "Dictations"));
        ws.AddDictation("Важная мысль", "tiny", wave);
        Check(File.Exists(wave) && errors.Count > 0 && ws.Entries.Single().Text == "Важная мысль", "Loss after failed save");
        return Task.CompletedTask;
    }
}
