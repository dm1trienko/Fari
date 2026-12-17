namespace Fari.Tests;

public static partial class RecordingTests
{
    // One disposable, initially soundless Windows VM. Never allow a physical
    // input, a default microphone fallback, or a recording outside this test.
    private static void CheckHost()
    {
        Check(OperatingSystem.IsWindows() &&
              Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
              Environment.GetEnvironmentVariable("GITHUB_JOB") == "audio" &&
              Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "requires an isolated GitHub Windows VM");
    }

    internal static async Task<AudioDevices> CheckCable(WindowsAudioPlatform platform, bool processLoopback = true)
    {
        CheckHost();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var devices = await platform.DevicesAsync(ct);
        static bool Cable(AudioEndpoint device) =>
            device.IsVirtual && device.Name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < 30 && (devices.Inputs.Count == 0 || !devices.Outputs.Any(d => d.IsDefault)); i++)
        {
            await Task.Delay(500, ct);
            devices = await platform.DevicesAsync(ct);
        }
        Console.WriteLine($"cable_endpoints inputs={devices.Inputs.Count} outputs={devices.Outputs.Count}");
        Check(devices.ProcessLoopback == processLoopback && devices.Inputs.Count == 1 && devices.Inputs.All(Cable) &&
              devices.Inputs[0].Name.StartsWith("CABLE Output", StringComparison.OrdinalIgnoreCase) &&
              devices.Outputs.All(Cable) && devices.Outputs.Any(d => d.IsDefault),
              "expected only the verified virtual cable endpoints");
        return devices;
    }

    // Measure packets before file alignment. Compare with the saved WAV to
    // distinguish driver delivery failures from gaps introduced by the writer.
    private sealed class CableProbe(WindowsAudioPlatform platform) : IAudioPlatform
    {
        private sealed class StreamAudit
        {
            private readonly DeviceCheck.Detector detector = new();
            private long? end;
            private int packets, gaps;
            private long maxError;

            internal void Receive(AudioPacket packet)
            {
                detector.Add(packet.Samples);
                var (at, samples) = RecordingClock.Align(packet.Samples, RecordingClock.Stamp(packet.Time), end);
                if (end is { } prev && at != prev)
                {
                    gaps++;
                    maxError = Math.Max(maxError, Math.Abs(at - prev));
                }
                end = at + samples.Length;
                packets++;
            }

            internal void Report(string name) =>
                Console.WriteLine($"raw_{name} packets={packets} frames={detector.Frames} gaps={gaps} " +
                                  $"max_gap={maxError} tone_sequence={(detector.Match ? "matched" : "missing")}");
        }

        private readonly StreamAudit input = new(), loopback = new(), application = new();

        public Task<AudioDevices> DevicesAsync(CancellationToken ct = default) => platform.DevicesAsync(ct);
        public Task<IAudioOutput> StartOutputAsync(string uid, Action<string> failed, CancellationToken ct = default)
            => throw new InvalidOperationException("The capture probe must never render audio.");
        public Task<IAsyncDisposable> StartInputAsync(RecorderSource source, Action<AudioPacket> receive,
            Action<string> failed, CancellationToken ct = default)
        {
            var audit = source.Kind switch
            {
                RecorderSourceKind.Microphone => input,
                RecorderSourceKind.Application => application,
                _ => loopback
            };
            return platform.StartInputAsync(source, packet =>
            {
                audit.Receive(packet);
                receive(packet);
            }, failed, ct);
        }

        internal void Report(bool separate)
        {
            input.Report("input");
            loopback.Report("loopback");
            if (separate) application.Report("application");
        }
    }

    internal static async Task VirtualCable()
    {
        Check(Console.IsInputRedirected, "missing coordinator");
        bool speech = Environment.GetEnvironmentVariable("FARI_CABLE_SPEECH") == "1";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(speech ? 400 : 80));
        var ct = limit.Token;
        string? endpoint = Environment.GetEnvironmentVariable("FARI_TEST_ENDPOINT");
        Check(endpoint is null or "events" or "polling", "unknown endpoint test");
        var platform = new WindowsAudioPlatform(disableProcessLoopback: endpoint != null,
            disableLoopbackEvents: endpoint == "polling");
        var devices = await CheckCable(platform, processLoopback: endpoint == null);
        if (endpoint != null)
        {
            // A disabled per-process route may never start a full system capture.
            try
            {
                await using var unexpected = await platform.StartInputAsync(RecorderSource.App("test", "Test"),
                    _ => { }, _ => { }, ct);
                throw new InvalidOperationException("Unsupported application capture unexpectedly started");
            }
            catch (NotSupportedException error) when (error.Message == AudioRoutes.OldSystem) { }
        }
        using var native = endpoint != null && OperatingSystem.IsWindows()
            ? new EndpointProbe(devices.Outputs.Single(d => d.IsDefault)) : null;
        RecorderSource? selected = null;
        CableCall? call = null;
        if (Environment.GetEnvironmentVariable("FARI_CABLE_TEST_PID") is { } pid)
        {
            int target = int.Parse(pid);
            AudioApplication? app = null;
            for (int attempt = 0; attempt < 30 && app == null; attempt++)
            {
                app = devices.Applications.SingleOrDefault(a => a.Pid == target && a.Rendering &&
                    a.Name.StartsWith(speech ? "Fari.Tests" : "Fari.DeviceCheck", StringComparison.OrdinalIgnoreCase));
                if (app == null)
                {
                    await Task.Delay(100, ct);
                    devices = await platform.DevicesAsync(ct);
                }
            }
            if (app == null) throw new InvalidOperationException("The selected renderer was not in the live application list.");
            selected = RecorderSource.App(app.Uid, app.Name);
            if (speech) call = new CableCall(platform, app);
        }
        string root = Directory.CreateTempSubdirectory("Fari-WASAPI-").FullName;
        try
        {
            using var store = new RecordingLibrary(root);
            store.Load();
            var probe = new CableProbe(platform);
            await using var engine = new RecordingEngine(probe, store);
            var cable = RecorderSource.Mic(devices.Inputs.Single().Uid, "Virtual cable");
            var system = speech ? selected ?? throw new InvalidOperationException("Missing speech renderer")
                : RecorderSource.System;
            var profile = new RecorderProfile
            {
                Mode = RecorderMode.Conversation, Sources = [cable, system], Quality = RecorderQuality.Wav,
                AutoTranscribe = false, FallbackMic = false
            };
            if (selected != null && !speech) profile.Sources.Add(selected);
            if (call != null) await call.WaitForCall(profile, ct);
            await engine.StartAsync(profile, ct);
            Check(engine.Status.Phase == RecordingPhase.Recording, "recording both WASAPI streams");
            Console.WriteLine("CABLE_READY");
            if (selected != null && !speech)
            {
                Check(await Console.In.ReadLineAsync(ct) == "MARK", "missing application boundary");
                engine.Mark("Second renderer");
                Console.WriteLine("MARKED");
            }
            // The test runner launches a separate process tree. Windows correctly
            // excludes the recorder and its own children from the system track.
            Check(await Console.In.ReadLineAsync(ct) == "STOP", "the independent generator exited unexpectedly");
            await Task.Delay(500, ct);
            var session = await engine.StopAsync(ct) ?? throw new InvalidOperationException("No recording");
            if (speech)
            {
                Console.WriteLine("SPEECH_CLOSED");
                await Task.WhenAll(call!.WaitForEnd(ct), VerifyRecordedSpeech(root, store, session, ct));
                return;
            }
            probe.Report(selected != null);
            Check(session.Tracks.Count == profile.Sources.Count, "missing audio track");
            var a = Samples(store, session, cable.Id);
            var b = Samples(store, session, system.Id);
            Check(a.Length == b.Length && a.Length > AudioClock.Rate, "WASAPI recordings must share one timeline");
            static bool Match(string channel, short[] samples)
            {
                var detector = new DeviceCheck.Detector();
                float[] block = new float[960];
                for (int at = 0; at < samples.Length; at += block.Length)
                {
                    int n = Math.Min(block.Length, samples.Length - at);
                    for (int i = 0; i < n; i++) block[i] = samples[at + i] / 32768f;
                    detector.Add(block.AsSpan(0, n));
                }
                Console.WriteLine($"{channel} frames={detector.Frames} peak={samples.Max(x => Math.Abs((int)x))} " +
                                  $"tone_sequence={(detector.Match ? "matched" : "missing")}");
                return detector.Match;
            }
            if (selected == null)
            {
                bool inputOk = Match("virtual_input", a);
                bool systemOk = Match("system_loopback", b);
                Check(inputOk && systemOk, "expected the full 700/1100/700 Hz sequence on BOTH saved tracks");
                if (endpoint != null)
                    Console.WriteLine($"PASS WASAPI endpoint {endpoint}, both WAVs and refusal of per-process capture");
            }
            else
            {
                // One known renderer at a time. Both must reach the cable but
                // the application and system tracks must not duplicate either one.
                var c = Samples(store, session, selected.Id);
                int split = checked((int)RecordingClock.Stamp(session.Bookmarks.Single().Time));
                Check(a.Length == c.Length && split > AudioClock.Rate && split < c.Length - AudioClock.Rate,
                    "app, system and input do not share the bookmarked timeline");
                Check(Match("input_first", a[..split]) && Match("input_second", a[split..]),
                    "the virtual microphone must receive both signals");
                Check(Match("selected_app", c[..split]) && Match("other_app", b[split..]),
                    "expected one complete sequence per renderer");
                int appLeak = c[split..].Max(x => Math.Abs((int)x));
                int systemLeak = b[..split].Max(x => Math.Abs((int)x));
                Console.WriteLine($"isolation selected_leak={appLeak} system_leak={systemLeak} split_frame={split}");
                Check(appLeak <= 2 && systemLeak <= 2, "one renderer was audible on the wrong track");
                Console.WriteLine("PASS application isolation, mutually exclusive WAV tracks, input and bookmark");
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
