using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;

namespace Fari.Tests;

/// Synthetic audio and API checks only. This suite does not enumerate other
/// apps, start playback, activate a tap, request consent or open a microphone.
public static class AudioTests
{
    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Windows audio: " + detail);
    }

    private static void Reject<T>(Action body, string detail) where T : Exception
    {
        try { body(); }
        catch (T) { return; }
        throw new InvalidOperationException("Windows audio unexpectedly accepted " + detail);
    }

    public static async Task Run()
    {
        Routes();
        CaptureModes();
        await ProcessAvailability();
        Applications();
        ClockAndPcm();
        PacketTiming();
        SpeechFilter();
        NativeLayout();
        await Output();
        await AudioSpeakerTests.Run();
        if (OperatingSystem.IsWindows()) WindowsApi();
        else
        {
            var platform = new WindowsAudioPlatform();
            Check(!WindowsAudioPlatform.ProcessLoopbackSupported && await platform.DevicesAsync() == AudioDevices.Empty,
                "unexpected non-Windows devices");
            try
            {
                await platform.StartInputAsync(RecorderSource.System, _ => { }, _ => { });
                Check(false, "foreign platform opened WASAPI");
            }
            catch (PlatformNotSupportedException) { }
        }
        var cancelled = new CancellationToken(true);
        try
        {
            await new WindowsAudioPlatform().StartInputAsync(RecorderSource.Mic(), _ => { }, _ => { }, cancelled);
            Check(false, "cancelled input opened");
        }
        catch (OperationCanceledException) { }
    }

    private static void CaptureModes()
    {
        var old = new WindowsAudioPlatform(disableProcessLoopback: true, disableLoopbackEvents: true);
        var endpointOnly = new WindowsAudioPlatform(disableProcessLoopback: true);
        var current = new WindowsAudioPlatform();
        Check(!old.ProcessLoopback && !old.LoopbackEvents && !endpointOnly.ProcessLoopback &&
            endpointOnly.LoopbackEvents == current.LoopbackEvents &&
            current.ProcessLoopback == WindowsAudioPlatform.ProcessLoopbackSupported &&
            current.LoopbackEvents == OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063),
            "capture overrides changed system capabilities");

        var system = CapturePlan.For(RecorderSource.System, old.ProcessLoopback);
        var timer = system.Timing(old.LoopbackEvents);
        Check(!timer.EventDriven && timer.Flags.HasFlag(AudioClientStreamFlags.Loopback) &&
            timer.WaitMilliseconds > 0 && timer.WaitMilliseconds * TimeSpan.TicksPerMillisecond < timer.BufferDuration,
            "Windows 10 1607 must drain loopback without waiting for a buffer event");
        var modern = system.Timing(true);
        Check(modern.EventDriven && modern.BufferDuration == 0 &&
            modern.Flags == (timer.Flags | AudioClientStreamFlags.EventCallback), "endpoint loopback from Windows 10 1703");
        var mic = CapturePlan.For(RecorderSource.Mic(), false).Timing(false);
        Check(mic.EventDriven && mic.BufferDuration == 0 && !mic.Flags.HasFlag(AudioClientStreamFlags.Loopback),
            "microphone capture must still use events on older systems");
        Check(CapturePlan.For(RecorderSource.System, true).Timing(true) == modern, "process loopback events");
    }

    private static async Task ProcessAvailability()
    {
        foreach (int build in new[] { 0, 14393, 19040, 19041, 19045, 20347, 20348, 26100 })
        {
            int calls = 0;
            var support = new ProcessLoopbackAvailability(build, _ => Interlocked.Increment(ref calls));
            Check(support.RequiresProbe == (build is >= 19041 and < 20348) &&
                support.Confirmed == (build >= 20348) && calls == 0, "blocking construction or unconfirmed API");
            Check(await support.GetAsync() == (build >= 19041) && support.Confirmed == (build >= 19041),
                $"unsupported loopback decision for {build}");
            _ = await support.GetAsync();
            Check(calls == (build is >= 19041 and < 20348 ? 1 : 0), $"wrong probe count for {build}");
        }

        int failures = 0;
        var denied = new ProcessLoopbackAvailability(19045, _ =>
        {
            Interlocked.Increment(ref failures);
            throw new COMException("unavailable");
        });
        Check(!await denied.GetAsync() && !await denied.GetAsync() && !denied.Confirmed && failures == 1,
            "failed activation enabled capture or was retried");
        var app = RecorderSource.App(@"exe:C:\Calls\Call.exe", "Call");
        var exclude = RecorderSource.System with { ExcludeIds = [app.Uid!] };
        Check(WindowsAudioPlatform.RouteProblem([app], denied.Confirmed) == AudioRoutes.OldSystem &&
            WindowsAudioPlatform.RouteProblem([exclude], denied.Confirmed) == AudioRoutes.OldSystem,
            "failed activation widened a private selection to all system audio");

        int workers = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new ProcessLoopbackAvailability(19041, ct =>
        {
            Interlocked.Increment(ref workers);
            release.Task.Wait(ct);
        });
        using var cancel = new CancellationTokenSource();
        var first = pending.GetAsync(cancel.Token);
        var second = pending.GetAsync();
        cancel.Cancel();
        try { await first; Check(false, "discovery ignored caller cancellation"); }
        catch (OperationCanceledException) { }
        finally { release.TrySetResult(); }
        Check(await second && pending.Confirmed && workers == 1, "cancellation poisoned shared discovery");

        // Model a native call that returns successfully only after its deadline.
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = new ProcessLoopbackAvailability(19041, _ => late.Task.Wait(), TimeSpan.FromMilliseconds(50));
        try { Check(!await stuck.GetAsync().WaitAsync(TimeSpan.FromSeconds(5)), "timed-out probe succeeded"); }
        finally { late.TrySetResult(); }
        Check(!await stuck.GetAsync() && !stuck.Confirmed, "late COM result enabled process capture");

        Exception? reason = null;
        Check(!await ProcessLoopbackAvailability.CheckAsync(
            _ => throw new InvalidOperationException("wrapper", new COMException("denied", unchecked((int)0x80070005))),
            TimeSpan.FromSeconds(5), e => reason = e) && reason is COMException { HResult: unchecked((int)0x80070005) },
            "probe diagnostic lost the underlying HRESULT");
        Check(!await ProcessLoopbackAvailability.CheckAsync(ct => ct.WaitHandle.WaitOne(),
            TimeSpan.FromMilliseconds(50), e => reason = e) && reason is TimeoutException,
            "probe timeout indistinguishable from an unavailable interface");

        // Model a cold COM activation stuck in a synchronous call. The replacement
        // must finish independently. No late success may override its refusal.
        foreach (bool allow in new[] { true, false })
        {
            int calls = 0, retries = 0, originalThread = 0;
            reason = null;
            var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var result = await ProcessLoopbackAvailability.CheckAsync(ct =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        originalThread = Environment.CurrentManagedThreadId;
                        unblock.Task.Wait();
                        finished.SetResult();
                        return;
                    }
                    Check(originalThread != Environment.CurrentManagedThreadId && !ct.IsCancellationRequested,
                        "the replacement reused the stalled activation");
                    if (!allow) throw new COMException("denied", unchecked((int)0x80070005));
                }, TimeSpan.FromSeconds(5), e => reason = e, () => retries++, TimeSpan.FromMilliseconds(250));
                Check(result == allow && calls == 2 && retries == 1 &&
                    (allow ? reason == null : reason is COMException { HResult: unchecked((int)0x80070005) }),
                    "lost reply must get one bounded self-probe, preserving any refusal");
            }
            finally { unblock.TrySetResult(); }
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        int silent = 0;
        Check(!await ProcessLoopbackAvailability.CheckAsync(ct =>
        {
            Interlocked.Increment(ref silent);
            ct.WaitHandle.WaitOne();
        }, TimeSpan.FromSeconds(1), e => reason = e, firstWindow: TimeSpan.FromMilliseconds(250)) &&
            reason is TimeoutException && silent == 2, "two missing replies exceeded the shared activation budget");
        Console.WriteLine("PASS bounded self-probe recovery, access refusal and late COM completion.");
    }

    private static void Routes()
    {
        var mic = RecorderSource.Mic();
        var app = RecorderSource.App(@"exe:C:\Calls\Call.exe", "Call");
        var system = RecorderSource.System;
        var other = RecorderSource.App(@"exe:C:\Music\Player.exe", "Music");
        var profile = new RecorderProfile { Sources = [mic, app, system] };
        var copy = WindowsAudioPlatform.Normalize(profile);
        Check(system.ExcludeIds.Count == 0 && copy.Sources[2].ExcludeIds.SequenceEqual([app.Uid!]),
            "missing process-tree exclusion or mutation of the caller");
        Check(WindowsAudioPlatform.RouteProblem(copy.Sources, true) == null, "safe exclusion blocked");
        Check(WindowsAudioPlatform.RouteProblem(copy.Sources, false) != null, "legacy process recording");
        app.Muted = true;
        Check(WindowsAudioPlatform.Normalize(profile).Sources[2].ExcludeIds.Contains(app.Uid!),
            "muted application leaked via the system route");
        app.Muted = false;
        Check(WindowsAudioPlatform.RouteProblem([app, other], true) == null, "independent apps blocked");
        Check(WindowsAudioPlatform.RouteProblem([app, other, system], true) == AudioRoutes.Multiple,
            "multiple process exclusions accepted");
        Check(WindowsAudioPlatform.RouteProblem([app with { Redirect = true }], true) == AudioRoutes.Redirect,
            "silent redirect fallback");
        var monitor = mic with { OutputUids = ["phones"] };
        Check(WindowsAudioPlatform.RouteProblem([monitor, system], true) == null, "own process exclusion");
        Check(WindowsAudioPlatform.RouteProblem([monitor, system, app], true) == AudioRoutes.NoMonitoring,
            "application exclusion and speaker feedback");
        Check(WindowsAudioPlatform.RouteProblem([monitor, system], false) == AudioRoutes.NoMonitoring,
            "legacy system feedback");
        Check(CapturePlan.For(app, true) == new CapturePlan(false, false, true, null, app.Uid), "app target");
        Check(CapturePlan.For(system, true) == new CapturePlan(false, true, true, null, null), "exclude Fari");
        Check(CapturePlan.For(copy.Sources[2], true) == new CapturePlan(false, true, true, null, app.Uid),
            "system changed to unfiltered capture");
        Check(CapturePlan.For(system, false) == new CapturePlan(false, true, false, null, null), "legacy endpoint");
        Check(CapturePlan.For(mic, true).EndpointUid == null &&
            CapturePlan.For(RecorderSource.Mic("usb"), true).EndpointUid == "usb", "selected mic discarded");
        Reject<PlatformNotSupportedException>(() => CapturePlan.For(app, false), "legacy app");
        Reject<PlatformNotSupportedException>(() => CapturePlan.For(copy.Sources[2], false), "legacy exclusions");
        Reject<NotSupportedException>(() => CapturePlan.For(system with { ExcludeIds = ["a", "b"] }, true), "two exclusions");
        Reject<InvalidOperationException>(() => CapturePlan.For(app with { Uid = null }, true), "missing process");
        Reject<InvalidOperationException>(() => CapturePlan.For(RecorderSource.Mic(""), true), "ambiguous microphone");

        var cableIn = new AudioEndpoint("in", "CABLE Output (VB-Audio Virtual Cable)", true, true);
        var cableOut = new AudioEndpoint("out", "CABLE Input (VB-Audio Virtual Cable)", false, true);
        var headphones = new AudioEndpoint("phones", "Headphones");
        var catalog = new AudioDevices([cableIn], [cableOut, headphones], [], true);
        Check(WindowsAudioPlatform.RouteProblem([monitor], catalog) == null, "physical headset blocked");
        Check(WindowsAudioPlatform.RouteProblem([mic with { OutputUids = ["out"] }], catalog) == AudioRoutes.Feedback,
            "duplex cable feedback");
        Check(!AudioRoutes.Loop(cableIn with { Name = "CABLE-A Output" }, cableOut with { Name = "CABLE-B Input" }),
            "distinct virtual cables");
        using (AudioRoutes.Reserve(new() { Input = cableIn }))
        {
            Reject<InvalidOperationException>(() => AudioRoutes.Reserve(new() { Output = cableOut }), "late cable loop");
        }
        using (AudioRoutes.Reserve(new() { System = true, ExcludedApp = app.Uid, ForbidPlayback = true }))
        {
            using var allowed = AudioRoutes.Reserve(new() { App = app.Uid });
            Reject<InvalidOperationException>(() => AudioRoutes.Reserve(new() { App = other.Uid }), "unexcluded app");
            Reject<InvalidOperationException>(() => AudioRoutes.Reserve(new() { Output = headphones }), "late playback");
        }
        using (AudioRoutes.Reserve(new() { Output = headphones }))
        {
            Reject<InvalidOperationException>(() => AudioRoutes.Reserve(new() { System = true, ForbidPlayback = true }),
                "live player during legacy loopback");
        }
    }

    private static void Applications()
    {
        if (OperatingSystem.IsWindows())
        {
            var removed = Marshal.GetExceptionForHR(unchecked((int)0x80070003), new IntPtr(-1))!;
            var missing = Marshal.GetExceptionForHR(unchecked((int)0x80070002), new IntPtr(-1))!;
            Check(removed is DirectoryNotFoundException && WindowsAudioCatalog.Unavailable(removed)
                && WindowsAudioCatalog.Unavailable(missing), "session manager vanished during endpoint discovery");
            Check(WindowsAudioPlatform.Describe(removed).Contains("Аудиоустройство"), "unplugged device message");
            Check(!WindowsAudioCatalog.Unavailable(new IOException())
                && !WindowsAudioCatalog.Unavailable(new OperationCanceledException()), "propagate scan errors and cancellation");
        }
        var nodes = new Dictionary<int, AppNode>
        {
            [10] = new(10, 0, 100, @"C:\Calls\Call.exe", true),
            [11] = new(11, 10, 101, @"C:\Calls\Helpers\Audio.exe", false),
            [12] = new(12, 11, 102, @"C:\Web\msedgewebview2.exe", false),
            [13] = new(13, 0, 103, @"C:\Other\Call.exe", true),
            [14] = new(14, 0, 104, @"C:\Fari\Fari.exe", true),
            [15] = new(15, 14, 105, @"C:\Fari\Sub.exe", false)
        };
        var sessions = new Dictionary<int, SessionUse>
        {
            [11] = SessionUse.Capture, [12] = SessionUse.Render, [13] = SessionUse.Render,
            [14] = SessionUse.Render, [15] = SessionUse.Capture
        };
        var apps = AppTargets.Build(nodes, sessions, 14);
        var root = AppTargets.Resolve(apps, nodes[10].Uid);
        Check(apps.Count == 2 && root.App.Pid == 10 && root.App.Capturing && root.App.Rendering,
            "independent call helpers or self leaked");
        Check(!AppTargets.Resolve(apps, nodes[13].Uid).App.Capturing, "executable basename collision");
        nodes[16] = nodes[10] with { Pid = 16, Birth = 500 };
        apps = AppTargets.Build(nodes, sessions, 14);
        string pinned = nodes[16].InstanceUid;
        Check(AppTargets.Resolve(apps, pinned).Node.Pid == 16, "ambiguous instance");
        Reject<InvalidOperationException>(() => AppTargets.Resolve(apps, nodes[10].Uid), "ambiguous shared executable");
        nodes[16] = nodes[16] with { Birth = 600 };
        apps = AppTargets.Build(nodes, sessions, 14);
        Reject<InvalidOperationException>(() => AppTargets.Resolve(apps, pinned), "recycled PID");
        nodes.Remove(16);
        nodes[10] = nodes[10] with { Birth = 1000 };
        apps = AppTargets.Build(nodes, sessions, 14);
        Check(!AppTargets.Resolve(apps, root.App.Uid).App.Capturing, "stale parent identity");
        Check(apps.Any(t => t.App.Pid == 11 && t.App.Capturing), "orphan session lost");
    }

    private static void ClockAndPcm()
    {
        var decoder = new CaptureDecoder(2);
        nint ptr = Marshal.AllocCoTaskMem(1920);
        try
        {
            var pcm = new short[960];
            for (int i = 0; i < pcm.Length; i += 2) { pcm[i] = 4096; pcm[i + 1] = 12288; }
            Marshal.Copy(pcm, 0, ptr, pcm.Length);
            var first = decoder.Read(ptr, 480, 0, 10_000_000_000, 1000.012);
            Check(first.Time == 1000 && first.Samples.All(s => s == 0.25f), "QPC or stereo downmix");
            Array.Fill(pcm, short.MinValue);
            Marshal.Copy(pcm, 0, ptr, pcm.Length);
            var second = decoder.Read(ptr, 480, AudioClientBufferFlags.TimestampError, 1, 1000.025);
            Check(Math.Abs(second.Time - 1000.01) < 1e-8 && second.Samples.All(s => s == -1), "jitter fallback");
            Check(first.Samples.All(s => s == 0.25f), "prior packet mutated");
            var quiet = decoder.Read(0, 480, AudioClientBufferFlags.Silent | AudioClientBufferFlags.DataDiscontinuity,
                0, 1001.01);
            Check(quiet.Samples.All(s => s == 0) && quiet.Time == 1001, "discontinuity hidden");
            var mono = new CaptureDecoder(1).Read(ptr, 480, 0, 1, 1002.01);
            Check(mono.Time == 1002 && mono.Samples.All(s => s == -1), "mono / implausible timestamp");
            Reject<InvalidDataException>(() => decoder.Read(0, 1, 0, 0, 1000), "null PCM");
            Reject<InvalidDataException>(() => decoder.Read(ptr, int.MaxValue, 0, 0, 1000), "oversized packet");
        }
        finally { Marshal.FreeCoTaskMem(ptr); }
        var watch = new CaptureWatch(0);
        Check(!watch.Stalled(100, false, false) && !watch.Stalled(101, true, false) &&
              watch.Stalled(104, true, false), "idle vs broken tap");
        watch.Received(105);
        Check(!watch.Stalled(106, true, true) && watch.Stalled(109, true, true), "microphone watchdog");
    }

    // A real continuous stream may carry noisy QPC timestamps. Reassemble
    // its actual PCM by time, then apply the same detector as the driver test.
    private static void PacketTiming()
    {
        const int frames = 480;
        const long origin = 10_000_000_000;
        var decoder = new CaptureDecoder(1);
        var tone = new float[DeviceCheck.Signal.Block];
        var pcm = new short[frames];
        var timeline = new float[tone.Length * (DeviceCheck.Signal.Blocks + 1)];
        long? end = null;
        int breaks = 0;
        nint ptr = Marshal.AllocCoTaskMem(frames * sizeof(short));
        try
        {
            for (int i = 0; i < DeviceCheck.Signal.Blocks * 2; i++)
            {
                if (i % 2 == 0) DeviceCheck.Signal.Fill(tone, i / 2);
                for (int j = 0; j < frames; j++) pcm[j] = RecordingClock.Pcm16(tone[i % 2 * frames + j]);
                Marshal.Copy(pcm, 0, ptr, frames);
                long qpc = origin + i * 100_000 + (i == 0 ? 0 : i % 2 == 0 ? 20_000 : -20_000);
                var packet = decoder.Read(ptr, frames, 0, qpc, 1000.015 + i * .01, (long)i * frames);
                var (at, samples) = RecordingClock.Align(packet.Samples,
                    RecordingClock.Stamp(packet.Time) - RecordingClock.Stamp(1000), end);
                if (end != null && end != at) breaks++;
                samples.CopyTo(timeline, at);
                end = at + samples.Length;
            }
        }
        finally { Marshal.FreeCoTaskMem(ptr); }
        var detector = new DeviceCheck.Detector();
        detector.Add(timeline);
        Check(detector.Match && breaks == 0, $"continuous input damaged by QPC jitter, breaks={breaks}");

        const AudioClientBufferFlags silent = AudioClientBufferFlags.Silent;
        decoder = new CaptureDecoder(1);
        decoder.Read(0, frames, silent, origin, 1000.01, 0);
        var lost = decoder.Read(0, frames, silent, origin + 200_000, 1000.03, 2 * frames);
        Check(lost.Time == 1000.02, "actual lost input frames were masked");
        var flagged = decoder.Read(0, frames, silent | AudioClientBufferFlags.DataDiscontinuity,
            origin + 400_000, 1000.05, 3 * frames);
        Check(flagged.Time == 1000.04, "a driver discontinuity was masked");
        var resumed = decoder.Read(0, frames, silent, origin + 4_000_000, 1000.41, 4 * frames);
        Check(resumed.Time == 1000.4, "a suspended input was compressed");

        decoder = new CaptureDecoder(1);
        end = null;
        for (int i = 0; i <= 6000; i++)
        {
            // 200 ppm offset from the host clock over a minute.
            long qpc = origin + 100_020L * i;
            var packet = decoder.Read(0, frames, silent, qpc, qpc / 1e7 + .01, (long)i * frames);
            var (at, data) = RecordingClock.Align(packet.Samples, RecordingClock.Stamp(packet.Time), end);
            Check(end == null || at == end, "rate correction introduced a hole");
            end = at + data.Length;
        }
        Check(Math.Abs(end!.Value - RecordingClock.Stamp(1060.022)) < 48, "device drift exceeded 1 ms");
        Console.WriteLine("PASS continuous tones under QPC jitter, drift, packet loss and suspension");
    }

    private static void SpeechFilter()
    {
        static float[] Reduce(float[] samples, int block)
        {
            var filter = new SpeechDecimator(wideBand: true);
            float[] output = new float[(samples.Length + 2) / 3];
            int n = 0;
            for (int i = 0; i < samples.Length; i += block)
                n += filter.Convert(samples.AsSpan(i, Math.Min(block, samples.Length - i)), output.AsSpan(n));
            n += filter.Finish(output.AsSpan(n));
            Check(n == output.Length, "lost resampled frames");
            return output;
        }

        static float[] Tone(int hz) => Enumerable.Range(0, 48005)
            .Select(i => (float)(.5 * Math.Sin(2 * Math.PI * hz * i / AudioClock.Rate))).ToArray();
        var high = Tone(7200);
        var speech = Reduce(high, 317);
        Check(speech.SequenceEqual(Reduce(high, high.Length)), "filter depends on decoder packet sizes");
        Check(speech[100..^100].Select((s, i) => Math.Abs(s - high[(i + 100) * 3])).Max() < .001,
            "upper speech band distorted or delayed");
        var aliased = Reduce(Tone(8100), 960);
        Check(aliased[100..^100].Max(s => Math.Abs(s)) < .001, "out-of-band audio aliased into speech");
        float[] impulse = new float[48005];
        impulse[24000] = 1;
        var point = Reduce(impulse, 512);
        Check(Array.IndexOf(point, point.Max()) == 8000, "timestamp moved during decimation");
        foreach (int length in new[] { 0, 1, 2, 3, 191, 192, 193, 23999, 24000, 24001 })
            Check(Reduce(new float[length], 127).All(s => s == 0), "filter tail generated audio");
        Console.WriteLine("PASS 48/16 kHz speech passband, anti-aliasing, exact length and word alignment");
    }

    private static async Task Output()
    {
        var ring = new OutputRing(4);
        float[] values = [0.125f, -0.5f, 4, float.NaN, 0.25f];
        Check(ring.Write(values) == 4 && ring.Write(values) == 0, "queue must be bounded");
        Array.Clear(values);
        float[] block = new float[4];
        Check(ring.ReadStereo(block) == 2 && block.SequenceEqual([0.125f, 0.125f, -0.5f, -0.5f]),
            "copied ownership / dual mono");
        Check(ring.Write([0.75f]) == 1, "ring write after wrap");
        block = new float[8];
        Check(ring.ReadStereo(block) == 3 && block.SequenceEqual([1f, 1f, 0f, 0f, .75f, .75f, 0f, 0f]),
            "ring wrap, nonfinite sample or underrun");
        var test = new OutputRing(1024);
        const int length = 200_000;
        var input = Enumerable.Range(0, length).Select(i => (i % 1024) / 1024f).ToArray();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var producer = Task.Run(() =>
        {
            for (int index = 0; index < length;)
            {
                limit.Token.ThrowIfCancellationRequested();
                int sent = test.Write(input.AsSpan(index, Math.Min(73, length - index)));
                if (sent == 0) Thread.Yield();
                index += sent;
            }
        });
        var consumer = Task.Run(() =>
        {
            var output = new float[122];
            for (int index = 0; index < length;)
            {
                limit.Token.ThrowIfCancellationRequested();
                int frames = test.ReadStereo(output);
                if (frames == 0) Thread.Yield();
                for (int i = 0; i < frames; i++, index++)
                    Check(output[i * 2] == input[index] && output[i * 2 + 1] == input[index], "ring ordering");
            }
        });
        await Task.WhenAll(producer, consumer);
        await ColdPlayback(limit.Token);
    }

    private static async Task ColdPlayback(CancellationToken ct)
    {
        var ring = new OutputRing();
        int block = DeviceCheck.Signal.Block;
        var mono = new float[block * DeviceCheck.Signal.Blocks];
        for (int i = 0; i < DeviceCheck.Signal.Blocks; i++)
            DeviceCheck.Signal.Fill(mono.AsSpan(i * block, block), i);
        var play = ring.WriteAndDrainAsync(mono, ct);
        // The first loopback check on a newly restarted virtual endpoint
        // lost about 820 ms. Hold the consumer beyond the 250 ms queue.
        await Task.Delay(820, ct);
        Check(!play.IsCompleted, "playback finished before the first render callback");
        var stereo = new float[2 * 617];
        var detector = new DeviceCheck.Detector();
        int offset = 0;
        while (offset < mono.Length)
        {
            ct.ThrowIfCancellationRequested();
            int n = ring.ReadStereo(stereo);
            if (n == 0) { await Task.Delay(1, ct); continue; }
            for (int i = 0; i < n; i++)
            {
                Check(stereo[2 * i] == mono[offset + i] && stereo[2 * i + 1] == mono[offset + i],
                    "tone changed after a partial queue write");
                stereo[i] = stereo[2 * i];
            }
            detector.Add(stereo.AsSpan(0, n));
            offset += n;
        }
        await play.WaitAsync(ct);
        Check(detector.Match && detector.Frames == mono.Length && ring.ReadStereo(stereo) == 0,
            "delayed renderer lost or repeated test tones");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stalled = ring.WriteAndDrainAsync(mono.AsMemory(0, block), stop.Token);
        stop.Cancel();
        try { await stalled; Check(false, "drain ignored cancellation"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Console.WriteLine("PASS cold output, exact three-tone playback, partial writes and cancelled drain.");
    }

    private static void NativeLayout()
    {
        Check(Marshal.SizeOf<ProcessAudioParams>() == 12 &&
            Marshal.OffsetOf<ProcessAudioParams>(nameof(ProcessAudioParams.TargetPid)) == 4 &&
            Marshal.OffsetOf<ProcessAudioParams>(nameof(ProcessAudioParams.LoopbackMode)) == 8,
            "activation params ABI");
        Check(Marshal.SizeOf<ProcessAudioVariant>() == (IntPtr.Size == 8 ? 24 : 16) &&
            Marshal.OffsetOf<ProcessAudioVariant>(nameof(ProcessAudioVariant.Length)) == 8 &&
            (int)Marshal.OffsetOf<ProcessAudioVariant>(nameof(ProcessAudioVariant.Data)) == (IntPtr.Size == 8 ? 16 : 12),
            "PROPVARIANT ABI");
        var entry = typeof(WindowsProcessCatalog).GetNestedType("ProcessEntry", BindingFlags.NonPublic)!;
        Check(Marshal.SizeOf(entry) == (IntPtr.Size == 8 ? 568 : 556) &&
            Marshal.OffsetOf(entry, "Heap") == (IntPtr.Size == 8 ? 16 : 12) &&
            Marshal.OffsetOf(entry, "Parent") == (IntPtr.Size == 8 ? 32 : 24) &&
            Marshal.OffsetOf(entry, "Name") == (IntPtr.Size == 8 ? 44 : 36), "PROCESSENTRY32W ABI");
        var include = new ProcessAudioParams(1234, false);
        var exclude = new ProcessAudioParams(4321, true);
        Check(include.ActivationType == 1 && include.TargetPid == 1234 && include.LoopbackMode == 0 &&
              exclude.TargetPid == 4321 && exclude.LoopbackMode == 1, "process loopback direction");
        Reject<ArgumentOutOfRangeException>(() => new ProcessAudioParams(0, false), "zero PID");
    }

    [SupportedOSPlatform("windows")]
    private static void WindowsApi()
    {
        nint dll = NativeLibrary.Load("mmdevapi.dll", typeof(AudioTests).Assembly, DllImportSearchPath.System32);
        try { Check(NativeLibrary.TryGetExport(dll, "ActivateAudioInterfaceAsync", out _), "activation API missing"); }
        finally { NativeLibrary.Free(dll); }

        var callbackType = typeof(ProcessLoopback).GetNestedType("Completion", BindingFlags.NonPublic)!;
        var handler = Activator.CreateInstance(callbackType, nonPublic: true)!;
        nint unknown = Marshal.GetIUnknownForObject(handler);
        try
        {
            foreach (var type in callbackType.GetInterfaces())
            {
                var iid = type.GUID;
                int hr = Marshal.QueryInterface(unknown, in iid, out nint view);
                Check(hr == 0 && view != 0, "COM callback unavailable: " + type.Name);
                Marshal.Release(view);
            }
        }
        finally { Marshal.Release(unknown); }

        using var current = Process.GetCurrentProcess();
        var identity = new AppNode(current.Id, 0, current.StartTime.ToUniversalTime().ToFileTimeUtc(),
            Environment.ProcessPath!, true);
        using var pin = WindowsProcessCatalog.Pin(identity);
        WindowsProcessCatalog.VerifyAlive(pin);
        Reject<InvalidOperationException>(() => WindowsProcessCatalog.Pin(identity with { Birth = 1 }), "reused current PID");
    }
}
