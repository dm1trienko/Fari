using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Fari.DeviceCheck;

/// Production discovery deliberately excludes descendants of Fari. This check
/// instead accepts only the live child just launched by Tone. There is no PID
/// argument, target selection by name, or fallback to system-wide loopback.
[SupportedOSPlatform("windows")]
internal sealed class ChildLoopback : WasapiWorker
{
    private readonly Tone child;
    private readonly Detector detector = new();
    private bool stopped;
    private ChildLoopback(Tone child) : base(_ => { }) => this.child = child;
    internal bool SignalFound => detector.Match;
    internal long Frames => detector.Frames;
    internal bool Success => stopped && SignalFound;
    internal bool CleanStop => stopped;
    internal bool NonSilent { get; private set; }

    internal static async Task<ChildLoopback> Open(Tone child, CancellationToken ct)
    {
        var stream = new ChildLoopback(child);
        await stream.Begin(ct);
        return stream;
    }

    protected override void Run(CancellationToken ct)
    {
        var nodes = WindowsProcessCatalog.Read([child.Pid], ct);
        if (!nodes.TryGetValue(child.Pid, out var node) || node.Parent != Environment.ProcessId ||
            !WindowsAudioPlatform.Uids.Equals(node.Image, Environment.ProcessPath))
            throw new InvalidOperationException();
        using var handle = WindowsProcessCatalog.Pin(node);
        using var signal = new AutoResetEvent(false);
        using var client = ProcessLoopback.Open(child.Pid, exclude: false, ct);
        var flags = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality |
                    AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.Loopback;
        client.Initialize(AudioClientShareMode.Shared, flags, 0, 0, new WaveFormat(Signal.Rate, 16, 2), Guid.Empty);
        var capture = client.AudioCaptureClient;
        client.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle());
        WindowsProcessCatalog.VerifyAlive(handle);
        ct.ThrowIfCancellationRequested();
        client.Start();
        try
        {
            Ready();
            WaitHandle[] handles = [ct.WaitHandle, signal];
            var decoder = new CaptureDecoder(2);
            while (!ct.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles, 100) == 0) break;
                WindowsProcessCatalog.VerifyAlive(handle);
                while (!ct.IsCancellationRequested && capture.GetNextPacketSize() > 0)
                {
                    var data = capture.GetBuffer(out int frames, out var status, out long position, out long qpc);
                    if (frames == 0) break;
                    AudioPacket packet;
                    try { packet = decoder.Read(data, frames, status, qpc, AudioClock.Now, position); }
                    finally { capture.ReleaseBuffer(frames); }
                    if (!NonSilent)
                        foreach (float sample in packet.Samples)
                            if (Math.Abs(sample) > .001f) { NonSilent = true; break; }
                    detector.Add(packet.Samples);
                    Array.Clear(packet.Samples);
                }
            }
        }
        finally { client.Stop(); }
        stopped = true;
    }
}
