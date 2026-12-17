namespace Fari;

public sealed record StudioFolder(Guid Id, string Path);
public sealed record StudioRecent(Guid Id, string Title, DateTimeOffset Date, double Duration);

/// <summary>
/// UI-thread facade. Changed also delivers live level snapshots. SetProfile routes an
/// entire edit through the host so the recorder never sees half a connection.
/// </summary>
public interface IStudioHost
{
    RecorderProfile Profile { get; }
    RecordingStatus Status { get; }
    AudioDevices Devices { get; }
    IReadOnlyList<RecorderProfile> Presets { get; }
    IReadOnlyList<StudioFolder> Folders { get; }
    IReadOnlyList<StudioRecent> Recent { get; }
    string? Warning { get; }
    string? StartProblem { get; }
    bool VirtualMicActive { get; }
    event Action? Changed;

    void SetProfile(RecorderProfile profile);
    void UseMode(RecorderMode mode);
    void SavePreset(string name);
    void DeletePreset(Guid id);
    void ClearWarning();
    void OpenRecording(Guid id);
    void OpenLibrary();
    void OpenAutomation();
    void Mark();

    Task AddFolderAsync(string name, Guid? parentId);
    Task RefreshDevicesAsync();
    Task StartAsync(bool clipOnly = false);
    Task ArmAsync();
    Task MonitorAsync();
    Task CheckSourcesAsync(Action<IReadOnlyList<SourceLevel>> report, CancellationToken ct);
    /// <summary>Monitor one explicit physical input to a virtual cable without saving a profile.</summary>
    Task StartVirtualMicAsync(RecorderSource mic, AudioEndpoint destination);
    Task PauseAsync();
    Task StopAsync();
    Task RetryAsync(Guid sourceId);
}
