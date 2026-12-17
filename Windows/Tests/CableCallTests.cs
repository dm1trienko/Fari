namespace Fari.Tests;

public static partial class RecordingTests
{
    // The test peer uses a dedicated microphone helper like a browser.
    // It has no output, reads only the known test cable and drops every packet.
    internal static async Task CaptureForCall()
    {
        CheckHost();
        Check(Console.IsInputRedirected, "missing call coordinator");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = limit.Token;
        var audio = new WindowsAudioPlatform();
        var cable = (await CheckCable(audio)).Inputs.Single();
        await using var input = await audio.StartInputAsync(RecorderSource.Mic(cable.Uid, cable.Name),
            _ => { }, _ => limit.Cancel(), ct);
        Check(await Console.In.ReadLineAsync(ct) == null, "unexpected call input request");
    }

    private static async Task VerifyFeedbackGuard(WindowsAudioPlatform audio, CancellationToken ct)
    {
        var cable = (await CheckCable(audio)).Inputs.Single();
        try
        {
            await using var input = await audio.StartInputAsync(RecorderSource.Mic(cable.Uid, cable.Name),
                _ => { }, _ => { }, ct);
        }
        catch (InvalidOperationException ex) when (ex.Message == AudioRoutes.Feedback)
        {
            Console.WriteLine("PASS feedback guard refused the same virtual cable in both directions");
            return;
        }
        throw new InvalidOperationException("The same cable cannot be monitored back onto itself");
    }

    // Discover the sibling through real WASAPI session metadata. No mock
    // endpoints, synthetic clock or automatic-recording preference here.
    private sealed class CableCall(WindowsAudioPlatform audio, AudioApplication expected)
    {
        private readonly AutomationEngine rules = new();
        private int started, ended;

        private async Task<AudioApplication?> Poll(CancellationToken ct)
        {
            var devices = await audio.DevicesAsync(ct);
            rules.Tick(devices, DateTimeOffset.UtcNow, AudioClock.Now, TimeZoneInfo.Utc);
            return devices.Applications.SingleOrDefault(a => a.Pid == expected.Pid && a.Uid == expected.Uid);
        }

        internal async Task WaitForCall(RecorderProfile profile, CancellationToken token)
        {
            CheckHost();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var rule = new CallRule { Uid = expected.Uid, Name = expected.Name, Profile = profile };
            Check(!rule.Automatic && RuleValidation.Call(rule) == null, "expected a valid suggestion rule");
            rules.Started += (r, app) =>
            {
                Check(!r.Automatic && app.Pid == expected.Pid && app.Uid == expected.Uid &&
                      app.Capturing && app.Rendering, "unexpected call suggestion");
                started++;
            };
            rules.Ended += uid =>
            {
                Check(uid == expected.Uid, "wrong call ended");
                ended++;
            };
            rules.Apply(new AutomationSettings { Calls = [rule] }, DateTimeOffset.UtcNow);
            double since = AudioClock.Now;
            do
            {
                Check(await Poll(ct) is { Capturing: false, Rendering: true } && started == 0 && ended == 0,
                    "playback alone must never trigger the suggestion");
                await Task.Delay(400, ct);
            } while (AudioClock.Now - since < 4.5);
            Console.WriteLine("CALL_OPEN_INPUT");
            since = AudioClock.Now;
            while (started == 0)
            {
                await Task.Delay(400, ct);
                await Poll(ct);
            }
            Check(AudioClock.Now - since >= 4 && started == 1 && ended == 0,
                "unexpected start timing or duplicate call suggestion");
            Console.WriteLine("PASS live call detection, playback ignored, one suggestion after duplex activity");
        }

        internal async Task WaitForEnd(CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(55));
            var ct = timeout.Token;
            double since = AudioClock.Now;
            do
            {
                await Task.Delay(800, ct);
                await Poll(ct);
            } while (ended == 0);
            Check(AudioClock.Now - since >= 30 && started == 1 && ended == 1,
                "expected one call end after the disconnect grace period");
            Console.WriteLine("PASS live call ended once after the microphone session closed and 30 seconds elapsed");
        }
    }
}
