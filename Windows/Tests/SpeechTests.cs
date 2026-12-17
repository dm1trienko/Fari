using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fari.Tests;

public static class SpeechTests
{
    private sealed class CaptureProgress<T>(Action<T> onValue) : IProgress<T>
    {
        public void Report(T value) => onValue(value);
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException("Speech test failed. " + reason);
    }

    private static async Task Fails<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    public static async Task Run()
    {
        string work = Directory.CreateTempSubdirectory("Fari-Speech-").FullName;
        try
        {
            TestManaged(work);
            TestLanguages(work);
            SpeechBoundaryTests.Run();
            TestLostEnding();
            await TestDownload(work);
            string? configured = Environment.GetEnvironmentVariable("FARI_SPEECH_DIR");
            string root = Path.GetFullPath(configured ?? AppContext.BaseDirectory);
            string folder = Path.Combine(work, "isolated-models");
            using var speech = new SpeechService(root, folder);
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            await Fails<OperationCanceledException>(() => speech.RecognizeAsync("absent", Guid.Empty, ct: stopped.Token));
            await Fails<OperationCanceledException>(() => speech.InstallModelAsync("giga", ct: stopped.Token));
            Check(TranscriptModels.TinyOnly == (IntPtr.Size == 4), "Model policy must follow the process on WOW64.");
            if (TranscriptModels.TinyOnly)
            {
                Check(TranscriptModels.Supported.SequenceEqual(["tiny"]) && speech.AvailableModels.All(m => m == "tiny"),
                    "Unexpected 32-bit model catalog.");
                foreach (string model in new[] { "giga", "gigaMultilingual" })
                {
                    await Fails<InvalidOperationException>(() => speech.RecognizeAsync("absent", Guid.Empty, model));
                    await Fails<InvalidOperationException>(() => speech.InstallModelAsync(model));
                    await Fails<InvalidOperationException>(() => speech.RemoveModelAsync(model));
                }
                Check(!Directory.Exists(folder), "Blocked operations touched shared model storage.");
            }
            if (configured == null && !speech.AvailableModels.Contains("tiny"))
            {
                Console.WriteLine("PASS managed speech. Native integration needs FARI_SPEECH_DIR.");
                return;
            }
            Check(speech.AvailableModels.SequenceEqual(["tiny"]), "Missing bundled engine or leaked optional models.");
            string silence = Path.Combine(work, "тишина.wav");
            WriteWave(silence, 48000, new float[48000]);
            Check((await speech.RecognizeAsync(silence, Guid.NewGuid())).Count == 0, "Silence produced text.");
            await Fails<InvalidOperationException>(() => speech.RecognizeAsync(silence, Guid.Empty, "giga"));
            await Fails<ArgumentOutOfRangeException>(() => speech.RecognizeAsync(silence, Guid.Empty, "../"));
            await Fails<InvalidOperationException>(() => speech.RemoveModelAsync("tiny"));
            Check(!Directory.Exists(folder), "An offline read unexpectedly created model storage.");
            if (!TranscriptModels.TinyOnly) await TestModelRemoval(root, folder);
            string? fixture = Environment.GetEnvironmentVariable("FARI_SPEECH_WAV");
            if (string.IsNullOrEmpty(fixture) && OperatingSystem.IsWindows()) fixture = await Synthesize(work);
            if (!string.IsNullOrEmpty(fixture)) await RealSpeech(speech, root, fixture, work);
            else Console.WriteLine("Native silent track passed. Set FARI_SPEECH_WAV for the voiced integration test.");
            string? cache = Environment.GetEnvironmentVariable("FARI_SPEECH_RUNTIME_CACHE");
            if (!TranscriptModels.TinyOnly && !string.IsNullOrEmpty(cache)) await TestArchives(root, cache, work);
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static void TestLostEnding()
    {
        static JsonElement Words(string sentence, double origin) => JsonSerializer.SerializeToElement(
            sentence.Split(' ').Select((text, i) => new { text, start = origin + .4 * i, end = origin + .4 * (i + 1) }));
        static JsonElement Events(params object[] items) => JsonSerializer.SerializeToElement(items);
        static JsonElement? Unexpected(float[] _, string __) => throw new InvalidOperationException("Spurious EOF retry.");
        foreach (bool russian in new[] { true, false })
        {
            string from = russian ? "ru" : "en", to = russian ? "en" : "ru";
            string first = russian ? "Встреча уже закончилась." : "The meeting ended.";
            string next = russian ? "Мы идем домой пешком." : "We walk home together.";
            string start = russian ? "мы идем" : "we walk";
            var anchor = Words(first, .2);
            var tail = Words(start + (russian ? " дом" : " ho"), 1.8);
            var change = new { type = "language", lang = to };
            var commit = new { type = "commit", words = anchor };
            var empty = new { type = "partial", open = Array.Empty<int>(), tail = Array.Empty<int>() };
            var loss = Events(change, commit, empty);
            var audio = Enumerable.Range(0, 60800).Select(x => x / 60800f).ToArray();
            TinyBoundary Make(bool stable = true)
            {
                var b = new TinyBoundary(from);
                b.Remember(audio);
                if (stable) b.Partial(anchor, Words(start, 1.8));
                b.Partial(anchor, tail);
                return b;
            }
            var boundary = Make();
            float[]? retry = null;
            var recovered = boundary.ConfirmEnding(loss, (pcm, language) =>
            {
                Check(language == from && pcm.AsSpan().SequenceEqual(audio.AsSpan(25600)), "Wrong ending audio or language.");
                retry = pcm;
                return Words(next, .2);
            });
            Check(retry != null && retry.All(x => x == 0), "Ending audio retained.");
            var builder = new StringBuilder();
            if (recovered is { } final) SpeechTimeline.AppendText(builder, final);
            Check(builder.ToString() == next && Math.Abs(recovered!.Value[0].GetProperty("start").GetDouble() - 1.8) < .001,
                "Unfinished preview promoted or ending retimed.");
            Check(boundary.ConfirmEnding(loss, Unexpected) == null, "Duplicate ending.");
            Check(Make(false).ConfirmEnding(loss, Unexpected) == null, "Unstable ending.");
            Check(Make().ConfirmEnding(Events(commit, empty), Unexpected) == null, "No actual language switch.");
            Check(Make().ConfirmEnding(Events(change, new { type = "language", lang = from }, commit), Unexpected) == null,
                "Transient switch.");
            Check(Make().ConfirmEnding(Events(change, commit, new { type = "commit", words = Words(next, 1.8) }), Unexpected)
                == null, "Complete result decoded again.");
            Check(Make().ConfirmEnding(Events(change, new { type = "commit", words = Words(next, .2) }), Unexpected)
                == null, "A final correction was undone.");
            Check(Make().ConfirmEnding(Events(change, new { type = "commit", words = Words(first, .6) }), Unexpected)
                == null, "Retimed commit extended.");
            Check(Make().ConfirmEnding(Events(change, commit, new { type = "partial", open = anchor, tail }), Unexpected)
                == null, "Pending revision extended.");
            Check(Make().ConfirmEnding(loss, (_, _) => null) == null, "Failed verification promoted.");
            Check(Make().ConfirmEnding(loss, (_, _) => Words(first, .2)) == null, "Mismatched final inserted.");
            Check(Make().ConfirmEnding(loss, (_, _) => Words(next, .5)) == null, "Misaligned ending inserted.");
            var stale = Make();
            stale.Remember(new float[16000]);
            Check(stale.ConfirmEnding(loss, Unexpected) == null, "Unbounded retry or stale preview.");
        }
        Console.WriteLine("PASS bilingual EOF switch, final-only recovery, bounded audio, revisions and duplicate suppression.");
    }

    private static void TestLanguages(string work)
    {
        var saved = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            foreach (string culture in new[] { "ru-RU", "en-US", "uk-UA" })
            {
                System.Globalization.CultureInfo.CurrentUICulture = new(culture);
                using var service = new SpeechService(work, work);
                Check(service.Language == (culture == "ru-RU" ? "ru,en" : "auto"), "Unexpected language default.");
                foreach (string mode in new[] { "auto", "ru", "en", "uk", "ru,en" })
                {
                    service.Language = mode;
                    Check(service.Language == mode, "Language setting not retained.");
                }
                try { service.Language = "unknown"; throw new InvalidOperationException("Unsupported language was accepted."); }
                catch (ArgumentException) { }
            }
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = saved; }
    }

    private static void TestManaged(string work)
    {
        var source = Guid.NewGuid();
        var timeline = new SpeechTimeline(source, 10, 0.2);
        using var words = JsonDocument.Parse("""
            [{"text":"Встреча","start":0.1,"end":0.9},{"text":",","start":0.9,"end":0.9,"join":true},
             {"text":"проект","start":2.2,"end":3.0},{"text":"готов.","start":3.1,"end":10.8}]
            """);
        timeline.Append(words.RootElement);
        var items = timeline.Finish();
        Check(items.Count == 2 && items[0].Text == "Встреча," && items[0].Start == 0 && items[1].Start == 2 &&
            items[1].End == 10 && items.All(p => p.SourceId == source), "Word boundaries and offset.");
        RecorderPhrase[] title = [
            new() { Text = "Привет всем. Алло, слышно?" },
            new() { Text = "Билеты на поезд покупаем завтра." },
            new() { Text = "Ну, спасибо." }
        ];
        Check(SpeechService.SuggestTitle(title) == "Билеты на поезд покупаем завтра", "Topic selection.");
        Check(SpeechService.SuggestTitle([]) == null, "Title without speech.");
        float[] tone = Enumerable.Range(0, 48005).Select(i => (float)Math.Sin(2 * Math.PI * 12000 * i / 48000)).ToArray();
        var one = Convert(tone, tone.Length);
        var split = Convert(tone, 317);
        Check(one.Length == 16002 && split.SequenceEqual(one) && split[100..^100].All(s => Math.Abs(s) < .005f),
            "Filter history, frame count and stopband.");
        string file = Path.Combine(work, "stereo.wav");
        WriteWave(file, 16000, [0.125f, -0.5f, 0.75f], channels: 2);
        using (var wave = new SpeechWave(file))
        {
            var samples = new float[SpeechWave.Block];
            Check(wave.Read(samples) == 3 && samples[1] == -.5f && wave.Read(samples) == 0, "Stereo WAV.");
        }
        var contents = File.ReadAllBytes(file);
        // FFmpeg uses RF64 once the WAV container exceeds 4 GiB. Exercise
        // the same sentinel lengths on a tiny synthetic file.
        using (var writer = new BinaryWriter(File.Create(file)))
        {
            writer.Write("RF64"u8); writer.Write(uint.MaxValue); writer.Write("WAVEds64"u8); writer.Write(28);
            writer.Write((long)contents.Length + 28); writer.Write((long)contents.Length - 44);
            writer.Write(3L); writer.Write(0);
            writer.Write(contents, 12, 28); writer.Write(uint.MaxValue); writer.Write(contents, 44, contents.Length - 44);
        }
        using (var large = new SpeechWave(file))
            Check(large.Read(new float[SpeechWave.Block]) == 3, "RF64 data lengths.");
        File.WriteAllBytes(file, contents[..^1]);
        try { using var damaged = new SpeechWave(file); throw new InvalidOperationException("Truncated WAV read as valid."); }
        catch (InvalidDataException) { }
    }

    private sealed class InterruptedResponse : HttpMessageHandler
    {
        public int Attempts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (++Attempts == 1) return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent([1, 2]) });
            Check(request.Headers.Range?.Ranges.Single().From == 2, "Incorrect range after truncated response.");
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent)
                { Content = new ByteArrayContent([3, 4, 5]) };
            response.Content.Headers.ContentRange = new(2, 4, 5);
            return Task.FromResult(response);
        }
    }

    private static async Task TestDownload(string work)
    {
        var fake = new InterruptedResponse();
        using var client = new HttpClient(fake);
        string file = Path.Combine(work, "test-download");
        byte[] expected = [1, 2, 3, 4, 5];
        string sha = System.Convert.ToHexString(SHA256.HashData(expected));
        int counted = 0;
        await GigaModels.DownloadVerified(client, new Uri("https://test.invalid/model"), file, expected.Length,
            sha, delta => counted += delta, default);
        Check(counted == 5 && fake.Attempts == 2 && File.ReadAllBytes(file).SequenceEqual(expected),
            "Resume, checksum or double-counted progress.");
        using var other = new HttpClient(new InterruptedResponse());
        await Fails<InvalidDataException>(() => GigaModels.DownloadVerified(other, new Uri("https://test.invalid/model"),
            file + ".invalid", 2, sha, _ => { }, default));
    }

    private static float[] Convert(float[] input, int block)
    {
        var decimator = new SpeechDecimator();
        var output = new float[input.Length / 3 + 32];
        int n = 0;
        for (int i = 0; i < input.Length; i += block)
            n += decimator.Convert(input.AsSpan(i, Math.Min(block, input.Length - i)), output.AsSpan(n));
        n += decimator.Finish(output.AsSpan(n));
        return output[..n];
    }

    private static void WriteWave(string path, int rate, float[] samples, short channels = 1)
    {
        using var writer = new BinaryWriter(File.Create(path));
        int size = samples.Length * channels * 2;
        writer.Write("RIFF"u8); writer.Write(36 + size); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write(channels);
        writer.Write(rate); writer.Write(rate * channels * 2); writer.Write((short)(channels * 2));
        writer.Write((short)16); writer.Write("data"u8); writer.Write(size);
        foreach (float sample in samples)
            for (int channel = 0; channel < channels; channel++)
                writer.Write((short)Math.Clamp(Math.Round(sample * 32768), -32768, 32767));
    }

    private static async Task RealSpeech(SpeechService speech, string root, string fixture, string work)
    {
        var preview = new List<string>();
        var progress = new List<double>();
        var first = Guid.NewGuid();
        var original = await speech.RecognizeAsync(fixture, first, progress: new CaptureProgress<double>(progress.Add),
            partial: new CaptureProgress<string>(preview.Add));
        Check(progress.Count > 2 && progress[0] == 0 && progress[^1] == 1 && progress.SequenceEqual(progress.Order()), "Progress.");
        Check(preview.Count > 0 && preview[^1].Length > 4, "Live text missing.");
        Check(original.Count > 0 && original.All(p => p.SourceId == first && p.Start >= 0 && p.End > p.Start), "Voiced timeline.");

        using var wave = new SpeechWave(fixture);
        var mono = new List<float>();
        float[] buffer = new float[SpeechWave.Block];
        int n;
        while ((n = wave.Read(buffer)) > 0) mono.AddRange(buffer[..n]);
        string other = Path.Combine(work, "16 kHz.wav");
        WriteWave(other, 16000, mono.ToArray());
        var second = Guid.NewGuid();
        var same = await speech.RecognizeAsync(other, second);
        Check(same.Count > 0 && same.All(p => p.SourceId == second) &&
            same[0].Start < original[0].End && original[0].Start < same[0].End, "Simultaneous speech was lost.");
        Check(original[^1].End <= wave.Duration, "Timeline exceeded duration.");
        var samples = mono.SelectMany(x => new[] { x, x, x }).ToArray();
        using var stream = speech.OpenStream();
        string live = "";
        for (int i = 0; i < samples.Length; i += 701)
            live = stream.Push(samples.AsSpan(i, Math.Min(701, samples.Length - i)));
        string final = stream.Finish();
        Check(live.Length > 0 && final.Length > 4 && stream.Finish() == final, "Live replay, uneven blocks and finish.");

        using var cancel = new CancellationTokenSource();
        await Fails<OperationCanceledException>(() => speech.RecognizeAsync(fixture, first, ct: cancel.Token,
            progress: new CaptureProgress<double>(value => { if (value > 0) cancel.Cancel(); })));
        Console.WriteLine("PASS tinyASR live, file, 16/48 kHz, simultaneous sources, progress, timestamps and cancellation.");

        string? models = Environment.GetEnvironmentVariable("FARI_SPEECH_GIGA_MODELS");
        if (TranscriptModels.TinyOnly || string.IsNullOrEmpty(models)) return;
        using var extra = new SpeechService(root, models);
        foreach (string model in new[] { "giga", "gigaMultilingual" })
        {
            Check(extra.AvailableModels.Contains(model), "Incomplete GigaAM test fixture.");
            var recognized = await extra.RecognizeAsync(fixture, second, model);
            Check(recognized.Count > 0 && recognized.All(p => p.SourceId == second && p.End <= wave.Duration), "GigaAM timing.");
            Console.WriteLine($"PASS offline {model} with timestamps.");
        }
    }

    private static async Task TestModelRemoval(string root, string folder)
    {
        using var speech = new SpeechService(root, folder);
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "Speech", "giga-manifest.json")));
        string hash = System.Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, "Speech", "TinyGiga-runtime.json"))));
        string Make(string prefix, string id)
        {
            string path = Directory.CreateDirectory(Path.Combine(folder, prefix + id[..12])).FullName;
            File.WriteAllText(Path.Combine(path, ".fari-model"), id);
            return path;
        }
        string runtime = Make("runtime-", hash);
        string first = Make("model-", manifest.RootElement.GetProperty("gigaam-v4").GetProperty("revision").GetString()!);
        string second = Make("model-", manifest.RootElement.GetProperty("gigaam-multilingual-v2").GetProperty("revision").GetString()!);
        await speech.RemoveModelAsync("giga");
        Check(!Directory.Exists(first) && Directory.Exists(second) && Directory.Exists(runtime), "Shared runtime removed early.");
        File.Delete(Path.Combine(second, ".fari-model"));
        await Fails<IOException>(() => speech.RemoveModelAsync("gigaMultilingual"));
        Check(Directory.Exists(second), "Unowned folder removed.");
        Make("model-", manifest.RootElement.GetProperty("gigaam-multilingual-v2").GetProperty("revision").GetString()!);
        await speech.RemoveModelAsync("gigaMultilingual");
        Check(!Directory.Exists(second) && !Directory.Exists(runtime), "Unused runtime remains.");
    }

    private static async Task TestArchives(string root, string cache, string work)
    {
        using var packages = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "Speech", "TinyGiga-runtime.json")));
        string Verified(JsonElement asset)
        {
            string path = Path.Combine(cache, asset.GetProperty("name").GetString()!);
            using var stream = File.OpenRead(path);
            Check(System.Convert.ToHexStringLower(SHA256.HashData(stream)) == asset.GetProperty("sha256").GetString(), "Archive digest.");
            return path;
        }
        string python = Verified(packages.RootElement.GetProperty("python"));
        await using (var archive = new GZipStream(File.OpenRead(python), CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(archive, work, false);
        string site = Path.Combine(work, "python", "Lib", "site-packages");
        foreach (var asset in packages.RootElement.GetProperty("wheels").EnumerateArray())
            await GigaModels.UnpackPackage(Verified(asset), site, work, default);
        foreach (string file in new[] { "torch/lib/torch_cpu.dll", "antlr4/__init__.py", "transformers/__init__.py" })
            Check(File.Exists(Path.Combine(site, file)), "Missing Windows package.");
        Console.WriteLine("PASS verified CPython and GigaAM Windows archive extraction.");
    }

    internal static async Task<string> Synthesize(string work)
    {
        string path = Path.Combine(work, "generated.wav");
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work };
        string code = """
            $ErrorActionPreference = 'Stop'
            Add-Type -AssemblyName System.Speech
            $voice = New-Object System.Speech.Synthesis.SpeechSynthesizer
            try {
              $format = [System.Speech.AudioFormat.SpeechAudioFormatInfo]::new(48000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)
              $voice.SetOutputToWaveFile((Join-Path $PWD 'generated.wav'), $format)
              $voice.Speak('The meeting starts tomorrow morning. We bought two tickets for the train.')
            } finally { $voice.Dispose() }
            """;
        foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command", code }) info.ArgumentList.Add(arg);
        using var child = Process.Start(info)!;
        await child.WaitForExitAsync();
        Check(child.ExitCode == 0 && File.Exists(path), "Supply a synthetic 16/48 kHz file via FARI_SPEECH_WAV.");
        return path;
    }
}
