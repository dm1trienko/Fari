using Avalonia.Threading;

namespace Fari;

internal sealed class SessionJob(string title, CancellationTokenSource owner) : IDisposable
{
    internal string Title { get; set; } = title;
    internal double Progress { get; set; }
    internal CancellationToken Token => owner.Token;
    internal Task Work { get; set; } = Task.CompletedTask;
    internal void Cancel() => owner.Cancel();
    public void Dispose() => owner.Dispose();
}

internal sealed partial class SessionHost
{
    private readonly Dictionary<Guid,SessionJob> jobs = [];
    // A long import or recognition must never keep another recording from being captured.
    private readonly SemaphoreSlim processor = new(1,1);
    internal SessionJob? Job(Guid? id) => jobs.GetValueOrDefault(id ?? Guid.Empty);
    internal bool Processing => jobs.Count > 0;
    internal event Action<Guid>? JobUpdated;
    internal event Action<Guid?>? BeforeChange;

    // Only an explicit retry can switch an interrupted x64 job to tinyASR.
    internal static RecorderPreparation ResumePlan(RecorderPreparation saved) =>
        TranscriptModels.TinyOnly ? saved with {
            Model = saved.Model == null ? null : TranscriptModels.Preferred(saved.Model), Speakers = false
        } : saved;

    internal Task PrepareAsync(Guid id, RecorderPreparation plan, IReadOnlySet<Guid>? selected = null)
    {
        if (selected is {Count:0}) { Alert("Выбери дорожки для расшифровки."); return Task.CompletedTask; }
        if (plan.Model != null && !AvailableModels.Contains(plan.Model))
        {
            Alert(TranscriptModels.TinyOnly ? "Проверь комплект файлов tinyASR."
                : "Сначала загрузи модель в настройках или выбери другую для расшифровки.");
            return Task.CompletedTask;
        }
        if (plan.Speakers && plan.Model != null && !SpeakersInstalled)
        {
            Alert(TranscriptModels.TinyOnly ? TranscriptModels.TinyOnlyMessage : "Загрузи модуль разделения голосов в настройках.");
            return Task.CompletedTask;
        }
        string name = plan.Model == null ? "Подготовка звука" : plan.Speakers ? "Расшифровка с голосами" : "Расшифровка";
        var snapshot = plan with { };
        return ProcessAsync(id,name,async (library,progress,ct) =>
        {
            await audioJobs.PrepareAsync(library,id,snapshot.Model,selected,snapshot.SmartName,snapshot.Speakers,
                snapshot.Convert,progress,ct).ConfigureAwait(false);
        });
    }

    internal Task ImportAsync(string path, Guid? folder, bool stereo)
    {
        Guid? imported = null;
        return ProcessAsync(Guid.Empty, "Импорт аудио", async (library,p,ct) =>
        {
            imported = (await audioJobs.ImportAsync(library,path,folder,stereo,p,ct).ConfigureAwait(false)).Id;
        }, () => { if (imported.HasValue) OpenRecording(imported.Value); });
    }

    internal Task ExportAsync(RecorderSession item, IReadOnlyList<RecorderTrack> tracks, AudioVersion version,
        string path, RecorderQuality quality, double start, double end, bool overwrite)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start || end > item.Duration+.001)
            throw new ArgumentOutOfRangeException(nameof(start),"Проверь границы фрагмента.");
        CheckDestination(path);
        var mix = tracks.Where(t => t.Duration > start).Select(t => t.DeepCopy()).ToArray();
        if (mix.Length == 0) throw new InvalidOperationException("В выбранном месте нет звука.");
        return ProcessAsync(item.Id,"Экспорт аудио",async (library,progress,ct) =>
        {
            var stream = Media.MixAsync(library.DirectoryFor(item.Id),mix,version,start,end,ct);
            await Media.EncodeAsync(stream,path,quality,end-start,progress,ct,overwrite).ConfigureAwait(false);
        }, () => Alert("Сохранено в " + Path.GetFileName(path)));
    }

    internal void CheckDestination(string path)
    {
        static bool Inside(string file, string folder) => Path.GetFullPath(file).StartsWith(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        if (Inside(path, Library.Root) || Inside(path,Paths.Data) || Inside(path,AppContext.BaseDirectory))
            throw new IOException("Для экспорта выбери папку за пределами библиотеки и папки программы.");
        Files.CheckExport(path);
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Выбери обычный файл, а не ссылку.");
    }

    private Task ProcessAsync(Guid id,string title,Func<RecordingLibrary,IProgress<double>,CancellationToken,Task> process,
        Action? complete = null)
    {
        if (!LibraryAvailable || closing) { Alert("Библиотека недоступна."); return Task.CompletedTask; }
        if (jobs.ContainsKey(id)) { Alert("Дождись завершения текущей задачи."); return Task.CompletedTask; }
        var library = Library;
        var job = new SessionJob(jobs.Count == 0 ? title : "В очереди",CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token));
        jobs.Add(id,job);
        JobUpdated?.Invoke(id);
        job.Work = Run();
        return job.Work;

        async Task Run()
        {
            await Task.Yield();
            try
            {
                await processor.WaitAsync(job.Token);
                try
                {
                    job.Title = title;
                    JobUpdated?.Invoke(id);
                    int previous = -1;
                    var progress = new InlineProgress<double>(value =>
                    {
                        int percent = (int)Math.Clamp(value * 100,0,100);
                        if (Interlocked.Exchange(ref previous,percent) == percent) return;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (closing || Job(id) != job) return;
                            job.Progress = percent / 100.0;
                            JobUpdated?.Invoke(id);
                        });
                    });
                    await Task.Run(() => process(library,progress,job.Token),job.Token);
                }
                finally { processor.Release(); }
                if (!closing) complete?.Invoke();
            }
            catch (OperationCanceledException) when (job.Token.IsCancellationRequested)
            {
                if (!closing) Alert(id == Guid.Empty ? "Импорт отменен." : "Обработка остановлена. Запись сохранена.");
            }
            catch (Exception ex) { Alert(ex.Message); }
            finally
            {
                jobs.Remove(id);
                job.Dispose();
                if (!closing) { ReloadCatalog(); JobUpdated?.Invoke(id); }
            }
        }
    }

    internal RecorderSession? Edit(Guid id,Action<RecorderSession> action, bool notify = true)
    {
        try
        {
            if (!LibraryAvailable) throw new IOException("Библиотека недоступна.");
            var session = Library.Update(id,action);
            if (notify) ReloadCatalog();
            return session;
        }
        catch (Exception e) { Alert("Не удалось сохранить изменения. " + e.Message); return null; }
    }
    internal void MoveToTrash(IEnumerable<Guid> ids, bool restore = false)
    {
        if (!LibraryAvailable) throw new IOException("Библиотека недоступна.");
        Player.Pause();
        try
        {
            foreach (var id in ids)
            {
                if (jobs.ContainsKey(id)) throw new InvalidOperationException("Дождись окончания обработки записи.");
                BeforeChange?.Invoke(id);
                if (restore) Library.Restore(id);
                else Library.Trash(id);
            }
        }
        finally { ReloadCatalog(); }
    }
}
