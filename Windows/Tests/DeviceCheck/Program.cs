using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Fari.DeviceCheck;

internal static class Program
{
    internal const int Success = 0, Failure = 1, Usage = 2, Skipped = 77, Interrupted = 130;

    private const string Help = """
        Fari.DeviceCheck [--test-app] [--test-microphone]
        No arguments       Device counts only. No audio, no real measurement.
        --self-test        Generated samples in memory, no devices or playback.
        --test-session     Open a Windows process loopback session for an idle
                           child, then close it. No playback or microphone.
        --test-app         Play three quiet tones on the default output and check
                           process loopback for this test's own child only.
        --test-microphone  Local console only. Speak into the default input for
                           5 seconds. Only duration and levels are printed.
        Both flags         Run the two measurements together. Ctrl+C cancels.
        No recordings, external services or volume changes.
        Exit codes         0 success, 1 failure, 2 usage, 77 skipped, 130 cancelled.
        """;

    public static async Task<int> Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(Help); return Success; }
        if (args is ["--self-test"])
        {
            bool ok = Signal.SelfTest();
            Console.WriteLine($"self_test={(ok ? "PASS" : "FAIL")} measurement=NOT_MEASURED");
            return ok ? Success : Failure;
        }
        if (OperatingSystem.IsWindows() && args is ["--test-app" or "--test-session", Tone.PrivateFlag])
            return await Tone.RenderChild(idle: args[0] == "--test-session");
        bool session = args is ["--test-session"];
        if (!session && (args.Any(a => a is not ("--test-app" or "--test-microphone")) || args.Distinct().Count() != args.Length))
        {
            Console.Error.WriteLine("Invalid arguments. Run with --help. measurement=NOT_MEASURED");
            return Usage;
        }

        bool app = args.Contains("--test-app"), mic = args.Contains("--test-microphone");
        bool windows = OperatingSystem.IsWindows();
        // Inventory and microphone-only checks never activate a process audio client.
        bool checkProcess = app || session;
        bool processes = checkProcess
            ? await WindowsAudioPlatform.CheckProcessLoopbackAsync() : WindowsAudioPlatform.ProcessLoopbackSupported;
        string availability = !checkProcess && WindowsAudioPlatform.RequiresProcessLoopbackProbe
            ? "unverified" : processes ? "supported" : "unsupported";
        Console.WriteLine($"os={(windows ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "other")} " +
            $"version={Environment.OSVersion.Version} arch={RuntimeInformation.ProcessArchitecture} " +
            $"process_loopback={availability}");
        if (!OperatingSystem.IsWindows())
        {
            NoInventory();
            return app || mic || session ? Skip("windows_required") : Info();
        }
        if (mic && (!Environment.UserInteractive || Console.IsInputRedirected || Ci("CI") || Ci("GITHUB_ACTIONS")))
            return Skip("local_console_required");

        using var cancel = new CancellationTokenSource();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        void Stop(object? _, ConsoleCancelEventArgs e) { e.Cancel = true; cancel.Cancel(); }
        Console.CancelKeyPress += Stop;
        try
        {
            if (session)
            {
                if (!processes) return Skip("process_loopback_unsupported");
                // Newer CI hosts normally skip the Windows 10 capability probe.
                // Exercise its real MTA activation here, before starting the child.
                if (!WindowsAudioPlatform.RequiresProcessLoopbackProbe && !await CheckActivation().WaitAsync(limit.Token))
                {
                    Console.Error.WriteLine("self_activation=FAIL measurement=NOT_MEASURED");
                    return Failure;
                }
                Console.WriteLine("self_activation=PASS measurement=NOT_MEASURED");
                await using var child = await Tone.Create(limit.Token, idle: true);
                var probe = await ChildLoopback.Open(child, limit.Token);
                await using (probe) await Task.Delay(750, limit.Token);
                // Windows can return silence or no packets at all when the
                // child never renders. Neither verifies a physical device.
                var ok = probe.CleanStop && !probe.NonSilent;
                Console.WriteLine($"loopback_session={(ok ? "PASS" : "FAIL")} frames={probe.Frames} measurement=NOT_MEASURED");
                return ok ? Success : Failure;
            }
            var platform = new WindowsAudioPlatform(disableProcessLoopback: !checkProcess);
            AudioDevices devices;
            try { devices = await platform.DevicesAsync(limit.Token).WaitAsync(limit.Token); }
            catch (Exception ex) when (Unavailable(ex))
            {
                NoInventory();
                return app || mic ? Skip("audio_service_unavailable") : Info();
            }
            Console.WriteLine($"inputs={devices.Inputs.Count} outputs={devices.Outputs.Count} applications={devices.Applications.Count}");
            if (!app && !mic) return Info();
            if (app && !devices.ProcessLoopback) return Skip("process_loopback_unsupported");
            if (app && !devices.Outputs.Any(d => d.IsDefault)) return Skip("no_default_output");
            var input = devices.Inputs.FirstOrDefault(d => d.IsDefault);
            if (mic && input == null) return Skip("no_default_input");
            return await Measure(platform, app, mic ? input : null, limit.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Console.WriteLine("result=CANCELLED");
            return Interrupted;
        }
        catch (Exception ex) when (Unavailable(ex)) { return Skip("audio_device_unavailable"); }
        catch (Exception ex)
        {
            string reason = ex switch
            {
                OperationCanceledException or TimeoutException => "timeout",
                _ when HasCode(ex, 0x80070005) => "audio_access_denied",
                _ => "audio_check_error"
            };
            Console.Error.WriteLine($"result=FAIL reason={reason} hresult=0x{ex.GetBaseException().HResult:X8}");
            return Failure;
        }
        finally { Console.CancelKeyPress -= Stop; }
    }

    private static bool Ci(string name) =>
        Environment.GetEnvironmentVariable(name)?.ToLowerInvariant() is "true" or "1" or "yes";

    private static void NoInventory() => Console.WriteLine("inputs=unavailable outputs=unavailable applications=unavailable");

    private static int Info()
    {
        Console.WriteLine("result=INFO measurement=NOT_MEASURED");
        return Success;
    }

    private static int Skip(string reason)
    {
        Console.WriteLine($"result=SKIP reason={reason} measurement=NOT_MEASURED");
        return Skipped;
    }

    private static bool HasCode(Exception? ex, params ReadOnlySpan<uint> codes)
    {
        for (; ex != null; ex = ex.InnerException)
            if (codes.Contains(unchecked((uint)ex.HResult))) return true;
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static Task<bool> CheckActivation()
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        void Stage(string name) =>
            Console.WriteLine($"activation_stage={name} elapsed_ms={elapsed.ElapsedMilliseconds}");
        return ProcessLoopbackAvailability.CheckAsync(ct => ProcessLoopback.Probe(ct, Stage),
            ProcessLoopbackAvailability.ActivationLimit, error =>
                Console.Error.WriteLine($"activation_error={error.GetType().Name} hr=0x{error.HResult:X8}"),
            () => Stage("retry_missing_reply"));
    }

    // Missing audio service, missing endpoint or disconnected driver. Permission
    // errors and invalid audio formats remain failures, never a successful skip.
    internal static bool Unavailable(Exception ex) => ex is MissingEndpoint ||
        HasCode(ex, 0x80070422, 0x80070426, 0x80070490, 0x800706BA, 0x88890004, 0x8889000F, 0x88890010, 0x88890026);

    [SupportedOSPlatform("windows")]
    private static async Task<int> Measure(WindowsAudioPlatform platform, bool app, AudioEndpoint? input, CancellationToken ct)
    {
        if (app) Console.WriteLine("NOTICE Three quiet synthetic tones will play on the default output.");
        if (input != null)
        {
            Console.WriteLine("WARNING The default microphone will be active for 5 seconds. Speak when prompted. " +
                "Only duration and level totals are kept in memory. Ctrl+C cancels.");
            await Task.Delay(1000, ct);
        }

        await using var tone = app ? await Tone.Create(ct) : null;
        await using var probe = tone == null ? null : await ChildLoopback.Open(tone, ct);
        if (probe != null) await probe.WaitForPackets(ct);
        var meter = new MicrophoneMeter();
        int broken = 0;
        var microphone = input == null ? null : await platform.StartInputAsync(RecorderSource.Mic(input.Uid),
            meter.Add, _ => Interlocked.Exchange(ref broken, 1), ct);
        bool ok = true;
        var played = tone?.Play(ct) ?? Task.CompletedTask;
        if (microphone != null)
        {
            await using (microphone)
            {
                Console.WriteLine("microphone=ACTIVE speak_now=true");
                double start = AudioClock.Now;
                for (int i = 1; i <= 5 && Volatile.Read(ref broken) == 0; i++)
                {
                    var wait = start + i - AudioClock.Now;
                    if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), ct);
                    var sample = meter.Snapshot();
                    Console.WriteLine($"microphone_seconds={sample.Seconds:F3} " +
                        $"rms_dbfs={Meter.Db(sample.Rms):F1} peak_dbfs={Meter.Db(sample.Peak):F1}");
                }
            }
            var final = meter.Snapshot();
            bool present = Volatile.Read(ref broken) == 0 && final.Seconds is >= 4.5 and <= 5.5;
            ok = present && final.Peak > .0001;
            Console.WriteLine($"microphone={(ok ? "PASS" : "FAIL")} " +
                $"status={(!present ? "incomplete" : ok ? "signal" : "silent")} frames={final.Frames}");
        }
        await played;
        if (probe != null)
        {
            await probe.DisposeAsync();
            Console.WriteLine($"app={(probe.Success ? "PASS" : "FAIL")} " +
                $"tone_sequence={(probe.SignalFound ? "matched" : "missing")} frames={probe.Frames}");
            ok &= probe.Success;
        }
        Console.WriteLine($"result={(ok ? "PASS" : "FAIL")}");
        return ok ? Success : Failure;
    }
}

internal sealed class MissingEndpoint : Exception;
