using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using static Fari.RecordingPhase;

namespace Fari;

internal enum Section { Record, Files, History, Settings }

/// <summary>UI-thread owner of the recorder, library, dictation and background jobs.
/// All pages observe the same snapshots. No page owns an open audio device.</summary>
internal sealed partial class SessionHost : IStudioHost, ISettingsHost, IAutomationHost, IAsyncDisposable
{
    internal readonly AppPaths Paths;
    internal readonly Preferences Pref;
    private readonly PreferencesStore store;
    private readonly IAudioPlatform audio;
    private readonly WindowsPlatform? platform;
    private readonly SpeechService speech;
    private readonly SpeakerService speakers;
    private readonly LocalEditor editor;
    internal readonly FileWorkspace Files;
    internal readonly AudioPlayer Player;
    internal readonly MediaTools Media;
    private readonly AudioJobs audioJobs;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer pulse = new() { Interval = TimeSpan.FromMilliseconds(85) };
    private readonly DispatcherTimer saveDelay = new() { Interval = TimeSpan.FromMilliseconds(320) };
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Queue<string> startupNotices = new();
    private readonly bool interactive;
    private RecordingEngine recorder;
    private string? storageProblem;
    private bool readOnlyPreferences, loading = true, refreshing, switching, closing, ready, dirty;
    private bool commandPending, haveDevices;
    private Task? command;
    private RecorderProfile? automatedProfile;
    private RecorderProfile? pendingEdit, appliedProfile;
    private Task? editing;
    private string? activeCall;
    private DateTimeOffset? stopTime;
    private long revision;
    internal RecordingLibrary Library { get; private set; }
    internal bool LibraryAvailable => !loading && storageProblem == null && !switching;
    internal bool Busy => commandPending || Status.Phase != Idle || Dictating || checkingInput || switching;
    internal Window? Owner { get; set; }
    internal bool Closing => closing;
    internal event Action<Section, Guid?, double>? Navigate;
    internal event Action<string>? Notification;
    internal event Action? CatalogChanged;
    internal event Action? Tick;
    internal event Action<CallRule, AudioApplication>? CallPrompt;
    internal event Action<string>? CallDismissed;
    public event Action? Changed;
    public event Action? SettingsChanged;

    public RecorderProfile Profile => automatedProfile ?? Pref.Profiles.First(p => p.Mode == Pref.Mode);
    public IReadOnlyList<RecorderProfile> Profiles => [.. Pref.Profiles, .. Pref.Presets];
    public IReadOnlyList<RecorderProfile> Presets => Pref.Presets;
    public IReadOnlyList<StudioFolder> Folders { get; private set; } = [];
    public IReadOnlyList<StudioRecent> Recent { get; private set; } = [];
    public RecordingStatus Status => recorder.Status is {Phase:Idle} ? RecordingStatus.Idle : recorder.Status;
    public AudioDevices Devices { get; private set; } = AudioDevices.Empty;
    public string? Warning { get; private set; }
    public string? StartProblem
    {
        get
        {
            if (closing || loading) return "Открываю библиотеку…";
            if (storageProblem != null) return storageProblem;
            if (switching) return "Подожди, пока завершится перенос библиотеки.";
            if (commandPending) return "Подготовка записи…";
            if (Dictating) return "Сначала заверши диктовку.";
            if (checkingInput) return "Сначала заверши проверку звука.";
            if (VirtualMicActive) return "Сначала отключи виртуальный микрофон.";
            if (WindowsAudioPlatform.RouteProblem(Profile.Sources, Devices) is { } problem) return problem;
            var live = Profile.Sources.Where(s => s.Record && !s.Muted).ToArray();
            if (live.Length == 0) return "Включи запись хотя бы для одного источника.";
            if (Profile.Mode == RecorderMode.Conversation)
            {
                if (live.All(s => s.Kind != RecorderSourceKind.Microphone)) return "Для разговора включи микрофон.";
                if (live.All(s => s.Kind == RecorderSourceKind.Microphone)) return "Добавь приложение или звук компьютера.";
                if (haveDevices && Status.Phase == Idle && !live.Where(s => s.Kind == RecorderSourceKind.Microphone)
                    .Any(m => Devices.Inputs.Any(d => m.Uid == null ? d.IsDefault :
                        d.Uid.Equals(m.Uid,StringComparison.OrdinalIgnoreCase) || Profile.FallbackMic && d.IsDefault && !d.IsVirtual)))
                    return "Микрофон недоступен. Подключи его или выбери другой.";
            }
            return null;
        }
    }

    internal SessionHost(AppPaths paths, IAudioPlatform? audioPlatform = null, string? resources = null, bool interactive = true)
    {
        Dispatcher.UIThread.VerifyAccess();
        Paths = paths;
        this.interactive = interactive;
        store = new(paths);
        try { Pref = store.Read(); }
        catch (Exception ex) { Pref = new(); readOnlyPreferences = true; startupNotices.Enqueue(ex.Message); }
        ApplyTheme();
        audio = audioPlatform ?? new WindowsAudioPlatform();
        if (interactive)
        {
            platform = new(action => Dispatcher.UIThread.Post(action));
            platform.Command += OnCommand;
            platform.Scheduled += rule => Guard(() => StartRuleAsync(rule.Profile, null, rule.Minutes));
            platform.CallStarted += OnCall;
            platform.CallEnded += uid =>
            {
                CallDismissed?.Invoke(uid);
                if (string.Equals(activeCall, uid, StringComparison.OrdinalIgnoreCase)) Guard(StopAsync);
            };
            platform.Warning += Alert;
            platform.RulesChanged += () => { Persist(); SettingsChanged?.Invoke(); };
        }
        try { Library = new(Pref.LibraryPath ?? paths.DefaultLibrary); }
        catch (Exception e)
        {
            Library = new(paths.DefaultLibrary);
            storageProblem = "Выбери папку библиотеки в настройках. " + e.Message;
        }
        recorder = new(audio,Library);
        Media = new(resources == null ? null : Path.Combine(resources, "Media"));
        speech = new(resources,paths.Models) { Language = Pref.Language };
        speakers = new(paths.Data);
        editor = new(paths.Data);
        audioJobs = new(Media,speech,speakers,paths.Temporary);
        Player = new(audio, Media) { Warning = message => Dispatcher.UIThread.Post(() => Alert(message)) };
        Files = new(paths.Data, () => Model, (file,model,progress,ct) =>
            Task.Run(() => audioJobs.FileAsync(file,model,progress,ct),ct), Alert)
        {
            KeepAudio = Pref.DictationStorage == DictationStorage.Always,
            ValidateDestination = CheckDestination,
            StopListening = Player.Pause,
            IsPlaying = () => Player.Playing,
            Listen = (file,time) =>
            {
                if (CanPlay()) { Player.PlayFile(file,time); EnsurePulse(); }
            }
        };
        RefreshFeatures();
        saveDelay.Tick += (_,_) => Persist();
        poll.Tick += (_,_) =>
        {
            if (closing) return;
            if (VirtualMicActive || Pref.Automation.Calls.Any(r => r.Enabled))
                Guard(RefreshDevicesAsync);
            else platform?.Tick(Devices);
            CheckDeadline();
        };
        pulse.Tick += (_,_) =>
        {
            Tick?.Invoke();
            if (Status.Phase != Idle) Changed?.Invoke();
            if (!Player.Playing && Status.Phase == Idle && !Dictating && !commandPending) pulse.Stop();
        };
    }

    internal async Task InitializeAsync()
    {
        if (ready || closing) return;
        ready = true;
        if (storageProblem == null)
        {
            try
            {
                if (readOnlyPreferences) throw new IOException("Открой папку с записями в настройках.");
                if (Pref.LibraryPath != null && !Directory.Exists(Pref.LibraryPath))
                    throw new IOException("Папка с записями недоступна. Подключи диск или выбери другую папку в настройках.");
                await Task.Run(Library.Load);
                if (closing) return;
                if (Pref.LibraryPath == null) { Pref.LibraryPath = Library.Root; Persist(); }
                foreach (var notice in Library.Notices) startupNotices.Enqueue(notice);
            }
            catch (Exception ex) { storageProblem = ex.Message; }
        }
        loading = false;
        if (closing) return;
        if (storageProblem != null) Warning = storageProblem;
        if (platform != null)
        {
            try { foreach (var e in platform.Apply(Pref.Automation)) startupNotices.Enqueue(e); }
            catch (Exception ex) { startupNotices.Enqueue(ex.Message); }
        }
        if (!AvailableModels.Contains(Pref.Model) && AvailableModels.Contains("tiny"))
        {
            Pref.Model = "tiny";
            startupNotices.Enqueue("Выбранная модель недоступна. Для распознавания используется TinyASR.");
        }
        ReloadCatalog();
        while (Notification is { } notify && startupNotices.TryDequeue(out var note)) notify(note);
        if (interactive) poll.Start();
        await RefreshDevicesAsync();
    }

    internal void EnsurePulse() { if (!closing) pulse.Start(); }
    internal void Guard(Func<Task> work) => _ = ObserveAsync(work);
    internal async Task ObserveAsync(Func<Task> work)
    {
        if (closing) return;
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception e) { Alert(e.Message); }
    }

    internal void Alert(string text)
    {
        if (closing || string.IsNullOrWhiteSpace(text)) return;
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => Alert(text)); return; }
        if (Notification == null) startupNotices.Enqueue(text);
        else Notification.Invoke(text);
    }

    public void ClearWarning() { Warning = null; Changed?.Invoke(); }
    internal void ScheduleSave()
    {
        dirty = true;
        saveDelay.Stop();
        if (!closing) saveDelay.Start();
    }
    private void Persist()
    {
        dirty = true;
        saveDelay.Stop();
        if (readOnlyPreferences) return;
        try { store.Save(Pref); dirty = false; }
        catch (Exception e) { Alert("Настройки не сохранены. " + e.Message); }
    }

    internal void ReloadCatalog()
    {
        revision++;
        var library = Library;
        if (LibraryAvailable)
        {
            Folders = library.Folders.Select(f => new StudioFolder(f.Id,library.FolderPath(f.Id)))
                .OrderBy(f => f.Path,StringComparer.CurrentCultureIgnoreCase).ToArray();
            Recent = library.Sessions.Take(8).Select(s => new StudioRecent(s.Id,Ui.RecordingTitle(s),s.Date,s.Duration)).ToArray();
        }
        else { Folders = []; Recent = []; }
        Changed?.Invoke();
        CatalogChanged?.Invoke();
        SettingsChanged?.Invoke();
        Guard(UpdateStorageAsync);
    }

    internal bool CanPlay()
    {
        if (Dictating || checkingInput || (Status.Phase != Idle && Profile.Sources.Any(s =>
            s.Kind == RecorderSourceKind.System && !s.Muted && (s.Record || s.OutputUids.Count > 0) &&
            (!Devices.ProcessLoopback || s.ExcludeIds.Count > 0))))
        {
            Alert("Сейчас плеер может попасть в запись. Заверши захват и запусти воспроизведение.");
            return false;
        }
        return true;
    }

    public async Task RefreshDevicesAsync()
    {
        if (refreshing || closing) return;
        refreshing = true;
        try
        {
            var next = await audio.DevicesAsync(lifetime.Token);
            if (closing) return;
            bool different = next.ProcessLoopback != Devices.ProcessLoopback || !next.Inputs.SequenceEqual(Devices.Inputs) ||
                !next.Outputs.SequenceEqual(Devices.Outputs) || !next.Applications.SequenceEqual(Devices.Applications);
            Devices = next;
            haveDevices = true;
            if (different) Changed?.Invoke();
            if (VirtualMicActive && !commandPending && Status.Phase == Monitoring)
            {
                if (!RecordingEngine.ValidVirtualMic(Profile,next))
                {
                    await StopAsync();
                    Alert("Передача остановлена. Проверь подключение микрофона и виртуального кабеля.");
                    return;
                }
            }
            platform?.Tick(next);
        }
        catch (Exception e) when (!closing)
        {
            if (Warning != e.Message) { Warning = e.Message; Changed?.Invoke(); }
            platform?.Tick(AudioDevices.Empty);
        }
        finally { refreshing = false; }
    }

    public void SetProfile(RecorderProfile profile)
    {
        if (closing || commandPending || VirtualMicActive) return;
        activeSourceCheck?.Cancel();
        var copy = WindowsAudioPlatform.Normalize(profile);
        if (Status.Phase != Idle && copy.Mode != Profile.Mode)
            throw new InvalidOperationException("Сначала заверши текущую сессию.");
        copy.Id = Pref.Profiles.First(p => p.Mode == copy.Mode).Id;
        if (copy.FolderId.HasValue && LibraryAvailable && !Folders.Any(f => f.Id == copy.FolderId)) copy.FolderId = null;
        if (Status.Phase != Idle)
        {
            appliedProfile ??= Profile.DeepCopy();
            pendingEdit = copy;
            ReplaceProfile(copy);
            if (editing is not { IsCompleted:false }) editing = ApplyEditsAsync();
        }
        else ReplaceProfile(copy);
    }

    private void ReplaceProfile(RecorderProfile copy)
    {
        if (automatedProfile != null) automatedProfile = copy;
        else
        {
            Pref.Mode = copy.Mode;
            Pref.Profiles[Pref.Profiles.FindIndex(p => p.Mode == copy.Mode)] = copy;
            ScheduleSave();
        }
        Changed?.Invoke();
    }

    private async Task ApplyEditsAsync()
    {
        while (pendingEdit is { } next)
        {
            pendingEdit = null;
            try
            {
                if (next.Sources.Any(s => s.Kind == RecorderSourceKind.System && !s.Muted)) Player.Pause();
                await recorder.ApplyAsync(next);
                appliedProfile = next;
            }
            catch (Exception e)
            {
                if (pendingEdit == null && appliedProfile != null) ReplaceProfile(appliedProfile);
                Warning = e.Message;
            }
            Changed?.Invoke();
        }
    }

    public void UseMode(RecorderMode mode)
    {
        if (Status.Phase != Idle || commandPending || mode == Pref.Mode) return;
        SetProfile(Pref.Profiles.Single(p => p.Mode == mode));
    }
    public void SavePreset(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 100) throw new ArgumentException("Укажи название до 100 символов.");
        if (Pref.Presets.Any(p => string.Equals(p.Name,name,StringComparison.CurrentCultureIgnoreCase)))
            throw new ArgumentException("Такая схема уже есть. Выбери другое название.");
        Pref.Presets.Add(Profile.DeepCopy() with { Name = name, Id = Guid.NewGuid() });
        Persist();
        Changed?.Invoke();
    }
    public void DeletePreset(Guid id) { Pref.Presets.RemoveAll(p => p.Id == id); Persist(); Changed?.Invoke(); }
    public void OpenRecording(Guid id) => Navigate?.Invoke(Section.History, id, 0);
    public void OpenLibrary() => Navigate?.Invoke(Section.History,null,0);
    internal void Go(Section section, Guid? id = null, double time = 0) => Navigate?.Invoke(section,id,time);
    public Task AddFolderAsync(string name, Guid? parentId)
    {
        if (!LibraryAvailable) throw new IOException("Библиотека недоступна.");
        var folder = new RecorderFolder { Name=name.Trim(), ParentId=parentId };
        Library.SetFolder(folder);
        ReloadCatalog();
        SetProfile(Profile.DeepCopy() with { FolderId=folder.Id });
        return Task.CompletedTask;
    }

    public void Mark() { recorder.Mark(""); Changed?.Invoke(); }
    public Task ArmAsync() => CommandAsync(async () => { Player.Pause(); await recorder.ArmAsync(Profile); });
    public bool VirtualMicActive { get; private set; }

    public Task StartVirtualMicAsync(RecorderSource mic, AudioEndpoint destination)
    {
        if (Busy || loading || closing) throw new InvalidOperationException("Сначала заверши текущую сессию.");
        var copy = mic.DeepCopy();
        return CommandAsync(async () =>
        {
            var endpoints = await audio.DevicesAsync(lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            var uid = StringComparer.OrdinalIgnoreCase;
            if (copy.Kind != RecorderSourceKind.Microphone || string.IsNullOrWhiteSpace(copy.Uid) ||
                string.IsNullOrWhiteSpace(destination.Uid) || uid.Equals(copy.Uid,destination.Uid) ||
                endpoints.Inputs.FirstOrDefault(e => uid.Equals(e.Uid,copy.Uid)) is not {IsVirtual:false} input ||
                endpoints.Outputs.FirstOrDefault(e => uid.Equals(e.Uid,destination.Uid)) is not {IsVirtual:true} output)
                throw new IOException("Список устройств изменился. Проверь микрофон и виртуальный кабель.");

            // This routing preset never persists, records or follows the default device.
            var source = RecorderSource.Mic(input.Uid,input.Name) with
            {
                Id = copy.Id, Effects = copy.Effects, Gain = copy.Gain, OutputUids = [output.Uid],
                Record = false, Transcribe = false
            };
            if (WindowsAudioPlatform.RouteProblem([source],endpoints) is { } problem) throw new IOException(problem);
            Devices = endpoints;
            automatedProfile = new() { Mode = RecorderMode.Custom, Name = "Виртуальный микрофон", VirtualMic = true, Sources = [source] };
            VirtualMicActive = true;
            Player.Pause();
            await recorder.MonitorAsync(Profile);
        },true);
    }
    public Task MonitorAsync() => CommandAsync(async () => { Player.Pause(); await recorder.MonitorAsync(Profile); }, true);
    public Task PauseAsync() => CommandAsync(() => recorder.PauseAsync(Status.Phase == Recording), true);
    public Task RetryAsync(Guid sourceId) => CommandAsync(() => recorder.RetryAsync(sourceId), true);
    public Task StartAsync(bool clipOnly = false) => CommandAsync(async () =>
    {
        Player.Pause();
        if (clipOnly) await FinishAsync(true);
        else await recorder.StartAsync(Profile);
    });

    public async Task StopAsync()
    {
        if (activeSourceCheck != null)
        {
            activeSourceCheck.Cancel();
            if (inputCheck != null) await inputCheck;
            return;
        }
        if (commandPending && command != null) { try { await command; } catch { } }
        if (Status.Phase != Idle) await CommandAsync(() => FinishAsync(false), true);
    }

    private Task CommandAsync(Func<Task> action, bool allowInactive = false)
    {
        if (closing || commandPending) return Task.CompletedTask;
        if (!allowInactive && StartProblem is { } reason) throw new InvalidOperationException(reason);
        if (Dictating) throw new InvalidOperationException("Сначала заверши диктовку.");
        if (checkingInput) throw new InvalidOperationException("Сначала заверши проверку звука.");
        return command = Execute();

        async Task Execute()
        {
            commandPending = true;
            Warning = null;
            EnsurePulse();
            Changed?.Invoke();
            try
            {
                if (editing != null) await editing;
                await action();
            }
            catch (Exception e) { Warning = e.Message; throw; }
            finally
            {
                commandPending = false;
                if (Status.Phase == Idle) ResetRule();
                else appliedProfile = Profile.DeepCopy();
                Changed?.Invoke();
            }
        }
    }

    private async Task FinishAsync(bool buffer)
    {
        var item = buffer ? await recorder.SaveBufferAsync() : await recorder.StopAsync();
        if (item == null) return;
        var settings = Profile;
        Warning = recorder.Status.Warning;
        var plan = new RecorderPreparation
        {
            Model = settings.AutoTranscribe && item.Tracks.Any(t => t.Duration > 0 && t.Source.Transcribe) ? Model : null,
            SmartName = settings.SmartName, Speakers = Pref.AutoSpeakers && SpeakersInstalled, Convert = true
        };
        if (item.Interrupted) { plan.Model = null; plan.Convert = false; }
        if (plan.Convert || plan.Model != null)
        {
            Library.Update(item.Id, s => s.Pending = plan);
            if (!closing) _ = PrepareAsync(item.Id, plan);
        }
        if (!closing)
        {
            ReloadCatalog();
            if (item.Interrupted || Warning != null) Alert(Warning ?? "Запись сохранена частично. Проверь журнал.");
            if (automatedProfile == null && Owner?.IsActive == true) OpenRecording(item.Id);
        }
    }

    private void ResetRule()
    {
        VirtualMicActive = false;
        activeCall = null;
        automatedProfile = null;
        stopTime = null;
        appliedProfile = null;
    }
    private void CheckDeadline()
    {
        if (stopTime is { } limit && DateTimeOffset.Now >= limit && Status.Phase is Recording or Paused)
        {
            stopTime = null;
            Guard(StopAsync);
        }
    }
    private void OnCall(CallRule rule, AudioApplication app)
    {
        if (Busy || closing || !LibraryAvailable) return;
        if (rule.Automatic) Guard(() => StartRuleAsync(rule.Profile, app.Uid, null));
        else CallPrompt?.Invoke(rule,app);
    }

    internal async Task StartRuleAsync(RecorderProfile profile, string? appUid, int? minutes)
    {
        if (Busy || closing || !LibraryAvailable) { Alert("Автозапись пропущена. Сейчас идет другая сессия или недоступна библиотека."); return; }
        automatedProfile = WindowsAudioPlatform.Normalize(profile);
        activeCall = appUid;
        try
        {
            await StartAsync();
            if (minutes.HasValue && Status.Phase == Recording) stopTime = DateTimeOffset.Now.AddMinutes(minutes.Value);
        }
        catch { ResetRule(); throw; }
        finally { Changed?.Invoke(); }
    }
}
