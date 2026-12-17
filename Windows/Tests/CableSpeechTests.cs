namespace Fari.Tests;

public static partial class RecordingTests
{
    private static string MediaFixtureRoot()
    {
        CheckHost();
        var workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE");
        if (!Path.IsPathFullyQualified(workspace ?? "")) throw new InvalidOperationException("Missing workspace");
        return Path.Combine(workspace!, ".build", "win");
    }

    // Only the generated control from the same workflow can be played. Open
    // the verified virtual endpoint by ID. The recorder is a sibling process.
    internal static async Task PlayCableSpeech()
    {
        string data = MediaFixtureRoot();
        Check(Console.IsInputRedirected && Console.IsOutputRedirected, "missing speech coordinator");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var platform = new WindowsAudioPlatform();
        var devices = await CheckCable(platform);
        var endpoint = devices.Outputs.Single(x => x.IsDefault);
        var media = new MediaTools(Path.Combine(data, "resources", "Media"));
        var samples = new List<float>();
        await foreach (float[] packet in media.DecodeAsync(Path.Combine(data, "russian.wav"), ct: ct))
        {
            samples.AddRange(packet);
            Check(samples.Count <= 15 * AudioClock.Rate, "unexpectedly long control");
        }
        Check(samples.Count > 3 * AudioClock.Rate, "missing speech sample");
        await using var player = await platform.StartOutputAsync(endpoint.Uid, _ => limit.Cancel(), ct);
        Console.WriteLine("SPEECH_READY");
        Check(await Console.In.ReadLineAsync(ct) == "OPEN", "missing duplex request");
        // Simulate the other end of a call. Open only the verified virtual
        // input and discard packets. Do not monitor or route them to output.
        var cable = (await CheckCable(platform)).Inputs.Single();
        await using var input = await platform.StartInputAsync(RecorderSource.Mic(cable.Uid, cable.Name),
            _ => { }, _ => limit.Cancel(), ct);
        Check(await Console.In.ReadLineAsync(ct) == "PLAY", "missing playback request");
        var pcm = samples.ToArray();
        const int block = AudioClock.Rate / 50;
        double started = AudioClock.Now;
        for (int i = 0; i < pcm.Length; i += block)
        {
            ct.ThrowIfCancellationRequested();
            double delay = started + (double)i / AudioClock.Rate - AudioClock.Now - .1;
            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            player.Write(pcm.AsSpan(i, Math.Min(block, pcm.Length - i)));
        }
        await Task.Delay(450, ct);
        Console.WriteLine("SPEECH_DONE");
        Check(await Console.In.ReadLineAsync(ct) == null, "unexpected playback command");
    }

    private static async Task VerifyRecordedSpeech(string root, RecordingLibrary store, RecorderSession session,
        CancellationToken ct)
    {
        Check(session.Tracks.Count == 2 && session.Tracks.All(t => t.Issue == null) &&
              session.Tracks.Any(t => t.Source.Kind == RecorderSourceKind.Application) &&
              session.Tracks.Any(t => t.Source.Kind == RecorderSourceKind.Microphone),
              "the two conversation sources did not both record");
        var frames = session.Tracks.Select(t => Samples(store, session, t.Id).Length).ToArray();
        Check(frames[0] == frames[1] && frames[0] > AudioClock.Rate * 3, "recorded speech alignment");
        string resources = Path.Combine(MediaFixtureRoot(), "resources");
        var media = new MediaTools(Path.Combine(resources, "Media"));
        using var speech = new SpeechService(resources, Path.Combine(root, "Speech")) { Language = "ru" };
        using var speakers = new SpeakerService(root);
        var jobs = new AudioJobs(media, speech, speakers, Path.Combine(root, "Jobs"));
        await jobs.PrepareAsync(store, session.Id, "tiny", null, true, false, false,
            new InlineProgress<double>(_ => { }), ct);
        store.Load();
        var saved = store.Session(session.Id) ?? throw new InvalidOperationException("Missing conversation");
        Check(saved.Model == "tiny" && saved.Pending == null && saved.Tracks.Count == 2,
            "library did not finish transcription");
        foreach (var track in saved.Tracks)
        {
            var phrases = saved.Phrases.Where(p => p.SourceId == track.Id).ToArray();
            string text = string.Join(" ", phrases.Select(p => p.Text));
            int matches = ModelReleaseTests.RussianKeywords(text);
            Console.WriteLine($"recorded_speech {track.Source.Kind} frames={frames[0]} " +
                              $"matched_keywords={matches}/5 phrases={phrases.Length}");
            Check(matches >= 3 && phrases.Length > 0 &&
                  phrases.All(p => p.Start >= 0 && p.End > p.Start && p.End <= track.Duration + .001),
                  "invalid or missing timed speech on " + track.Source.Kind);
        }
        Console.WriteLine("PASS recorded Russian speech from an application and virtual input, saved timestamps and library reload");
    }
}
