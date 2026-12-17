namespace Fari.Tests;

internal sealed class StudioFixture : IStudioHost
{
    internal static readonly AudioEndpoint Mic = new("desk.mic", "Микрофон ноутбука", IsDefault: true);
    internal static readonly AudioEndpoint Phones = new("hi.fi", "Наушники", IsDefault: true);
    internal static readonly AudioEndpoint Cable = new("vb.out", "CABLE Input", IsVirtual: true);
    internal static readonly AudioEndpoint VirtualMic = new("vb.in", "CABLE Output", IsVirtual: true);
    internal static readonly AudioApplication App = new("call.exe", "Звонки", 101);
    public RecorderProfile Profile { get; private set; } = new()
    {
        Name = "Разговор", Mode = RecorderMode.Conversation, AutoTranscribe = true,
        Sources = [RecorderSource.Mic(Mic.Uid, Mic.Name), RecorderSource.App(App.Uid, App.Name)]
    };
    public RecordingStatus Status { get; private set; } = RecordingStatus.Idle;
    public AudioDevices Devices { get; set; } = new([Mic, VirtualMic], [Phones, Cable, new("lcd", "Монитор")],
        [App, new("browser.exe", "Браузер", 102)], true);
    public IReadOnlyList<RecorderProfile> Presets { get; private set; } = [];
    public IReadOnlyList<StudioFolder> Folders { get; private set; } = [new(Guid.NewGuid(), "Проекты / Встречи")];
    public IReadOnlyList<StudioRecent> Recent { get; private set; } = new[]
    {
        "Встреча в пятницу", "Сценарий интервью", "Заметки к лекции", "Введение в акустику",
        "План на следующую неделю", "Эффект Доплера"
    }.Select((title, i) => new StudioRecent(Guid.NewGuid(), title,
        DateTimeOffset.Now.AddMinutes(-125 - 387 * i), 73 + i * 1511)).ToArray();
    public string? Warning { get; set; }
    public string? StartProblem { get; set; }
    public Guid? LastOpened { get; private set; }
    public bool AutomationOpened { get; private set; }
    public bool LibraryOpened { get; private set; }
    public Guid? Retried { get; private set; }
    public int Edits { get; private set; }
    public bool Clip { get; private set; }
    private RecorderProfile? _previous;
    public bool VirtualMicActive => _previous != null;
    public Action? OnRefresh { get; set; }
    public int VirtualStarts { get; private set; }
    public Task? PendingVirtual { get; set; }
    public event Action? Changed;

    public void SetProfile(RecorderProfile profile) { Profile = profile; Edits++; Notify(); }
    public void UseMode(RecorderMode mode)
    {
        SetProfile(Profile with
        {
            Mode = mode, Name = StudioRouting.Label(mode),
            Sources = mode == RecorderMode.Voice ? [RecorderSource.Mic()] : [RecorderSource.Mic(), RecorderSource.App(App.Uid, App.Name)]
        });
    }
    public void SavePreset(string name) { Presets = [.. Presets, Profile.DeepCopy() with { Name = name }]; Notify(); }
    public void DeletePreset(Guid id) { Presets = Presets.Where(p => p.Id != id).ToArray(); Notify(); }
    public void ClearWarning() { Warning = null; Notify(); }
    public void OpenRecording(Guid id) => LastOpened = id;
    public void OpenLibrary() => LibraryOpened = true;
    public void OpenAutomation() => AutomationOpened = true;
    public void Mark()
    {
        Status = Status with { Bookmarks = [.. Status.Bookmarks, new() { Time = Status.Elapsed, Title = "Вопрос" }] };
        Notify();
    }
    public Task AddFolderAsync(string name, Guid? parentId)
    {
        var parent = Folders.FirstOrDefault(f => f.Id == parentId);
        var folder = new StudioFolder(Guid.NewGuid(), parent == null ? name : parent.Path + " / " + name);
        Folders = [.. Folders, folder];
        SetProfile(Profile with { FolderId = folder.Id });
        return Task.CompletedTask;
    }
    public Task RefreshDevicesAsync() { OnRefresh?.Invoke(); return Task.CompletedTask; }
    public Task StartAsync(bool clipOnly = false) { Clip = clipOnly; return Change(clipOnly ? RecordingPhase.Idle : RecordingPhase.Recording); }
    public Task ArmAsync() => Change(RecordingPhase.Buffering);
    public Task MonitorAsync() => Change(RecordingPhase.Monitoring);
    public Task CheckSourcesAsync(Action<IReadOnlyList<SourceLevel>> report, CancellationToken ct)
    {
        report(Profile.Sources.Select(s => new SourceLevel(s.Id,.4f,"Есть сигнал")).ToArray());
        return Task.CompletedTask;
    }
    public async Task StartVirtualMicAsync(RecorderSource mic, AudioEndpoint destination)
    {
        VirtualStarts++;
        if (VirtualMicActive || Status.Phase != RecordingPhase.Idle ||
            mic.Kind != RecorderSourceKind.Microphone || mic.Record || mic.Transcribe || mic.Redirect ||
            !mic.OutputUids.SequenceEqual([destination.Uid]) ||
            !Devices.Inputs.Any(d => !d.IsVirtual && d.Uid == mic.Uid) ||
            !Devices.Outputs.Any(d => d.IsVirtual && d.Uid == destination.Uid))
            throw new InvalidOperationException("Bad isolated routing request");
        if (PendingVirtual != null) await PendingVirtual;
        _previous = Profile;
        Profile = new RecorderProfile { Name = "Виртуальный микрофон", Mode = RecorderMode.Custom, Sources = [mic] };
        await Change(RecordingPhase.Monitoring);
    }
    public Task PauseAsync() => Change(Status.Phase == RecordingPhase.Recording ? RecordingPhase.Paused : RecordingPhase.Recording);
    public Task StopAsync()
    {
        if (_previous != null) { Profile = _previous; _previous = null; }
        return Change(RecordingPhase.Idle);
    }
    public Task RetryAsync(Guid sourceId) { Retried = sourceId; return Task.CompletedTask; }

    internal void Notify() => Changed?.Invoke();
    internal Task Change(RecordingPhase phase)
    {
        Status = phase == RecordingPhase.Idle ? RecordingStatus.Idle : Status with { Phase = phase };
        Notify();
        return Task.CompletedTask;
    }
    internal void Advance(double time, bool fault = false)
    {
        Status = Status with
        {
            Elapsed = time, Buffered = Math.Min(30, time), Saved = Math.Max(0, time - 0.1),
            Levels = Profile.Sources.Select((s, i) =>
                fault && i == 0 ? new SourceLevel(s.Id, 0, "Нет данных", true) :
                    new SourceLevel(s.Id, (float)(0.015 + Math.Pow(Math.Sin(time * 4 + i), 4) * 0.74), "Записывается")).ToList()
        };
        Notify();
    }
}
