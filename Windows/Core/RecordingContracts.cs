namespace Fari;

public enum RecordingPhase { Idle, Starting, Buffering, Recording, Paused, Monitoring, Stopping }
public sealed record SourceLevel(Guid Id, float Peak, string Detail, bool Fault = false, bool Silent = false)
{
    // The test panel retains a numeric peak across pauses. No samples are kept.
    public int? MaximumDb { get; init; }
}
public sealed record RecordingStatus(RecordingPhase Phase, double Elapsed, double Saved, double Buffered,
    IReadOnlyList<SourceLevel> Levels, IReadOnlyList<RecorderBookmark> Bookmarks, string? Warning = null)
{
    public static RecordingStatus Idle { get; } = new(RecordingPhase.Idle, 0, 0, 0, [], []);
}

public interface IRecordingEngine : IAsyncDisposable
{
    // Status snapshots may be read from any thread, including UI meter updates.
    RecordingStatus Status { get; }
    Task ArmAsync(RecorderProfile profile, CancellationToken ct = default);
    Task MonitorAsync(RecorderProfile profile, CancellationToken ct = default);
    Task StartAsync(RecorderProfile profile, CancellationToken ct = default);
    Task ApplyAsync(RecorderProfile profile, CancellationToken ct = default);
    Task RetryAsync(Guid sourceId, CancellationToken ct = default);
    Task PauseAsync(bool paused, CancellationToken ct = default);
    void Mark(string title);
    Task<RecorderSession?> SaveBufferAsync(CancellationToken ct = default);
    Task<RecorderSession?> StopAsync(CancellationToken ct = default);
}
