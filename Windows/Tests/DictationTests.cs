using System.Runtime.InteropServices;

namespace Fari.Tests;

public static class DictationTests
{
    // Inject PCM directly into the production callbacks. No audio devices,
    // microphone permission, clipboard, keyboard hook or user history.
    private sealed class Platform : IAudioPlatform, IAsyncDisposable
    {
        public readonly TaskCompletionSource Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WaitForCancellation, Denied;
        public int Closed;
        private Action<AudioPacket>? deliver;
        private Action<string>? lost;
        private double time;
        public async Task<IAsyncDisposable> StartInputAsync(RecorderSource input, Action<AudioPacket> receive,
            Action<string> failed, CancellationToken ct = default)
        {
            deliver = receive;
            lost = failed;
            Opened.TrySetResult();
            if (WaitForCancellation) await Task.Delay(Timeout.Infinite, ct);
            if (Denied) throw new IOException("Нет доступа к микрофону");
            return this;
        }
        public Task<AudioDevices> DevicesAsync(CancellationToken ct = default) => Task.FromResult(AudioDevices.Empty);
        public Task<IAudioOutput> StartOutputAsync(string uid, Action<string> failed, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public void Send(float[] samples)
        {
            deliver!(new(time, samples));
            time += samples.Length / (double)AudioClock.Rate;
        }
        public void Disconnect() => lost!("Устройство отключено");
        public void At(double stamp, int count, float value) => deliver!(new(stamp, Enumerable.Repeat(value, count).ToArray()));
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Closed);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Multiple : IAudioPlatform
    {
        internal readonly Dictionary<string, Platform> Inputs = [];
        internal readonly List<RecorderSourceKind> Requested = [];
        internal string? Blocked;
        public Task<IAsyncDisposable> StartInputAsync(RecorderSource input, Action<AudioPacket> receive,
            Action<string> failed, CancellationToken ct = default)
        {
            string key = input.Uid ?? "system";
            Requested.Add(input.Kind);
            var source = new Platform { Denied = key == Blocked };
            Inputs.Add(key, source);
            return source.StartInputAsync(input, receive, failed, ct);
        }
        public Task<AudioDevices> DevicesAsync(CancellationToken ct = default) => Task.FromResult(AudioDevices.Empty);
        public Task<IAudioOutput> StartOutputAsync(string uid, Action<string> failed, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException("Dictation test failed. " + reason);
    }

    private static async Task Until(Func<bool> done)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!done()) await Task.Delay(10, limit.Token);
    }

    private static short[] Read(DictationResult result, string work)
    {
        Check(result.Path != null && File.Exists(result.Path), "Missing WAV.");
        string file = result.Path!;
        Check(Path.GetDirectoryName(file) == Path.Combine(work, "Dictations") &&
              Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out _), "Archive path.");
        var data = File.ReadAllBytes(file);
        int frames = (data.Length - RecordingWav.HeaderBytes) / 2;
        Check(data.AsSpan(0, RecordingWav.HeaderBytes).SequenceEqual(RecordingWav.Header(frames)), "Stale WAV lengths.");
        return MemoryMarshal.Cast<byte, short>(data.AsSpan(RecordingWav.HeaderBytes)).ToArray();
    }

    public static async Task Run()
    {
        string work = Directory.CreateTempSubdirectory("Fari-Dictation-").FullName;
        try
        {
            using var missing = new SpeechService(Path.Combine(work, "no-engine"), Path.Combine(work, "no-models"));
            string folder = Directory.CreateDirectory(Path.Combine(work, "Dictations")).FullName;
            string existing = Path.Combine(folder, $"{Guid.NewGuid():D}.wav");
            File.WriteAllText(existing, "проверка");
            await ShortPress(work, missing);
            await Failure(work, missing);
            await Overload(work, missing);
            await Applications(work, missing);
            await GainAndPrivacy(work, missing);
            await RealSpeech(work);
            Check(File.ReadAllText(existing) == "проверка", "Existing recording changed.");
            Console.WriteLine("PASS dictation short press, startup denial, disconnect, ASR error, overload, cancellation, WAV integrity.");
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static async Task Applications(string work, SpeechService missing)
    {
        RecorderSource first = RecorderSource.App("first", "Звонок"), second = RecorderSource.App("second", "Музыка");
        var devices = new Multiple();
        await using var mix = new Dictation(devices, missing, work);
        await mix.StartAsync([first, second, RecorderSource.App("mute", "Пауза")], "tiny");
        // Reverse callback order. The third application never starts playing.
        devices.Inputs["first"].At(10.02, 1920, .25f);
        devices.Inputs["second"].At(10, 2880, .5f);
        devices.Inputs["second"].At(10.06, 960, .8f);
        devices.Inputs["first"].At(10.06, 960, .8f);
        devices.Inputs["second"].At(10.2, 960, -.125f);
        await Until(() => mix.Elapsed >= .22);
        var pcm = Read(await mix.StopAsync(), work);
        Check(pcm.Length == 10560 && pcm[0] == 16384 && pcm[959] == 16384 && pcm[960] == 24576 &&
              pcm[2879] == 24576 && pcm[2880] is > 29000 and < 32767 && pcm[4000] == 0 && pcm[9600] == -4096,
              "Concurrent input alignment, limiter or silence.");
        Check(devices.Requested.All(k => k == RecorderSourceKind.Application) &&
            devices.Inputs.Values.All(source => source.Closed == 1), "Unexpected fallback or lingering inputs.");

        foreach (var source in new[] { first, RecorderSource.System })
        {
            var one = new Multiple();
            await using var single = new Dictation(one, missing, work);
            await single.StartAsync(source, "tiny");
            var capture = one.Inputs.Values.Single();
            capture.At(0, 960, .25f);
            capture.At(1, 960, -.25f);
            var samples = Read(await single.StopAsync(), work);
            Check(one.Requested.Single() == source.Kind && samples.Length == 48960 &&
                  samples[1000] == 0 && samples[48000] == -8192, "Single app/system capture or sparse gap.");
        }

        var failed = new Multiple { Blocked = "second" };
        await using var rejected = new Dictation(failed, missing, work);
        try { await rejected.StartAsync([first, second], "tiny"); throw new InvalidOperationException("Fallback after refused app."); }
        catch (IOException) { }
        var result = await rejected.StopAsync();
        Check(result.Path == null && result.Error != null && failed.Inputs["first"].Closed == 1 &&
              failed.Requested.SequenceEqual([RecorderSourceKind.Application, RecorderSourceKind.Application]),
              "Failed application broadened the capture or leaked an input.");
        var invalid = new Multiple();
        await using var unsupported = new Dictation(invalid, missing, work);
        bool refused = false;
        try { await unsupported.StartAsync([first, RecorderSource.System], "tiny"); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused && invalid.Requested.Count == 0, "Invalid system/app combination opened a device.");
        Console.WriteLine("PASS dictation process-only taps, silent app, timestamp alignment, limiter, refused tap and system capture.");
    }

    private static async Task GainAndPrivacy(string work, SpeechService missing)
    {
        foreach (double gain in new[] { 0d, .5, 2 })
        {
            var input = new Platform();
            await using var take = new Dictation(input, missing, work) { Gain = gain };
            await take.StartAsync(RecorderSource.Mic(), "tiny");
            float[] pulse = [.25f, -.25f, 1, -1, float.NaN];
            input.Send(pulse); input.Send(pulse);
            var output = Read(await take.StopAsync(), work);
            Check(output.Length == 10 && output[0] == gain * 8192 && output[1] == -gain * 8192 &&
                  output[2] == -output[3] && output[4] == 0 && output.AsSpan(0, 5).SequenceEqual(output.AsSpan(5)) &&
                  (gain == 2 ? output[2] is > 31000 and < 32767 : output[2] == gain * 32768),
                "Gain, mute or soft limiting failed.");
        }

        var devices = new Multiple();
        await using (var mix = new Dictation(devices, missing, work) { Gain = .5 })
        {
            await mix.StartAsync([RecorderSource.App("a", "Первое"), RecorderSource.App("b", "Второе")], "tiny");
            devices.Inputs["a"].At(0, 960, .75f);
            devices.Inputs["b"].At(0, 960, .75f);
            Check(Read(await mix.StopAsync(), work).All(x => x == 24576), "Gain applied after clipping a mix.");
        }

        string isolated = Directory.CreateDirectory(Path.Combine(work, "text-only")).FullName;
        string folder = Path.Combine(isolated, "PrivateAudio");
        foreach (string outcome in new[] { "denied", "disconnected", "cancelled", "missing" })
        {
            var input = new Platform { Denied = outcome == "denied" };
            await using var take = new Dictation(input, missing, isolated) { TextOnly = true, Gain = .5 };
            try { await take.StartAsync(RecorderSource.Mic(), "tiny"); }
            catch (IOException) when (input.Denied) { }
            if (!input.Denied)
            {
                input.Send(Enumerable.Repeat(.5f, 48000).ToArray());
                await Until(() => take.Elapsed >= 1);
                Check(!Directory.Exists(Path.Combine(isolated, "Dictations")), "Private capture created an archive.");
                foreach (string path in Directory.GetFiles(folder))
                {
                    Check(Path.GetExtension(path) == ".tmp", "Private capture created a WAV.");
                    try { using var other = File.OpenRead(path); throw new InvalidOperationException("Readable private store."); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                if (outcome == "disconnected") input.Disconnect();
            }
            var result = await take.StopAsync(new CancellationToken(outcome == "cancelled"));
            Check(result is { Path: null, Text: "", Error: not null } &&
                  Directory.GetFiles(isolated, "*", SearchOption.AllDirectories).Length == 0,
                $"Text-only cleanup after {outcome}.");
        }

        // Cross encrypted block boundaries and leave an unaligned silence gap.
        using (var audio = new PrivateSpeechBuffer(folder))
        {
            short[] samples = Enumerable.Range(0, 49157).Select(i => (short)(i % 32768)).ToArray();
            audio.Write(samples.AsSpan(0, 16001), 0);
            audio.Write(samples.AsSpan(24009), 24009);
            Array.Clear(samples, 16001, 24009 - 16001);
            audio.PrepareRead();
            var bytes = new byte[samples.Length * 2];
            audio.ReadExactly(bytes.AsSpan(0, 123));
            audio.ReadExactly(bytes.AsSpan(123));
            Check(audio.Frames == samples.Length && MemoryMarshal.Cast<byte, short>(bytes).SequenceEqual(samples),
                "Encrypted PCM roundtrip, ordering or silence.");
        }
        Check(Directory.GetFiles(folder).Length == 0, "Text-only store survived disposal.");
        if (Environment.GetEnvironmentVariable("FARI_TEST_LONG_DICTATION") == "1")
            LongPrivateBuffer(folder);
        Console.WriteLine("PASS dictation gain, soft limit, encrypted PCM, text-only denial, disconnect, cancellation and ASR failure.");
    }

    private static void LongPrivateBuffer(string folder)
    {
        short[] second = Enumerable.Range(0, AudioClock.Rate).Select(i => (short)(i % 32767)).ToArray();
        var restored = new byte[second.Length * 2];
        long before = GC.GetAllocatedBytesForCurrentThread();
        using (var audio = new PrivateSpeechBuffer(folder))
        {
            for (int i = 0; i < 3600; i++) audio.Write(second, i * (long)AudioClock.Rate);
            Check(audio.Frames == 3600L * AudioClock.Rate, "One-hour frame count.");
            audio.PrepareRead();
            for (int i = 0; i < 3600; i++)
            {
                audio.ReadExactly(restored);
                Check(MemoryMarshal.Cast<byte, short>(restored).SequenceEqual(second), "One-hour PCM mismatch.");
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated < 8 * 1024 * 1024 && Directory.GetFiles(folder).Length == 0,
            "One-hour buffer allocations or cleanup.");
        Console.WriteLine($"PASS 3600 s text-only buffer roundtrip, {allocated} managed bytes allocated.");
    }

    private static async Task ShortPress(string work, SpeechService speech)
    {
        var hardware = new Platform { WaitForCancellation = true };
        await using var take = new Dictation(hardware, speech, work);
        var opening = take.StartAsync(RecorderSource.Mic(), "tiny");
        await hardware.Opened.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var release = take.StopAsync();
        Check(ReferenceEquals(release, take.StopAsync()), "Non-idempotent stop.");
        var empty = await release.WaitAsync(TimeSpan.FromSeconds(5));
        await opening;
        Check(empty is { Path: null, Text: "", Error: null } &&
            Directory.GetFiles(Path.Combine(work, "Dictations")).Length == 1, "Empty file after key release.");

        var denied = new Platform { Denied = true };
        await using var rejected = new Dictation(denied, speech, work);
        try { await rejected.StartAsync(RecorderSource.Mic(), "tiny"); throw new InvalidOperationException("Denial ignored."); }
        catch (IOException) { }
        Check(await rejected.StopAsync() is { Path: null, Error: not null }, "Startup error hidden.");
    }

    private static async Task Failure(string work, SpeechService missing)
    {
        var hw = new Platform();
        await using var take = new Dictation(hw, missing, work);
        int faults = 0;
        take.Faulted += _ => Interlocked.Increment(ref faults);
        await take.StartAsync(RecorderSource.Mic(), "tiny");
        var packet = Enumerable.Repeat(0.25f, 960).ToArray();
        for (int i = 0; i < 53; ++i) hw.Send(packet);
        await Until(() => take.Elapsed >= 1);
        Check(hw.Closed == 0 && faults == 0, "Recognizer failure stopped live capture.");
        hw.Send([float.NaN, -2f, 2f, -.5f]);
        var failure = await take.StopAsync();
        var pcm = Read(failure, work);
        Check(failure.Error != null && failure.Text.Length == 0 && hw.Closed == 1 && faults == 0, "Recognizer failure handling.");
        Check(pcm.Length == 53 * 960 + 4 && pcm[0] == 8192 &&
            pcm.AsSpan(pcm.Length - 4).SequenceEqual(new short[] { 0, -32768, 32767, -16384 }), "Lost audio or broken clipping.");
        hw.Send(packet); hw.Disconnect();
        Check(faults == 0 && Read(failure, work).Length == pcm.Length, "Late callback modified a closed take.");

        var lost = new Platform();
        await using var disconnected = new Dictation(lost, missing, work);
        var notification = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        disconnected.Faulted += error => { Interlocked.Increment(ref faults); notification.TrySetResult(error); };
        await disconnected.StartAsync(RecorderSource.Mic(), "tiny");
        lost.Send(packet); lost.Disconnect(); lost.Disconnect(); lost.Send(packet);
        string error = await notification.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await Until(() => Volatile.Read(ref lost.Closed) == 1);
        var result = await disconnected.StopAsync();
        Check(faults == 1 && result.Error == error && Read(result, work).Length == 960, "Disconnect lost audio or was reported twice.");

        var cancelled = new Platform();
        await using var stop = new Dictation(cancelled, missing, work);
        if (TranscriptModels.TinyOnly)
        {
            try { await stop.StartAsync(RecorderSource.Mic(), "giga"); }
            catch (InvalidOperationException ex) when (ex.Message == TranscriptModels.TinyOnlyMessage) { }
            Check(!cancelled.Opened.Task.IsCompleted, "x86 opened a microphone for an unsupported model");
        }
        await stop.StartAsync(RecorderSource.Mic(), TranscriptModels.TinyOnly ? "tiny" : "giga");
        cancelled.Send(packet);
        var answer = await stop.StopAsync(new CancellationToken(canceled: true));
        Check(answer.Error != null && Read(answer, work).Length == 960, "Cancellation interrupted WAV finalization.");
    }

    private static async Task Overload(string work, SpeechService speech)
    {
        var platform = new Platform();
        await using var take = new Dictation(platform, speech, work);
        var overloaded = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        take.Faulted += reason => overloaded.TrySetResult(reason);
        await take.StartAsync(RecorderSource.Mic(), "tiny");
        // Reuse a single immutable packet to outpace disk, codec and fsync.
        var block = Enumerable.Repeat(.125f, 4800).ToArray();
        for (int i = 0; i < 10000 && !overloaded.Task.IsCompleted; i++) platform.Send(block);
        string warning = await overloaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var result = await take.StopAsync();
        var pcm = Read(result, work);
        Check(result.Error == warning && warning.Contains("успевает") && pcm.Length > 0 &&
              pcm.Length % 4800 == 0 && pcm.All(s => s == 4096), "Overflow did not preserve the accepted prefix.");
    }

    private static async Task RealSpeech(string work)
    {
        string? configured = Environment.GetEnvironmentVariable("FARI_SPEECH_DIR");
        var root = Path.GetFullPath(configured ?? AppContext.BaseDirectory);
        string? extra = TranscriptModels.TinyOnly ? null : Environment.GetEnvironmentVariable("FARI_SPEECH_GIGA_MODELS");
        using var speech = new SpeechService(root, extra ?? Path.Combine(work, "models"));
        if (configured == null && !speech.AvailableModels.Contains("tiny")) return;
        string? fixture = Environment.GetEnvironmentVariable("FARI_SPEECH_WAV");
        if (string.IsNullOrEmpty(fixture) && OperatingSystem.IsWindows()) fixture = await SpeechTests.Synthesize(work);
        if (string.IsNullOrEmpty(fixture)) return;
        using var wave = new SpeechWave(fixture);
        float[] buffer = new float[SpeechWave.Block];
        var pcm = new List<float>();
        int n;
        while ((n = wave.Read(buffer)) > 0)
            for (int i = 0; i < n; i++) { pcm.Add(buffer[i]); pcm.Add(buffer[i]); pcm.Add(buffer[i]); }
        foreach (var model in string.IsNullOrEmpty(extra) ? new[] { "tiny" } : new[] { "tiny", "giga" })
        {
            var hardware = new Platform();
            await using var take = new Dictation(hardware, speech, work);
            await take.StartAsync(RecorderSource.Mic(), model);
            foreach (var block in pcm.Chunk(960)) hardware.Send(block);
            await Until(() => take.Preview.Length != 0);
            var result = await take.StopAsync().WaitAsync(TimeSpan.FromMinutes(2));
            Check(result.Error == null && result.Text.Length > 4 && take.Preview == result.Text, result.Error ?? "Empty result.");
            Check(Read(result, work).Length == pcm.Count && hardware.Closed == 1, "Mismatch between original and live capture.");
            string isolated = Path.Combine(work, "text-only");
            var hidden = new Platform();
            await using var transient = new Dictation(hidden, speech, isolated) { TextOnly = true };
            await transient.StartAsync(RecorderSource.Mic(), model);
            foreach (var block in pcm.Chunk(960)) hidden.Send(block);
            var text = await transient.StopAsync().WaitAsync(TimeSpan.FromMinutes(2));
            Check(text.Path == null && text.Error == null && text.Text == result.Text &&
                  Directory.GetFiles(isolated, "*", SearchOption.AllDirectories).Length == 0,
                "Text-only output differs or left audio. " + text.Error);
            Console.WriteLine($"PASS dictation live TinyASR preview, final {model}, exact WAV sample count and text-only equivalence.");
        }
        var silent = new Platform();
        await using var muted = new Dictation(silent, speech, work) { Gain = 0, TextOnly = true };
        await muted.StartAsync(RecorderSource.Mic(), "tiny");
        foreach (var block in pcm.Chunk(960)) silent.Send(block);
        var none = await muted.StopAsync().WaitAsync(TimeSpan.FromMinutes(2));
        Check(none is { Path: null, Text: "", Error: not null } && muted.Preview.Length == 0, "Muted sound reached ASR.");
    }
}
