using System.Security.Cryptography;
using NAudio.Wave;

namespace Fari.Tests;

// Uses the shipped codecs, a temporary library and a silent in-memory audio sink.
// Never enumerate devices or route the test signal to a microphone or speaker.
public static class MediaTests
{
    private const int Rate = AudioClock.Rate, Frames = 60037;
    private const double Duration = Frames / (double)Rate;
    private static readonly IProgress<double> Ignore = new InlineProgress<double>(_ => { });

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException("Media test failed. " + reason);
    }

    private static async Task Fails<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Media test expected {typeof(T).Name}.");
    }

    private static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static float[][] Stereo(string path)
    {
        var channels = new[] { new float[Frames], new float[Frames] };
        short[] pcm = new short[Frames * 2];
        for (int i = 0; i < Frames; i++)
        {
            double phase = 2 * Math.PI * 440 * i / Rate;
            pcm[2 * i] = (short)(9200 * Math.Sin(phase) + 600);
            pcm[2 * i + 1] = (short)(6500 * Math.Cos(phase * 2) - 300);
            channels[0][i] = pcm[2 * i] / 32768f;
            channels[1][i] = pcm[2 * i + 1] / 32768f;
        }
        using var writer = new WaveFileWriter(path, new WaveFormat(Rate, 16, 2));
        writer.WriteSamples(pcm, 0, pcm.Length);
        return channels;
    }

    private static async Task<float[]> Read(IAsyncEnumerable<float[]> chunks)
    {
        List<float> samples = [];
        await foreach (var chunk in chunks)
        {
            Check(chunk.Length > 0 && chunk.All(float.IsFinite), "Empty or non-finite packet.");
            samples.AddRange(chunk);
        }
        return samples.ToArray();
    }

    // Deliberately omit FFmpeg and ffprobe: saving a native WAV and previewing
    // its original signal must not depend on any child process.
    private static async Task Original(string work, CancellationToken ct)
    {
        var media = new MediaTools(Path.Combine(work, "without-codecs"));
        var path = Path.Combine(work, "Исходная дорожка.wav");
        short[] pcm = Enumerable.Range(0, Frames).Select(i => (short)(i * 97)).ToArray();
        pcm[0] = short.MinValue;
        pcm[^1] = short.MaxValue;
        using (var wav = new RecordingWav(path)) wav.Write(pcm, 0);
        var samples = pcm.Select(n => n / 32768f).ToArray();
        Check(await media.ProbeAsync(path, ct) == new AudioInfo(Duration, 1, Rate), "Native PCM probe.");
        Check((await Read(media.DecodeAsync(path, ct: ct))).SequenceEqual(samples), "Native samples or final packet.");
        var clip = await Read(media.DecodeAsync(path, 4799d/Rate, 9612d/Rate, 0, ct));
        Check(clip.SequenceEqual(samples[4799..9612]), "Native sample-accurate seek.");
        Check((await Read(media.DecodeAsync(path,Duration,ct:ct))).Length == 0, "End of recording.");
        Check((await Read(media.DecodeAsync(path,double.MaxValue,ct:ct))).Length == 0, "Seek beyond end.");
        await Fails<InvalidDataException>(() => Read(media.DecodeAsync(path, channel:1, ct:ct)));
        var analysis = await media.AnalyzeAsync(path, ct);
        Check(analysis.Frames == Frames && analysis.Peaks.Max() == 1 && analysis.Digest == Digest(path),
            "Native analysis or hash.");
        using (var stop = new CancellationTokenSource())
        {
            await using var blocks = media.DecodeAsync(path,ct:stop.Token).GetAsyncEnumerator();
            Check(await blocks.MoveNextAsync() && blocks.Current.Length == 4800, "Native packet size.");
            stop.Cancel();
            await Fails<OperationCanceledException>(() => blocks.MoveNextAsync().AsTask());
        }
        using (var file = File.Open(path,FileMode.Open,FileAccess.Write,FileShare.None))
            file.SetLength(file.Length-2);
        string damaged = Digest(path);
        await Fails<InvalidDataException>(() => media.ProbeAsync(path, ct));
        await Fails<InvalidDataException>(() => Read(media.DecodeAsync(path, ct:ct)));
        Check(Digest(path) == damaged,"A reader edited the damaged original.");
        Console.WriteLine("PASS original PCM without codecs, sample-exact seek, cancellation, hash and truncated audio.");
    }

    public static async Task Run()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        string work = Directory.CreateTempSubdirectory("Fari-Media-").FullName;
        try
        {
            var configured = Environment.GetEnvironmentVariable("FARI_SPEECH_DIR");
            string root = Path.GetFullPath(configured ?? AppContext.BaseDirectory);
            await Original(work, timeout.Token);
            string tools = Path.Combine(root, "Media");
            var media = new MediaTools(tools);
            string input = Path.Combine(work, "Два канала & тест.wav");
            float[][] channels = Stereo(input);
            string digest = Digest(input);
            await Fails<IOException>(() => media.ProbeAsync("relative.wav"));
            await Fails<ArgumentOutOfRangeException>(() => Read(media.DecodeAsync(input, 1, .5)));
            await Fails<ArgumentOutOfRangeException>(() => Read(media.DecodeAsync(input, channel: 2)));
            await Fails<IOException>(() => media.EncodeAsync(media.DecodeAsync(input), input, RecorderQuality.Lossless));
            await Player(media, work, null, [], timeout.Token);
            if (configured == null && !File.Exists(Path.Combine(tools, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg")))
            {
                Console.WriteLine("PASS managed media. Set FARI_SPEECH_DIR to test native codecs.");
                return;
            }

            var info = await media.ProbeAsync(input, timeout.Token);
            Check(info.Channels == 2 && info.Rate == Rate && Math.Abs(info.Seconds - Duration) < 1d / Rate,
                "Stereo probe or duration.");
            using var library = new RecordingLibrary(Path.Combine(work, "Library"));
            library.Load();
            var folder = new RecorderFolder { Name = "Стерео" };
            library.SetFolder(folder);
            using var speech = new SpeechService(root, Path.Combine(work, "Models"));
            using var speakers = new SpeakerService(work);
            string temp = Path.Combine(work, "Jobs");
            var jobs = new AudioJobs(media, speech, speakers, temp);

            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
            {
                var progress = new InlineProgress<double>(p => { if (p >= .45) cancel.Cancel(); });
                await Fails<OperationCanceledException>(() =>
                    jobs.ImportAsync(library, input, folder.Id, true, progress, cancel.Token));
                library.Load();
                Check(library.Sessions.Count == 0 && Digest(input) == digest, "Cancelled stereo import was published.");
            }

            await ReplacedStereo(jobs, library, work, input, timeout.Token);
            var session = await jobs.ImportAsync(library, input, folder.Id, true, Ignore, timeout.Token);
            library.Load();
            session = library.Session(session.Id)!;
            Check(session.Finished && session.Tracks.Count == 2 && session.FolderId == folder.Id &&
                session.Title == Path.GetFileNameWithoutExtension(input) && session.Duration == Duration,
                "Import metadata did not survive reload.");
            string directory = library.DirectoryFor(session.Id);
            InterruptedImport(work, session, directory);
            for (int i = 0; i < channels.Length; i++)
            {
                var track = session.Tracks[i];
                string file = MediaTools.TrackPath(directory, track);
                Check(track.Duration == Duration && track.Sha256 == Digest(file) && track.Bytes == new FileInfo(file).Length &&
                    track.Waveform.Length > 0 && track.Waveform.Max() is > .1f and < .4f, "Wrong per-track analysis.");
                Check((await Read(media.DecodeAsync(file, ct: timeout.Token))).SequenceEqual(channels[i]),
                    $"Channel {i} swapped, truncated or mixed.");
            }
            await Fails<InvalidDataException>(() => jobs.ImportAsync(library, MediaTools.TrackPath(directory, session.Tracks[0]),
                null, true, Ignore, timeout.Token));
            await Exports(media, work, directory, session.Tracks, channels, timeout.Token);
            await Player(media, directory, session.Tracks[0], channels[0], timeout.Token);
            await ConvertTracks(media, jobs, library, session, channels, timeout.Token);
            var mono = await jobs.ImportAsync(library, input, null, false, Ignore, timeout.Token);
            library.Update(mono.Id, s => s.Quality = RecorderQuality.Speech);
            await ReplacedAac(media, jobs, library, mono, input, work, timeout.Token);
            var aac = await jobs.PrepareAsync(library, mono.Id, null, null, false, false, true, Ignore, timeout.Token);
            var saved = aac.Tracks.Single();
            string m4a = MediaTools.TrackPath(library.DirectoryFor(mono.Id), saved);
            Check(saved.File.EndsWith(".m4a", StringComparison.Ordinal) && saved.Sha256 == Digest(m4a) &&
                aac.Duration == Duration && saved.Duration == Duration && aac.Pending == null &&
                Math.Abs((await media.ProbeAsync(m4a, timeout.Token)).Seconds - Duration) < .025, "AAC metadata.");

            var mix = await Read(media.MixAsync(library.DirectoryFor(mono.Id), aac.Tracks,
                AudioVersion.Original, ct: timeout.Token));
            Check(mix.Length == Frames && mix.Max() > .1f, $"AAC padding leaked into mix ({mix.Length} frames).");
            var suffix = await Read(media.MixAsync(library.DirectoryFor(mono.Id), aac.Tracks,
                AudioVersion.Mixer, 1, ct: timeout.Token));
            Check(suffix.Length == Frames - Rate, $"AAC seek drifted ({suffix.Length} frames).");

            string? fixture = Environment.GetEnvironmentVariable("FARI_SPEECH_WAV");
            if (speech.AvailableModels.Contains("tiny"))
                await EmptyRetry(jobs, library, timeout.Token);
            if (!string.IsNullOrEmpty(fixture))
                await Recognize(jobs, library, Path.GetFullPath(fixture), timeout.Token);
            Check(!Directory.EnumerateFileSystemEntries(temp).Any(), "Temporary job file leaked.");
            Check(Digest(input) == digest && !Directory.EnumerateFiles(work, "fari-*", SearchOption.AllDirectories).Any(),
                "Changed import source or leaked temporary export.");
            Console.WriteLine("PASS media import, export, player, recovery and library" +
                (string.IsNullOrEmpty(fixture) ? "." : " with local speech."));
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static async Task Exports(MediaTools media, string work, string directory, List<RecorderTrack> tracks,
        float[][] channels, CancellationToken ct)
    {
        tracks[0].Source.Gain = .5;
        tracks[1].Source.Gain = .25;
        float[] original = await Read(media.MixAsync(directory, [tracks[0]], AudioVersion.Original, ct: ct));
        float[] voice = await Read(media.MixAsync(directory, [tracks[0]], AudioVersion.Voice, ct: ct));
        float[] mixer = await Read(media.MixAsync(directory, tracks, AudioVersion.Mixer, ct: ct));
        Check(original.SequenceEqual(channels[0]), "Original was processed.");
        Check(voice.SequenceEqual(new RecorderDsp().Apply(original, .5, RecorderEffects.Voice)) &&
            !voice.SequenceEqual(original), "Voice effects or their state across packet boundaries.");
        Check(mixer.SequenceEqual(channels[0].Zip(channels[1], (a, b) => a * .5f + b * .25f)), "Wrong mixer levels.");

        foreach (var q in Enum.GetValues<RecorderQuality>())
        {
            string file = Path.Combine(work, q + MediaTools.Extension(q));
            var mix = media.MixAsync(directory, [tracks[0]], AudioVersion.Original, .125, .625, ct);
            long count = await media.EncodeAsync(mix, file, q, .5, Ignore, ct);
            var probe = await media.ProbeAsync(file, ct);
            Check(count == 24000 && probe.Rate == Rate && probe.Channels == 1 && Math.Abs(probe.Seconds - .5) < .025,
                $"Invalid {q} range or length ({count} frames, {probe.Seconds} s).");
            var decoded = await Read(media.DecodeAsync(file, ct: ct));
            if (q is RecorderQuality.Lossless or RecorderQuality.Wav)
                Check(decoded.SequenceEqual(original[6000..30000]), $"{q} changed samples.");
            else
                Check(Math.Abs(decoded.Length - count) <= 1024 && decoded.Max() > .1f, $"{q} lost sound.");
        }

        string destination = Path.Combine(work, "existing.flac");
        File.WriteAllText(destination, "keep");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stop = new InlineProgress<double>(_ => cancel.Cancel());
        var signal = media.MixAsync(directory, tracks, AudioVersion.Mixer, ct: cancel.Token);
        await Fails<OperationCanceledException>(() => media.EncodeAsync(signal, destination, RecorderQuality.Lossless,
            Duration, stop, cancel.Token, replace: true));
        Check(File.ReadAllText(destination) == "keep" && !Directory.EnumerateFiles(work, "fari-*").Any(),
            "Cancellation overwrote a file or leaked an export.");
    }

    private static async Task ConvertTracks(MediaTools media, AudioJobs jobs, RecordingLibrary library,
        RecorderSession session, float[][] channels, CancellationToken ct)
    {
        string directory = library.DirectoryFor(session.Id);
        string wav = MediaTools.TrackPath(directory, session.Tracks[0]);
        string flac = Path.ChangeExtension(wav, ".flac");
        byte[] source = File.ReadAllBytes(wav);
        library.Update(session.Id, s => s.Quality = RecorderQuality.Lossless);
        Task<RecorderSession> Convert(IProgress<double> p, CancellationToken token) =>
            jobs.PrepareAsync(library, session.Id, null, null, false, false, true, p, token);

        // Cancel precisely after encoding the first track, before its analysis.
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var stop = new InlineProgress<double>(p => { if (p >= .35) cancel.Cancel(); });
            await Fails<OperationCanceledException>(() => Convert(stop, cancel.Token));
        }
        library.Load();
        Check(library.Session(session.Id)?.Pending?.Convert == true && File.ReadAllBytes(wav).SequenceEqual(source) &&
            !Directory.EnumerateFiles(directory, "*.flac").Any(), "Cancelled preparation is not resumable.");

        // Detect a same-size edit even if the WAV is still valid. Avoid touching
        // a different file which has taken the intended destination name.
        var edited = source.ToArray();
        edited[^2] ^= 0x7f;
        File.WriteAllBytes(wav, edited);
        await Fails<IOException>(() => Convert(Ignore, ct));
        Check(File.ReadAllBytes(wav).SequenceEqual(edited) && !File.Exists(flac), "Modified WAV was replaced.");
        await Fails<IOException>(() => jobs.PrepareAsync(library, session.Id, "tiny",
            new HashSet<Guid> { session.Tracks[0].Id }, false, false, false, Ignore, ct));
        var interrupted = library.Session(session.Id)!;
        Check(interrupted.Model.Length == 0 && interrupted.Phrases.Count == 0 && interrupted.Pending?.Model == "tiny" &&
            File.ReadAllBytes(wav).SequenceEqual(edited), "Recognition accepted a replaced source without conversion.");
        File.WriteAllBytes(wav, source);
        File.WriteAllText(flac, "unrelated");
        await Fails<IOException>(() => Convert(Ignore, ct));
        Check(File.ReadAllText(flac) == "unrelated" && File.ReadAllBytes(wav).SequenceEqual(source),
            "An unrelated destination was replaced.");
        File.Delete(flac);

        bool changed = false;
        var edit = new InlineProgress<double>(p =>
        {
            if (changed || p < .35) return;
            changed = true;
            library.Update(session.Id, s => { s.Notes = "Сохранить"; s.Bookmarks.Add(new() { Time = .2, Title = "Метка" }); });
        });
        await Convert(edit, ct);
        library.Load();
        var result = library.Session(session.Id)!;
        Check(result.Pending == null && result.Notes == "Сохранить" && result.Bookmarks.Single().Time == .2 &&
            result.Duration == Duration && result.FolderId == session.FolderId, "Concurrent edits disappeared.");
        for (int i = 0; i < 2; i++)
        {
            var track = result.Tracks[i];
            string file = MediaTools.TrackPath(directory, track);
            Check(Path.GetExtension(file) == ".flac" && track.Sha256 == Digest(file) &&
                track.Bytes == new FileInfo(file).Length && !File.Exists(Path.ChangeExtension(file, ".wav")) &&
                (await Read(media.DecodeAsync(file, ct: ct))).SequenceEqual(channels[i]), "Lossless retry changed audio.");
        }
    }

    private static async Task ReplacedStereo(AudioJobs jobs, RecordingLibrary library, string work, string input,
        CancellationToken ct)
    {
        string path = Path.Combine(work, "split.wav");
        var source = File.ReadAllBytes(input);
        File.WriteAllBytes(path, source);
        bool attempted = false;
        int previous = library.Sessions.Count;
        var replace = new InlineProgress<double>(p =>
        {
            if (attempted || Math.Abs(p - .45) > 1e-6) return;
            attempted = true;
            // Windows can deny the write while the source is held open.
            // Other platforms must detect the new input before publishing.
            var changed = source.ToArray();
            changed[^2] ^= 0x7f;
            File.WriteAllBytes(path, changed);
        });
        await Fails<IOException>(() => jobs.ImportAsync(library, path, null, true, replace, ct));
        library.Load();
        if (OperatingSystem.IsWindows())
            Check(File.ReadAllBytes(path).SequenceEqual(source), "Stereo input was not protected by a read lease.");
        Check(attempted && library.Sessions.Count == previous, "Stereo import published channels from different inputs.");
    }

    private static async Task ReplacedAac(MediaTools media, AudioJobs jobs, RecordingLibrary library,
        RecorderSession mono, string input, string work, CancellationToken ct)
    {
        string replacement = Path.Combine(work, "other.m4a");
        await media.EncodeAsync(media.DecodeAsync(input, channel: 1, ct: ct), replacement, RecorderQuality.Speech,
            Duration, Ignore, ct);
        string directory = library.DirectoryFor(mono.Id);
        var track = mono.Tracks.Single();
        string wav = MediaTools.TrackPath(directory, track);
        string? changed = null;
        // A different but valid AAC of the same length can pass every format
        // check. Replace it just after encoding, before the manifest commit.
        var swap = new InlineProgress<double>(p =>
        {
            if (changed != null || Math.Abs(p - .7) > 1e-6) return;
            changed = Directory.EnumerateFiles(directory, "fari-*.m4a").Single();
            File.Copy(replacement, changed, true);
        });
        await Fails<IOException>(() => jobs.PrepareAsync(library, mono.Id, null, null, false, false, true, swap, ct));
        Check(changed != null && File.Exists(changed) && Digest(changed) == Digest(replacement) &&
            library.Session(mono.Id)!.Tracks.Single().File == track.File && Digest(wav) == track.Sha256 &&
            !File.Exists(Path.ChangeExtension(wav, ".m4a")), "Substituted AAC committed or unrelated audio deleted.");
        File.Delete(changed!);
    }

    private static void InterruptedImport(string work, RecorderSession imported, string source)
    {
        var item = imported.DeepCopy() with { Finished = false, FolderId = null };
        string root = Path.Combine(work, "ImportRecovery");
        string destination;
        void Copy(RecorderTrack t) => File.Copy(Path.Combine(source, t.File), Path.Combine(destination, t.File));
        using (var owner = new RecordingLibrary(root))
        {
            destination = owner.Create(item);
            Copy(item.Tracks[0]);
            // The first verified FFmpeg WAV arrived before the final Save.
        }
        using (var first = new RecordingLibrary(root))
        {
            first.Load();
            var row = first.Session(item.Id)!;
            Check(row.Interrupted && row.Finished && row.Duration == imported.Duration &&
                row.Tracks[0].Issue == null && row.Tracks[1].Issue != null, "interrupted import became unplayable");
        }
        Copy(item.Tracks[1]);
        using var second = new RecordingLibrary(root);
        second.Load();
        var result = second.Session(item.Id)!;
        Check(result.Duration == imported.Duration && result.Events.Count == 1 &&
            result.Tracks.All(t => t.Issue == null && t.Duration == imported.Duration &&
                t.Sha256 == Digest(Path.Combine(destination, t.File))), "returning import was modified or lost");
    }

    private static async Task EmptyRetry(AudioJobs jobs, RecordingLibrary library, CancellationToken ct)
    {
        var source = RecorderSource.Mic();
        var track = new RecorderTrack { Source = source, File = source.Filename, Duration = 1 };
        var session = new RecorderSession { Title = "Проверка повтора", Duration = 1, Tracks = [track],
            Quality = RecorderQuality.Wav, Model = "giga",
            Phrases = [new RecorderPhrase { SourceId = track.Id, End = .8, Text = "Прежняя фраза", Speaker = 2 }] };
        string directory = library.Create(session);
        string wave = Path.Combine(directory, track.File);
        using (var wav = new RecordingWav(wave)) wav.Resize(Rate);
        track.Bytes = new FileInfo(wave).Length;
        track.Sha256 = Digest(wave);
        session.Finished = true;
        library.Save(session);
        library.Release(session.Id);
        string text = Path.Combine(directory, "transcript.txt"), json = Path.Combine(directory, "transcript.json");
        string original = Digest(text), timing = Digest(json);
        await Fails<InvalidDataException>(() => jobs.PrepareAsync(library, session.Id, "tiny",
            new HashSet<Guid> { track.Id }, true, false, false, Ignore, ct));
        using var restart = new RecordingLibrary(library.Root);
        restart.Load();
        var saved = restart.Session(session.Id)!;
        Check(saved.Model == session.Model && saved.Pending?.Model == "tiny" && saved.Title == session.Title &&
            saved.Phrases.SequenceEqual(session.Phrases) && original == Digest(text) && timing == Digest(json) &&
            Digest(wave) == track.Sha256, "empty recognition erased a previous transcript, timestamps or source audio");
    }

    private static async Task Recognize(AudioJobs jobs, RecordingLibrary library, string fixture, CancellationToken ct)
    {
        var session = await jobs.ImportAsync(library, fixture, null, false, Ignore, ct);
        Guid source = session.Tracks.Single().Id;
        library.Update(session.Id, s => s.Quality = RecorderQuality.Lossless);
        await jobs.PrepareAsync(library, session.Id, "tiny", new HashSet<Guid> { source }, true, false, true, Ignore, ct);
        library.Load();
        var result = library.Session(session.Id)!;
        Check(result.Phrases.Count > 0 && result.Model == "tiny" && result.Pending == null &&
            result.Title == session.Title && result.Phrases.All(p => p.SourceId == source && p.Start >= 0 &&
                p.End >= p.Start && p.End <= result.Duration + .02 && !string.IsNullOrWhiteSpace(p.Text)),
            "No timed transcript after FLAC preparation, or user title changed.");
    }

    private sealed class Sink : IAudioPlatform
    {
        public readonly List<float> Samples = [];
        public int Opened, Disposed;
        public Task<AudioDevices> DevicesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IAsyncDisposable> StartInputAsync(RecorderSource source, Action<AudioPacket> receive,
            Action<string> failed, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IAudioOutput> StartOutputAsync(string uid, Action<string> failed, CancellationToken ct = default)
        {
            Check(uid.Length == 0 && Opened == Disposed, "Preview streams overlap or use an unexpected endpoint.");
            Opened++;
            return Task.FromResult<IAudioOutput>(new Output(this));
        }
        private sealed class Output(Sink sink) : IAudioOutput
        {
            public void Write(ReadOnlySpan<float> samples) => sink.Samples.AddRange(samples);
            public ValueTask DisposeAsync() { sink.Disposed++; return ValueTask.CompletedTask; }
        }
    }

    private static async Task Player(MediaTools media, string directory, RecorderTrack? track, float[] samples,
        CancellationToken ct)
    {
        var sink = new Sink();
        var unavailable = RecorderSource.App("missing", "Недоступная дорожка");
        var missing = new RecorderTrack { Source = unavailable, File = unavailable.Filename, Duration = Duration };
        List<string> warnings = [];
        await using var player = new AudioPlayer(sink, media) { Warning = warnings.Add };
        async Task End()
        {
            while (player.Playing) await Task.Delay(10, ct);
        }
        player.Play(directory, [missing], AudioVersion.Original, 0);
        await End();
        Check(sink.Opened == 0 && warnings.Count == 1, "Missing track was played or failed silently.");
        if (track == null) return;
        player.Play(directory, [track, missing], AudioVersion.Original, 1);
        await End();
        Check(warnings.Count == 2 && warnings[1].Contains(unavailable.Name) && sink.Samples.SequenceEqual(samples[Rate..]) &&
            player.Position == 0 && sink.Opened == 1 && sink.Disposed == 1, "Player did not skip a missing track cleanly.");
        player.PlayFile(MediaTools.TrackPath(directory, track), 0);
        player.Seek(.5);
        Check(!player.Playing && player.Position == .5, "Seek failed to cancel active playback.");
    }
}
