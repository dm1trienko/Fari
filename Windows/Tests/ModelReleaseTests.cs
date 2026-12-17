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

    internal static async Task Run(string portable, string russian, string dialogue)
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
            var failures = new List<Exception>();
            foreach (var run in new Func<Task>[]
            {
                () => Speakers(path, dialogue, timeout.Token),
                () => Speech(root, path, russian, timeout.Token)
            })
            {
                try { await run(); }
                catch (Exception ex) { failures.Add(ex); Console.Error.WriteLine(ex.Message); }
            }
            if (failures.Count != 0) throw new AggregateException(failures);
        }
        finally { temp.Delete(true); }
    }

    private static async Task Speech(string root, string data, string input, CancellationToken ct)
    {
        string models = Path.Combine(data, "Speech");
        using var speech = new SpeechService(root, models) { Language = "ru,en" };
        Check(speech.AvailableModels.SequenceEqual(["tiny"]), "Expected only the built-in model");
        using var wave = new SpeechWave(input);
        Guid source = Guid.NewGuid();
        foreach (var name in new[] { "tiny", "giga", "gigaMultilingual" })
        {
            if (name != "tiny")
            {
                var progress = new DownloadProgress(name);
                await speech.InstallModelAsync(name, progress, ct);
                Check(progress.Last == 1 && speech.AvailableModels.Contains(name), $"Install incomplete for {name}");
            }
            var result = await speech.RecognizeAsync(input, source, name, ct: ct);
            string text = string.Join(" ", result.Select(p => p.Text));
            Check(text.Count(ch => ch is >= 'А' and <= 'я') >= 8 && result.Count > 0 &&
                  result.All(p => p.SourceId == source && p.Start >= 0 && p.Start < p.End && p.End <= wave.Duration + 0.001),
                $"No Russian transcript or invalid phrase timing for {name}");
            Console.WriteLine($"PASS offline {name}, Russian synthetic voice, {result.Count} timed phrases");
        }
        await speech.RemoveModelAsync("giga", ct);
        Check(speech.AvailableModels.SequenceEqual(["tiny", "gigaMultilingual"]), "Shared runtime removed early");
        await speech.RemoveModelAsync("gigaMultilingual", ct);
        Check(speech.AvailableModels.SequenceEqual(["tiny"]) && !Directory.EnumerateDirectories(models).Any(),
            "Model files left behind");
        Console.WriteLine("PASS removal of both models and their shared Windows runtime");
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
        Check(labels.Length >= 4 && count > 0, "Speaker module returned no usable labels");
        Check(digest.SequenceEqual(SHA256.HashData(File.ReadAllBytes(wav))) &&
              !Directory.EnumerateDirectories(Path.Combine(root, "Speaker Diarization"), ".analysis-*").Any(),
            "Speaker analysis changed the input or kept its temporary audio");
        await speakers.RemoveAsync(ct);
        Check(!speakers.Installed, "Speaker module was not removed");
        Console.WriteLine($"PASS speaker module, {labels.Length} intervals attributed, {count} distinct labels, cleanup");
    }
}
