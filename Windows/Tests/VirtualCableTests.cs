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

    internal static async Task<AudioDevices> CheckCable(WindowsAudioPlatform platform)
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
        Check(devices.ProcessLoopback && devices.Inputs.Count == 1 && devices.Inputs.All(Cable) &&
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

        private readonly StreamAudit input = new(), loopback = new();

        public Task<AudioDevices> DevicesAsync(CancellationToken ct = default) => platform.DevicesAsync(ct);
        public Task<IAudioOutput> StartOutputAsync(string uid, Action<string> failed, CancellationToken ct = default)
            => throw new InvalidOperationException("The capture probe must never render audio.");
        public Task<IAsyncDisposable> StartInputAsync(RecorderSource source, Action<AudioPacket> receive,
            Action<string> failed, CancellationToken ct = default)
        {
            var audit = source.Kind == RecorderSourceKind.Microphone ? input : loopback;
            return platform.StartInputAsync(source, packet =>
            {
                audit.Receive(packet);
                receive(packet);
            }, failed, ct);
        }

        internal void Report()
        {
            input.Report("input");
            loopback.Report("loopback");
        }
    }

    internal static async Task VirtualCable()
    {
        Check(Console.IsInputRedirected, "missing coordinator");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var platform = new WindowsAudioPlatform();
        var devices = await CheckCable(platform);
        string root = Directory.CreateTempSubdirectory("Fari-WASAPI-").FullName;
        try
        {
            using var store = new RecordingLibrary(root);
            store.Load();
            var probe = new CableProbe(platform);
            await using var engine = new RecordingEngine(probe, store);
            var cable = RecorderSource.Mic(devices.Inputs.Single().Uid, "Virtual cable");
            var system = RecorderSource.System;
            var profile = new RecorderProfile
            {
                Mode = RecorderMode.Conversation, Sources = [cable, system], Quality = RecorderQuality.Wav,
                AutoTranscribe = false, FallbackMic = false
            };
            await engine.StartAsync(profile, ct);
            Check(engine.Status.Phase == RecordingPhase.Recording, "recording both WASAPI streams");
            Console.WriteLine("CABLE_READY");
            // The test runner launches a separate process tree. Windows correctly
            // excludes the recorder and its own children from the system track.
            Check(await Console.In.ReadLineAsync(ct) == "STOP", "the independent generator exited unexpectedly");
            await Task.Delay(500, ct);
            var session = await engine.StopAsync(ct) ?? throw new InvalidOperationException("No recording");
            probe.Report();
            Check(session.Tracks.Count == 2, "expected two audio tracks");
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
            bool inputOk = Match("virtual_input", a);
            bool systemOk = Match("system_loopback", b);
            Check(inputOk && systemOk, "expected the full 700/1100/700 Hz sequence on BOTH saved tracks");
        }
        finally { Directory.Delete(root, true); }
    }
}
