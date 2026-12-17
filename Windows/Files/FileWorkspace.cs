using Avalonia.Controls;
using Avalonia.Threading;

namespace Fari;

/// One serial recognizer queue shared by the Files and transcript-history pages.
/// All commands and events run on the Avalonia UI thread.
public sealed class FileWorkspace : IDisposable
{
    private readonly FileArchive archive;
    private readonly Func<string> model;
    private readonly Func<string, string, IProgress<double>, CancellationToken, Task<IReadOnlyList<RecorderPhrase>>> recognize;
    private readonly List<FileTranscript> rows;
    private Task? worker, editing;
    private readonly HashSet<Task> revisions = [];
    private CancellationTokenSource? active, editCancel;
    private bool closing;
    private Guid? current;

    public bool KeepAudio { get; set; }
    public Action<string, double>? Listen { get; set; }
    public Action? StopListening { get; set; }
    public Action<string>? ValidateDestination { get; set; }
    public Func<bool>? IsPlaying { get; set; }
    public Func<string, CancellationToken, Task<string>>? EditText { get; set; }
    public Func<string, string, IProgress<double>, CancellationToken, Task<IReadOnlyList<RecorderPhrase>>>? RecognizeSpeakers { get; set; }
    public event Action? Changed;
    internal event Action? Progressed;
    public bool Busy => worker != null || editing != null || revisions.Count != 0;
    public bool Paused { get; private set; }
    public double Progress { get; private set; }
    public Guid? Editing { get; private set; }
    public IReadOnlyList<FileTranscript> Entries => rows;
    internal Action<string> Alert { get; }
    internal Guid? Added { get; private set; }
    internal bool Speakers { get; set; }
    internal bool Cancelling => active?.IsCancellationRequested == true;
    internal bool ConfirmingDeletion { get; set; }

    public FileWorkspace(string appDataPath, Func<string> model,
        Func<string, string, IProgress<double>, CancellationToken, Task<IReadOnlyList<RecorderPhrase>>> recognizeFile,
        Action<string> alert)
    {
        Dispatcher.UIThread.VerifyAccess();
        this.model = () => TranscriptModels.Preferred(model());
        recognize = recognizeFile;
        Alert = alert;
        archive = new(appDataPath, alert);
        try { rows = archive.Load(this.model()); }
        catch (Exception ex) { rows = []; alert("Не удалось открыть историю. " + ex.Message); }
    }

    public Control FilesPage() => new FilePane(this, history: false);
    public Control HistoryPage() => new FilePane(this, history: true);
    internal string AudioPath(FileTranscript row) => archive.Resolve(row);

    // Called on activation or when opening History. Do not reload the archive:
    // startup recovery may repair files, discard audio or interrupt live work.
    public void RefreshExternalTranscripts()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closing || Busy || ConfirmingDeletion || rows.Any(row => row.Active)) return;
        List<FileTranscript> fresh;
        try { fresh = archive.ReadExternal(rows.Select(row => row.Id).ToHashSet()); }
        catch (Exception ex) { Alert("Не удалось обновить историю. " + ex.Message); return; }
        if (fresh.Count == 0) return;
        // Keep the original in-memory objects, including unsaved edits.
        var merged = rows.Concat(fresh).OrderBy(row => row.Created).ToArray();
        rows.Clear();
        rows.AddRange(merged);
        Changed?.Invoke();
    }

    private bool Persist(FileTranscript row)
    {
        try { archive.Save(row); return true; }
        catch (Exception ex) { Alert("Не удалось сохранить историю. " + ex.Message); return false; }
    }

    private void Put(FileTranscript row)
    {
        int index = rows.FindIndex(x => x.Id == row.Id);
        if (index >= 0) rows[index] = row; else rows.Add(row);
    }

    public void Add(IEnumerable<string> paths)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (closing) return;
        int skipped = 0;
        string? reason = null;
        Guid? first = null;
        foreach (var path in paths)
        {
            try
            {
                string source = MediaTools.FileInput(path);
                if (rows.Any(x => x.Active && string.Equals(x.Source, source, StringComparison.OrdinalIgnoreCase))) continue;
                var row = new FileTranscript {
                    Name = Path.GetFileName(source), Source = source, Model = model(),
                    Speakers = !TranscriptModels.TinyOnly && Speakers && RecognizeSpeakers != null
                };
                if (!Persist(row)) break;
                rows.Add(row);
                first ??= row.Id;
            }
            catch (Exception ex) { skipped++; reason = ex.Message; }
        }
        if (skipped > 0) Alert($"Некоторые файлы не добавлены ({skipped}). {reason}");
        if (first.HasValue) { Added = first; Advance(); }
    }

    public Guid? AddDictation(string text, string model, string? audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath)) audioPath = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (audioPath != null) AddFailedDictation(audioPath, model, "Речь не распознана.");
            return null;
        }
        return AddVoice(text, model, audioPath, null);
    }

    public void AddFailedDictation(string audioPath, string model, string message) =>
        AddVoice("", model, audioPath, message);

    private Guid? AddVoice(string text, string name, string? audioPath, string? message)
    {
        Dispatcher.UIThread.VerifyAccess();
        Guid id = Guid.NewGuid();
        AudioStamp? stamp = null;
        if (audioPath != null)
        {
            try { (id, stamp) = archive.Managed(audioPath); }
            catch (Exception ex)
            {
                Alert("Не удалось проверить звук. " + ex.Message);
                if (message != null) return null;
            }
        }
        if (rows.Any(x => x.Id == id && (x.Ready || !x.Dictation || x.Active)))
        {
            Alert("Эта диктовка уже есть в истории.");
            return null;
        }
        var row = new FileTranscript {
            Id = id, Dictation = true, Name = "Диктовка", Model = name, Text = text, Audio = stamp,
            InQueue = message != null, Error = message, Retained = KeepAudio && stamp != null,
            Phase = message == null ? FilePhase.Done : FilePhase.Failed
        };
        bool saved = Persist(row);
        Put(saved ? row : row with { Error = "Не удалось сохранить историю. Скопируй текст до выхода." });
        if (saved && row.Ready) CleanupVoice(row);
        if (!row.Ready) Added = row.Id;
        Changed?.Invoke();
        return saved && row.Ready ? row.Id : null;
    }

    private void CleanupVoice(FileTranscript row)
    {
        if (!row.Dictation || row.Retained || row.Audio == null) return;
        try { archive.RemoveWave(row); }
        catch (Exception ex) { Alert("Текст сохранен. Не удалось удалить временный звук. " + ex.Message); }
    }

    public void Retry(Guid id, string? replacement = null)
    {
        if (closing || rows.Find(x => x.Id == id) is not { Active: false, Ready: false } old) return;
        try
        {
            var row = old with {
                Model = model(), Speakers = !TranscriptModels.TinyOnly && old.Speakers,
                Error = null, Phase = FilePhase.Waiting, InQueue = true
            };
            if (replacement != null && !row.Dictation)
            {
                string source = MediaTools.FileInput(replacement);
                row = row with { Source = source, Name = Path.GetFileName(source) };
            }
            if (!Persist(row)) return;
            Put(row);
            Added = row.Id;
            Advance();
        }
        catch (Exception ex) { Alert(ex.Message); }
    }

    public void SetPaused(bool value)
    {
        if (closing || Paused == value) return;
        Paused = value;
        Advance();
    }

    public void Cancel(Guid id)
    {
        if (current == id) active?.Cancel();
        else if (Editing == id) editCancel?.Cancel();
        else if (rows.Find(x => x.Id == id) is { Phase: FilePhase.Waiting } row)
        {
            var next = row with { Phase = FilePhase.Cancelled };
            Persist(next);
            Put(next);
        }
        Changed?.Invoke();
    }

    // Removing a finished queue item keeps the transcript and its timecodes.
    // A failed dictation stays retriable in History until explicitly deleted.
    public void RemoveFromQueue(Guid id)
    {
        if (rows.Find(x => x.Id == id) is not { InQueue: true } row || row.Active || Editing == id) return;
        if (!row.Ready && !row.Dictation) { Delete(id); return; }
        var next = row with { InQueue = false };
        if (Persist(next)) { Put(next); Changed?.Invoke(); }
    }

    public void Delete(Guid id)
    {
        if (rows.Find(x => x.Id == id) is not { Active: false } row || Editing == id) return;
        try { archive.Delete(row); rows.Remove(row); Changed?.Invoke(); }
        catch (Exception ex) { Alert("Не удалось удалить расшифровку. " + ex.Message); }
    }

    private void Advance()
    {
        if (worker == null && !closing && !Paused && rows.Any(x => x.Phase == FilePhase.Waiting))
            worker = RunQueue();
        Changed?.Invoke();
    }

    private async Task RunQueue()
    {
        await Task.Yield();
        try
        {
            while (!closing && !Paused && rows.Find(x => x.Phase == FilePhase.Waiting) is { } queued)
            {
                using var stop = new CancellationTokenSource();
                active = stop;
                current = queued.Id;
                Progress = 0;
                var row = queued with { Phase = FilePhase.Running };
                Put(row);
                Changed?.Invoke();
                var progress = new Progress<double>(value =>
                {
                    if (stop != active || stop.IsCancellationRequested || !double.IsFinite(value)) return;
                    value = Math.Clamp(value, 0, 1);
                    if (value - Progress < .002 && value < 1) return;
                    Progress = value;
                    Progressed?.Invoke();
                });
                FileTranscript? finished = null;
                try
                {
                    var fn = row.Speakers
                        ? RecognizeSpeakers ?? throw new InvalidOperationException("Разделение голосов пока недоступно.")
                        : recognize;
                    var token = stop.Token;
                    string path = archive.Resolve(row);
                    var phrases = await fn(path, row.Model, progress, token);
                    token.ThrowIfCancellationRequested();
                    var valid = phrases.Where(x => !string.IsNullOrWhiteSpace(x.Text)).Select(x => x with { }).ToArray();
                    if (valid.Length == 0) throw new InvalidDataException(TranscriptModels.TinyOnly
                        ? "Речь не распознана. Проверь звук." : "Речь не распознана. Проверь звук или выбери другую модель.");
                    if (valid.Any(p => !double.IsFinite(p.Start) || !double.IsFinite(p.End) || p.Start < 0 || p.End < p.Start || p.End > 999999999))
                        throw new InvalidDataException("Модель вернула некорректные таймкоды.");
                    finished = row with {
                        Phase = FilePhase.Done, Phrases = valid, Text = FileFormats.PlainText(valid),
                        Retained = row.Dictation && (row.Retained || KeepAudio), Error = null
                    };
                    await CommitAsync(finished, token);
                    Put(finished);
                    CleanupVoice(finished);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    var next = row with { Phase = closing ? FilePhase.Interrupted : FilePhase.Cancelled };
                    Persist(next);
                    Put(next);
                }
                catch (Exception ex)
                {
                    if (finished != null)
                    {
                        Put(finished with { Error = "Результат не сохранен. Скопируй текст до выхода." });
                        Alert("Не удалось сохранить историю. " + ex.Message);
                    }
                    else
                    {
                        var next = row with { Phase = FilePhase.Failed, Error = ex.Message };
                        Persist(next);
                        Put(next);
                    }
                }
                finally
                {
                    active = null;
                    current = null;
                    Progress = 0;
                    Changed?.Invoke();
                }
            }
        }
        finally { active = null; current = null; worker = null; Changed?.Invoke(); }
    }

    private async Task CommitAsync(FileTranscript row, CancellationToken token,
        FileTranscript? expected = null, bool automatic = false)
    {
        if (automatic) await Task.Yield();
        string part = await Task.Run(() => archive.Prepare(row), token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (expected != null && (closing || !ReferenceEquals(rows.Find(x => x.Id == row.Id), expected) ||
                (automatic && Editing == row.Id) || !archive.Matches(expected)))
                throw new InvalidOperationException("Расшифровка изменилась или удалена. Текст оставлен без изменений.");
            archive.Commit(row.Id, part);
            // Publish in the same UI turn as the rename. Do not revive a row
            // if a delete is dispatched between asynchronous continuations.
            if (expected != null) Put(row);
        }
        finally { FileArchive.Clean(part); }
    }

    public async Task StoreRevisionAsync(Guid id, string text, CancellationToken ct)
    {
        Dispatcher.UIThread.VerifyAccess();
        ct.ThrowIfCancellationRequested();
        if (closing || Editing == id || string.IsNullOrWhiteSpace(text) ||
            rows.Find(x => x.Id == id) is not { Ready: true, Revision: null, Error: null } row)
            throw new InvalidOperationException("Не удалось сохранить обработанный текст. Используй исходный.");
        var next = row with { Revision = text };
        var pending = CommitAsync(next, ct, row, automatic: true);
        revisions.Add(pending);
        try { await pending; }
        finally { revisions.Remove(pending); Changed?.Invoke(); }
    }

    public Task EditAsync(Guid id)
    {
        if (editing != null || closing || EditText == null || rows.Find(x => x.Id == id) is not { Ready: true } row)
            return Task.CompletedTask;
        Editing = id;
        editCancel = new();
        editing = Edit(row, EditText, editCancel);
        Changed?.Invoke();
        return editing;
    }

    private async Task Edit(FileTranscript row, Func<string, CancellationToken, Task<string>> edit, CancellationTokenSource stop)
    {
        await Task.Yield();
        try
        {
            var revised = await edit(row.Text, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(revised)) throw new IOException("Пустой результат обработки.");
            var next = row with { Revision = revised };
            await CommitAsync(next, stop.Token, row);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { Alert("Не удалось обработать текст. " + ex.Message); }
        finally { editing = null; Editing = null; editCancel = null; stop.Dispose(); Changed?.Invoke(); }
    }

    internal void ValidateExport(string path)
    {
        CheckExport(path);
        ValidateDestination?.Invoke(path);
    }

    internal void CheckExport(string path)
    {
        if (archive.ProtectedPath(path) || rows.Any(row => row.Source != null &&
            string.Equals(Path.GetFullPath(path), row.Source, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Выбери другое имя. Файл принадлежит истории или очереди.");
    }

    public async Task ShutdownAsync()
    {
        Dispose();
        var pending = revisions.ToArray();
        await Task.WhenAll(worker ?? Task.CompletedTask, editing ?? Task.CompletedTask);
        foreach (var task in pending)
        {
            // The caller handles a rejected automatic revision and inserts
            // the original. Shutdown only waits for staging-file cleanup.
            try { await task; } catch (Exception) when (closing) { }
        }
    }

    public void Dispose()
    {
        if (closing) return;
        closing = true;
        active?.Cancel();
        editCancel?.Cancel();
    }
}
