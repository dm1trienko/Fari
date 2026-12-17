using System.Diagnostics;
namespace Fari;

public static class AudioClock
{
    public const int Rate = 48000;
    public static double Now => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
}

// Time is the start of the samples on AudioClock.Now's monotonic clock.
public readonly record struct AudioPacket(double Time, float[] Samples);
public sealed record AudioEndpoint(string Uid, string Name, bool IsDefault = false, bool IsVirtual = false);
public sealed record AudioApplication(string Uid, string Name, int Pid, bool Capturing = false, bool Rendering = false);
public sealed record AudioDevices(IReadOnlyList<AudioEndpoint> Inputs, IReadOnlyList<AudioEndpoint> Outputs,
    IReadOnlyList<AudioApplication> Applications, bool ProcessLoopback)
{
    public static AudioDevices Empty { get; } = new([], [], [], false);
}

public interface IAudioOutput : IAsyncDisposable
{
    // Bounded, non-blocking enqueue. The caller retains the buffer.
    void Write(ReadOnlySpan<float> samples);
}

public interface IAudioPlatform
{
    Task<AudioDevices> DevicesAsync(CancellationToken ct = default);
    Task<IAsyncDisposable> StartInputAsync(RecorderSource source, Action<AudioPacket> receive,
        Action<string> failed, CancellationToken ct = default);
    Task<IAudioOutput> StartOutputAsync(string uid, Action<string> failed, CancellationToken ct = default);
}
