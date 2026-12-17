using System.Diagnostics;
using System.Runtime.Intrinsics.X86;

namespace Fari.Tests;

public static partial class RecordingTests
{
    // Test the same release inputs on one machine. Timing is informational,
    // a mismatch in text or timestamps is a correctness failure.
    internal static async Task CompareCpu()
    {
        string data = MediaFixtureRoot();
        Console.WriteLine($"processors={Environment.ProcessorCount} avx2={Avx2.IsSupported}");
        string resources = Path.Combine(data, "resources");
        string selected = Avx2.IsSupported ? "tinyasr-avx2.dll" : "tinyasr.dll";
        Check(TinySession.Library(resources) == Path.Combine(resources, selected) &&
              File.Exists(Path.Combine(resources, "tinyasr.dll")) &&
              File.Exists(Path.Combine(resources, "tinyasr-avx2.dll")), "wrong native library selection");
        Console.WriteLine("Selected " + selected);
        if (!Avx2.IsSupported)
        {
            Console.WriteLine("INFO AVX2 unavailable, only the generic build can run on this CPU.");
            return;
        }
        var temp = Directory.CreateTempSubdirectory("Fari-CPU-");
        try
        {
            foreach (string name in new[] { "tinyasr", "tinyasr-avx2" })
            {
                string path = temp.CreateSubdirectory(name).FullName;
                Check(TinySession.Library(path) == Path.Combine(path, "tinyasr.dll"), "generic CPU fallback failed");
                Directory.CreateDirectory(Path.Combine(path, "Speech"));
                File.Copy(Path.Combine(data, "resources", name + ".dll"), Path.Combine(path, "tinyasr.dll"));
                foreach (string asset in new[] { "en-ru-uk.tzf", "silero_vad.onnx" })
                    File.Copy(Path.Combine(data, "resources", "Speech", asset), Path.Combine(path, "Speech", asset));
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            foreach (var (fixture, language, variants) in new[]
            {
                ("russian.wav", "ru", new[] { "tinyasr", "tinyasr-avx2" }),
                ("fixture.wav", "en", new[] { "tinyasr-avx2", "tinyasr" })
            })
            {
                (string, double, double)[]? expected = null;
                string file = Path.Combine(data, fixture);
                using var wave = new SpeechWave(file);
                foreach (var variant in variants)
                {
                    using var speech = new SpeechService(Path.Combine(temp.FullName, variant), temp.FullName)
                        { Language = language };
                    var elapsed = Stopwatch.StartNew();
                    var result = await speech.RecognizeAsync(file, Guid.NewGuid(), ct: timeout.Token);
                    elapsed.Stop();
                    var rows = result.Select(p => (p.Text, p.Start, p.End)).ToArray();
                    Console.WriteLine($"cpu_trial {variant} language={language} seconds={elapsed.Elapsed.TotalSeconds:F3} " +
                                      $"duration={wave.Duration:F3} phrases={rows.Length}");
                    Check(rows.Length > 0 && (expected == null || rows.SequenceEqual(expected)),
                        "CPU variants produced different text or times on " + fixture);
                    expected = rows;
                }
            }
            Console.WriteLine("PASS x64 and AVX2 returned identical English and Russian text with the same timestamps");
        }
        finally { temp.Delete(true); }
    }
}
