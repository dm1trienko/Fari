using System.IO.Compression;
using System.Security.Cryptography;

namespace Fari.Tests;

/// Explicit, networked release check. Normal test runs are offline. Use the
/// packaged files and separate temporary storage, never the user's models.
internal static class ModelReleaseTests
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private sealed class DownloadProgress(string name) : IProgress<double>
    {
        private int bucket = -1;
        public double Last { get; private set; }

        public void Report(double next)
        {
            Check(double.IsFinite(next) && next >= Last && next <= 1, $"{name} progress regressed");
            Last = next;
            int current = (int)(next * 4);
            if (current <= bucket) return;
            bucket = current;
            Console.WriteLine($"{name} {bucket * 25}%");
        }
    }

    internal static async Task Run(string portable, string russian, string formant, string dialogue)
    {
        Check(OperatingSystem.IsWindows() &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true",
            "Use the dedicated Windows release check on a GitHub-hosted machine.");
        var temp = Directory.CreateTempSubdirectory("Fari-");
        try
        {
            var path = temp.CreateSubdirectory("Тест моделей").FullName;
            ZipFile.ExtractToDirectory(portable, path);
            string root = Path.Combine(path, "Fari");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            if (TranscriptModels.TinyOnly)
            {
                await Speech(root, path, russian, formant, timeout.Token);
                return;
            }
            var failures = new List<Exception>();
            foreach (var run in new Func<Task>[]
            {
                () => Speakers(path, dialogue, timeout.Token),
                () => Speech(root, path, russian, formant, timeout.Token)
            })
            {
                try { await run(); }
                catch (Exception ex) { failures.Add(ex); Console.Error.WriteLine(ex.Message); }
            }
            if (failures.Count != 0) throw new AggregateException(failures);
        }
        finally { temp.Delete(true); }
    }

    internal static int RussianKeywords(string text)
    {
        string[] keywords = ["планиру", "поезд", "билет", "покупа", "завтра"];
        return keywords.Count(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task Speech(string root, string data, string input, string formant, CancellationToken ct)
    {
        string models = Path.Combine(data, "Speech");
        using var speech = new SpeechService(root, models) { Language = "ru,en" };
        Check(speech.AvailableModels.SequenceEqual(["tiny"]), "Expected only the built-in model");
        using var wave = new SpeechWave(input);
        using var synthetic = new SpeechWave(formant);
        Guid source = Guid.NewGuid();
        int stressMatches = 0;
        var failures = new List<string>();
        static bool Timed(IReadOnlyList<RecorderPhrase> rows, Guid id, double duration) =>
            rows.All(p => p.SourceId == id && p.Start >= 0 && p.Start < p.End && p.End <= duration + 0.001);
        foreach (var name in TranscriptModels.Supported)
        {
            if (name != "tiny")
            {
                var progress = new DownloadProgress(name);
                await speech.InstallModelAsync(name, progress, ct);
                Check(progress.Last == 1 && speech.AvailableModels.Contains(name), $"Install incomplete for {name}");
            }
            var result = await speech.RecognizeAsync(input, source, name, ct: ct);
            string text = string.Join(" ", result.Select(p => p.Text));
            int matches = RussianKeywords(text);
            if (matches < 3 || !Timed(result, source, wave.Duration))
                failures.Add($"{name} missed the Russian control or returned invalid timestamps");
            Console.WriteLine($"Russian control {name} matched_keywords={matches}/5 phrases={result.Count}");

            // Keep the difficult eSpeak sample even when a model filters out
            // the formant-synthesized voice. Report it separately from the
            // natural-sounding control, which every model must recognize.
            var other = await speech.RecognizeAsync(formant, source, name, ct: ct);
            Check(Timed(other, source, synthetic.Duration), "Invalid stress sample timing");
            bool recognized = other.Sum(p => p.Text.Count(ch => ch is >= 'А' and <= 'я')) >= 8;
            if (recognized) stressMatches++;
            else if (name != "giga") failures.Add($"{name} stopped detecting Russian on the formant sample");
            else Console.WriteLine("INFO GigaAM v4 filtered out the synthetic eSpeak voice");
            Console.WriteLine($"Formant sample {name} russian_words={(recognized ? "detected" : "not_detected")} phrases={other.Count}");
        }
        if (!TranscriptModels.TinyOnly)
        {
            await speech.RemoveModelAsync("giga", ct);
            Check(speech.AvailableModels.SequenceEqual(["tiny", "gigaMultilingual"]), "Shared runtime removed early");
            await speech.RemoveModelAsync("gigaMultilingual", ct);
            Check(speech.AvailableModels.SequenceEqual(["tiny"]) && !Directory.EnumerateDirectories(models).Any(),
                "Model files left behind");
            Console.WriteLine("PASS removal of both models and their shared Windows runtime");
        }
        Check(failures.Count == 0, string.Join("; ", failures));
        int count = TranscriptModels.Supported.Count;
        Console.WriteLine($"PASS Russian control {count}/{count}. Formant stress sample {stressMatches}/{count}.");
    }

    private static async Task Speakers(string root, string dialogue, CancellationToken ct)
    {
        using var speakers = new SpeakerService(root);
        var progress = new DownloadProgress("speakers");
        await speakers.InstallAsync(progress, ct);
        Check(speakers.Installed && progress.Last == 1, "Speaker module not installed");
        var wav = Path.Combine(root, "Диалог.wav");
        File.Copy(dialogue, wav);
        byte[] digest = SHA256.HashData(File.ReadAllBytes(wav));
        using var wave = new SpeechWave(wav);
        Guid source = Guid.NewGuid();
        // Short adjacent intervals avoid forcing an attribution across a speaker
        // change. The two samples are synthesized by different eSpeak voices.
        var phrases = Enumerable.Range(0, (int)(wave.Duration * 2)).Select(i => new RecorderPhrase
        {
            SourceId = source, Text = $"Segment {i}", Start = i * .5, End = (i + 1) * .5
        }).ToArray();
        var result = await speakers.AssignAsync(wav, phrases, ct);
        var labels = result.Where(p => p.Speaker.HasValue).ToArray();
        var count = labels.Select(p => p.Speaker).Distinct().Count();
        Check(result.Count == phrases.Length && result.Zip(phrases).All(pair =>
            (pair.First with { Speaker = null }) == pair.Second), "Diarization changed original phrases");
        Check(labels.Length >= 4 && count == 2 &&
              labels.GroupBy(p => p.Speaker).All(turn => turn.Count() >= 2),
              $"Expected two distinct voices with multiple labeled intervals. Got {count} voices");
        Check(digest.SequenceEqual(SHA256.HashData(File.ReadAllBytes(wav))) &&
              !Directory.EnumerateDirectories(Path.Combine(root, "Speaker Diarization"), ".analysis-*").Any(),
            "Speaker analysis changed the input or kept its temporary audio");
        await speakers.RemoveAsync(ct);
        Check(!speakers.Installed, "Speaker module was not removed");
        Console.WriteLine($"PASS speaker module, {labels.Length} intervals attributed, {count} distinct labels, cleanup");
    }
}
