using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Fari.Tests;

public static partial class RecordingTests
{
    // Test the same release inputs on one machine. Timing is informational,
    // a mismatch in text or timestamps is a correctness failure.
    internal static async Task CompareCpu()
    {
        string data = MediaFixtureRoot();
        var arch = RuntimeInformation.ProcessArchitecture;
        bool x86 = arch == Architecture.X86;
        bool compareAvx = arch == Architecture.X64 && Avx2.IsSupported;
        Console.WriteLine($"architecture={arch} processors={Environment.ProcessorCount} sse2={Sse2.IsSupported} avx2={Avx2.IsSupported}");
        Check(arch is Architecture.X86 or Architecture.X64, "unexpected test process architecture");
        string resources = Path.Combine(data, "resources");
        string selected = compareAvx ? "tinyasr-avx2.dll" : "tinyasr.dll";
        Check(TinySession.Library(resources) == Path.Combine(resources, selected) &&
              File.Exists(Path.Combine(resources, "tinyasr.dll")) &&
              File.Exists(Path.Combine(resources, "tinyasr-avx2.dll")) == !x86, "wrong native library selection");
        Console.WriteLine("Selected " + selected);
        var temp = Directory.CreateTempSubdirectory("Fari-CPU-");
        try
        {
            if (x86)
            {
                Check(!new[] { "Speech/giga-manifest.json", "Speech/TinyGiga-runtime.json",
                               "Speech/giga_worker.py", "licenses/GigaAM-MIT.txt" }
                    .Any(name => File.Exists(Path.Combine(resources, name))), "x64-only model resources found on x86");
                // A stale x64 file beside the x86 DLL must never be selected on WOW64.
                File.WriteAllBytes(Path.Combine(temp.FullName, "tinyasr-avx2.dll"), []);
                Check(TinySession.Library(temp.FullName) == Path.Combine(temp.FullName, "tinyasr.dll"),
                    "32-bit process selected a 64-bit DLL");
            }
            string[] available = compareAvx ? ["tinyasr", "tinyasr-avx2"] : ["tinyasr"];
            foreach (string name in available)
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
                ("russian.wav", "ru", available),
                ("fixture.wav", "en", available.Reverse().ToArray())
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
                    Check(rows.Length > 0 && rows.All(r => r.Start >= 0 && r.End > r.Start && r.End <= wave.Duration) &&
                          (expected == null || rows.SequenceEqual(expected)),
                        "CPU variants produced different text or times on " + fixture);
                    expected = rows;
                }
            }
            Console.WriteLine(compareAvx
                ? "PASS x64 and AVX2 returned identical English and Russian text with the same timestamps"
                : $"PASS generic {arch} returned English and Russian speech with timestamps");
        }
        finally { temp.Delete(true); }
    }
}
