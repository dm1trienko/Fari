using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Fari;

[SupportedOSPlatform("windows")]
internal sealed class WasapiInput(CapturePlan plan, CaptureTiming timing, Action<AudioPacket> receive, Action<string> failed)
    : WasapiWorker(failed)
{
    internal static async Task<WasapiInput> Start(CapturePlan plan, CaptureTiming timing, Action<AudioPacket> receive,
        Action<string> failed, CancellationToken ct)
    {
        var input = new WasapiInput(plan, timing, receive, failed);
        await input.Begin(ct).ConfigureAwait(false);
        return input;
    }

    protected override void Run(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var flow = plan.Microphone ? DataFlow.Capture : DataFlow.Render;
        using var devices = new MMDeviceEnumerator();
        using var device = plan.Process ? null : WindowsAudioCatalog.Open(devices, flow, plan.EndpointUid);
        var endpoint = device == null ? null : WindowsAudioCatalog.Endpoint(device);
        var target = plan.AppUid == null ? null : WindowsAudioCatalog.Resolve(plan.AppUid, ct);
        using var process = target == null ? null : WindowsProcessCatalog.Pin(target.Node);

        using var lease = AudioRoutes.Reserve(new AudioRoutes.Lease
        {
            Input = plan.Microphone ? endpoint : null,
            App = plan.System ? null : plan.AppUid,
            System = plan.System,
            ExcludedApp = plan.System ? plan.AppUid : null,
            ForbidPlayback = plan.System && (!plan.Process || plan.AppUid != null)
        });
        using var signal = timing.EventDriven ? new AutoResetEvent(false) : null;
        using var client = plan.Process
            ? ProcessLoopback.Open(target?.Node.Pid ?? Environment.ProcessId, plan.System, ct)
            : device!.AudioClient;

        // Request a fixed PCM format from the shared engine. This also works
        // for the process endpoint where GetMixFormat may return E_NOTIMPL.
        int channels = plan.Microphone ? 1 : 2;
        var format = new WaveFormat(AudioClock.Rate, 16, channels);
        client.Initialize(AudioClientShareMode.Shared, timing.Flags, timing.BufferDuration, 0, format, Guid.Empty);
        var capture = client.AudioCaptureClient;
        if (signal != null) client.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle());
        ct.ThrowIfCancellationRequested();
        WindowsProcessCatalog.VerifyAlive(process);
        client.Start();
        try
        {
            Ready();
            WaitHandle[] handles = signal == null ? [ct.WaitHandle] : [ct.WaitHandle, signal];
            var decoder = new CaptureDecoder(channels);
            var watch = new CaptureWatch(AudioClock.Now);
            double checkAt = 0, renderCheck = 0;
            while (!ct.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles, timing.WaitMilliseconds) == 0) break;
                WindowsProcessCatalog.VerifyAlive(process);
                double now = AudioClock.Now;
                if (device != null && now >= checkAt)
                {
                    checkAt = now + 0.5;
                    if (device.State != DeviceState.Active || (plan.EndpointUid == null &&
                        !WindowsAudioPlatform.Uids.Equals(endpoint!.Uid, WindowsAudioCatalog.Default(devices, flow))))
                        throw new InvalidOperationException(plan.Microphone
                            ? "Микрофон отключен или изменился." : "Устройство системного звука изменилось.");
                }

                while (!ct.IsCancellationRequested && capture.GetNextPacketSize() > 0)
                {
                    nint buffer = capture.GetBuffer(out int frames, out var status, out long position, out long qpc);
                    if (frames == 0) break;
                    AudioPacket packet;
                    try { packet = decoder.Read(buffer, frames, status, qpc, AudioClock.Now, position); }
                    finally { capture.ReleaseBuffer(frames); }
                    if (ct.IsCancellationRequested) break;
                    // If the excluded tree has exited, accepting one more packet
                    // could reintroduce a newly launched app in the system track.
                    WindowsProcessCatalog.VerifyAlive(process);
                    watch.Received(AudioClock.Now);
                    receive(packet);
                }

                now = AudioClock.Now;
                if (watch.Missing(now) && now >= renderCheck)
                {
                    renderCheck = now + 1;
                    bool expected = plan.Microphone || WindowsAudioCatalog.HasRenderSession(
                        plan.System ? null : target?.Node.Pid, plan.System ? target?.Node.Pid : null, ct);
                    if (watch.Stalled(now, expected, plan.Microphone))
                        throw new InvalidOperationException(plan.Microphone
                            ? "Микрофон перестал передавать данные." : "Нет данных от активного источника WASAPI.");
                }
            }
        }
        finally { client.Stop(); }
    }
}

internal readonly record struct CaptureTiming(AudioClientStreamFlags Flags, long BufferDuration, int WaitMilliseconds)
{
    internal bool EventDriven => Flags.HasFlag(AudioClientStreamFlags.EventCallback);
}

internal readonly record struct CapturePlan(bool Microphone, bool System, bool Process, string? EndpointUid, string? AppUid)
{
    internal CaptureTiming Timing(bool loopbackEvents)
    {
        var flags = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
        if (!Microphone) flags |= AudioClientStreamFlags.Loopback;
        // Before Windows 10 1703, loopback clients receive no buffer-ready
        // events. Request 100 ms of shared storage and drain it every 10 ms.
        // The normal event path requires both Initialize durations to be zero.
        if (System && !Process && !loopbackEvents)
            return new(flags, 100 * TimeSpan.TicksPerMillisecond, 10);
        return new(flags | AudioClientStreamFlags.EventCallback, 0, 100);
    }

    internal static CapturePlan For(RecorderSource source, bool processLoopback)
    {
        if (source.Redirect) throw new NotSupportedException(AudioRoutes.Redirect);
        switch (source.Kind)
        {
            case RecorderSourceKind.Microphone:
                if (source.Uid != null && string.IsNullOrWhiteSpace(source.Uid))
                    throw new InvalidOperationException("Выбери микрофон.");
                return new(true, false, false, source.Uid, null);
            case RecorderSourceKind.Application:
                if (!processLoopback) throw new PlatformNotSupportedException(AudioRoutes.OldSystem);
                if (string.IsNullOrWhiteSpace(source.Uid)) throw new InvalidOperationException(AudioRoutes.SelectApp);
                return new(false, false, true, null, source.Uid);
            case RecorderSourceKind.System:
                var apps = source.ExcludeIds.Distinct(WindowsAudioPlatform.Uids).ToArray();
                if (apps.Length > 1) throw new NotSupportedException(AudioRoutes.Multiple);
                if (apps.Any(string.IsNullOrWhiteSpace)) throw new InvalidOperationException(AudioRoutes.SelectApp);
                if (apps.Length != 0 && !processLoopback) throw new PlatformNotSupportedException(AudioRoutes.OldSystem);
                if (source.Uid != null)
                    throw new NotSupportedException("Для системной дорожки выбери «Звук компьютера».");
                return new(false, true, processLoopback, null, apps.SingleOrDefault());
            default:
                throw new NotSupportedException("Неизвестный тип аудиоисточника.");
        }
    }
}

internal sealed class CaptureWatch(double started)
{
    private double lastPacket = started;
    private double? activeSince;
    internal void Received(double now) { lastPacket = now; activeSince = null; }
    internal bool Missing(double now) => now - lastPacket > 3;
    internal bool Stalled(double now, bool expected, bool microphone)
    {
        if (!expected) { activeSince = null; return false; }
        activeSince ??= now;
        return Missing(now) && (microphone || now - activeSince >= 2);
    }
}

internal sealed class CaptureDecoder(int channels)
{
    private short[] buffer = [];
    private double? expected;
    private long? nextDeviceFrame;

    internal AudioPacket Read(nint data, int frames, AudioClientBufferFlags flags, long qpc, double now,
        long? devicePosition = null)
    {
        if (frames is <= 0 or > AudioClock.Rate * 2 || channels is not (1 or 2))
            throw new InvalidDataException("Неожиданный размер аудиопакета.");
        // pu64QPCPosition is the *first* frame in 100 ns units. Stopwatch on
        // Windows uses the same QPC clock, but its raw ticks have another rate.
        double period = (double)frames / AudioClock.Rate, stamp = qpc / 10_000_000.0;
        bool continuous = !flags.HasFlag(AudioClientBufferFlags.DataDiscontinuity);
        if (qpc <= 0 || flags.HasFlag(AudioClientBufferFlags.TimestampError) || Math.Abs(stamp - now) > 5)
        {
            stamp = Math.Max(0, now - period);
            if (continuous && expected is { } next && Math.Abs(stamp - next) < 0.02 &&
                (devicePosition == null || devicePosition == nextDeviceFrame)) stamp = next;
        }
        else if (continuous && devicePosition is >= 0 && devicePosition == nextDeviceFrame &&
                 expected is { } prior && Math.Abs(stamp - prior) < .04)
        {
            // Contiguous device frames are stronger evidence of continuity than
            // noisy per-packet QPC estimates. Follow slow hardware drift, within
            // RecordingClock.Align's resampling budget. Re-anchor after real gaps.
            double correction = (stamp - prior) * Math.Min(period * .5, 1);
            stamp = prior + Math.Clamp(correction, -period * .001, period * .001);
        }
        nextDeviceFrame = devicePosition is >= 0 && devicePosition <= long.MaxValue - frames
            ? devicePosition + frames : null;
        expected = stamp + period;
        var samples = new float[frames]; // Ownership transfers to the recording engine.
        if (flags.HasFlag(AudioClientBufferFlags.Silent)) return new(stamp, samples);
        if (data == 0) throw new InvalidDataException("Windows вернула пустой буфер.");
        int count = frames * channels;
        if (buffer.Length < count) buffer = new short[count];
        Marshal.Copy(data, buffer, 0, count);
        if (channels == 1)
            for (int i = 0; i < frames; i++) samples[i] = buffer[i] / 32768f;
        else
            for (int i = 0; i < frames; i++) samples[i] = (buffer[2 * i] + buffer[2 * i + 1]) / 65536f;
        return new(stamp, samples);
    }
}
