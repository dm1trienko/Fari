using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Fari;

[SupportedOSPlatform("windows")]
internal sealed class WasapiOutput(string uid, Action<string> failed) : WasapiWorker(failed), IAudioOutput
{
    private readonly OutputRing ring = new();

    internal static async Task<WasapiOutput> Start(string uid, Action<string> failed, CancellationToken ct)
    {
        var driver = new WasapiOutput(uid, failed);
        await driver.Begin(ct).ConfigureAwait(false);
        return driver;
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        if (IsOpen) ring.Write(samples);
    }

    // Finite playback on a dedicated output. Real-time routes still use
    // nonblocking Write and never wait inside their capture callbacks.
    internal Task PlayAsync(ReadOnlyMemory<float> samples, CancellationToken ct) =>
        ring.WriteAndDrainAsync(samples, ct);

    protected override void Run(CancellationToken ct)
    {
        using var devices = new MMDeviceEnumerator();
        using var device = WindowsAudioCatalog.Open(devices, DataFlow.Render, uid.Length == 0 ? null : uid);
        var endpoint = WindowsAudioCatalog.Endpoint(device);
        using var lease = AudioRoutes.Reserve(new AudioRoutes.Lease { Output = endpoint });
        using var signal = new AutoResetEvent(false);
        using var client = device.AudioClient;
        var format = WaveFormat.CreateIeeeFloatWaveFormat(AudioClock.Rate, 2);
        var flags = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality |
                    AudioClientStreamFlags.EventCallback;
        client.Initialize(AudioClientShareMode.Shared, flags, 0, 0, format, Guid.Empty);
        var render = client.AudioRenderClient;
        int capacity = client.BufferSize;
        if (capacity is <= 0 or > AudioClock.Rate * 2)
            throw new InvalidDataException("Устройство вернуло неверный размер буфера.");
        var samples = new float[capacity * 2];
        client.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle());
        ct.ThrowIfCancellationRequested();
        render.GetBuffer(capacity);
        render.ReleaseBuffer(capacity, AudioClientBufferFlags.Silent);
        client.Start();
        try
        {
            Ready();
            WaitHandle[] handles = [ct.WaitHandle, signal];
            double checkAt = 0, last = AudioClock.Now;
            while (!ct.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles, 100) == 0) break;
                double now = AudioClock.Now;
                if (now >= checkAt)
                {
                    checkAt = now + 0.5;
                    if (device.State != DeviceState.Active || (uid.Length == 0 &&
                        !WindowsAudioPlatform.Uids.Equals(endpoint.Uid, WindowsAudioCatalog.Default(devices, DataFlow.Render))))
                        throw new InvalidOperationException("Устройство вывода изменилось. Проверь подключение.");
                }
                int frames = capacity - client.CurrentPadding;
                if (frames <= 0)
                {
                    if (now - last > 3) throw new InvalidOperationException("Устройство перестало принимать звук.");
                    continue;
                }
                last = now;
                bool audible = ring.ReadStereo(samples.AsSpan(0, frames * 2)) != 0;
                nint destination = render.GetBuffer(frames);
                try { if (audible) Marshal.Copy(samples, 0, destination, frames * 2); }
                finally { render.ReleaseBuffer(frames, audible ? AudioClientBufferFlags.None : AudioClientBufferFlags.Silent); }
            }
        }
        finally { client.Stop(); }
    }
}

/// A bounded, non-blocking producer/consumer queue per destination. Publish
/// samples only after copying, so a client may reuse its array immediately.
internal sealed class OutputRing(int capacity = AudioClock.Rate / 4)
{
    private readonly float[] mono = new float[capacity];
    private long written, read;
    private int writing;

    // Single producer, paced by frames consumed on the render thread. A cold
    // device may stall for longer than the entire queue. Never drop the tail
    // of a partial write or report completion with samples still queued.
    internal async Task WriteAndDrainAsync(ReadOnlyMemory<float> samples, CancellationToken ct)
    {
        while (!samples.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            int accepted = Write(samples.Span);
            samples = samples[accepted..];
            if (!samples.IsEmpty) await Task.Delay(5, ct).ConfigureAwait(false);
        }
        long target = Volatile.Read(ref written);
        while (Volatile.Read(ref read) < target)
            await Task.Delay(5, ct).ConfigureAwait(false);
    }

    internal int Write(ReadOnlySpan<float> input)
    {
        if (input.IsEmpty || Interlocked.CompareExchange(ref writing, 1, 0) != 0) return 0;
        try
        {
            long start = written;
            int free = mono.Length - (int)(start - Volatile.Read(ref read));
            int count = Math.Min(input.Length, free);
            int index = (int)(start % mono.Length);
            int left = Math.Min(mono.Length - index, count);
            input[..left].CopyTo(mono.AsSpan(index));
            input[left..count].CopyTo(mono);
            Volatile.Write(ref written, start + count);
            return count;
        }
        finally { Volatile.Write(ref writing, 0); }
    }

    internal int ReadStereo(Span<float> output)
    {
        long start = read;
        int count = Math.Min(output.Length / 2, (int)(Volatile.Read(ref written) - start));
        int index = (int)(start % mono.Length);
        for (int i = 0; i < count; i++)
        {
            float sample = mono[index];
            output[2 * i] = output[2 * i + 1] = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
            if (++index == mono.Length) index = 0;
        }
        output[(2 * count)..].Clear();
        Volatile.Write(ref read, start + count);
        return count;
    }
}
