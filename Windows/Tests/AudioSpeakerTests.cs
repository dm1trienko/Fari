using System.Buffers.Binary;
using System.Security.Cryptography;
using NAudio.Wave;

namespace Fari.Tests;

/// Offline tests. The default CI suite never installs a model or runs a downloaded executable.
public static class AudioSpeakerTests
{
    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException("Speaker module: " + reason);
    }

    private static async Task Reject<T>(Func<Task> operation, string description) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException("Speaker module accepted " + description);
    }

    public static async Task Run()
    {
        string temporary = Directory.CreateTempSubdirectory("fari-voice-test-").FullName;
        try
        {
            Timeline();
            Wave(temporary);
            await Integrity(temporary);
            using var service = new SpeakerService(temporary);
            Check(!service.Installed, "new instance unexpectedly installed");
            await Reject<InvalidOperationException>(() => service.AssignAsync("unused.wav", [new()]),
                "implicit installation");
            await Reject<OperationCanceledException>(() => service.InstallAsync(new Progress<double>(), new CancellationToken(true)),
                "pre-cancelled download");
            string module = Path.Combine(temporary, "Speaker Diarization");
            if (TranscriptModels.TinyOnly)
            {
                string saved = Directory.CreateDirectory(Path.Combine(module, "2.0.3-win-x64")).FullName;
                string file = Path.Combine(saved, "user.txt");
                File.WriteAllText(file, "keep");
                await Reject<InvalidOperationException>(() => service.InstallAsync(new Progress<double>()), "x86 speaker install");
                await Reject<InvalidOperationException>(() => service.RemoveAsync(), "x86 speaker removal");
                Check(File.ReadAllText(file) == "keep" && Directory.EnumerateFileSystemEntries(module).Count() == 1,
                    "x86 touched a shared speaker installation");
                service.Dispose();
                await Reject<ObjectDisposedException>(() => service.RemoveAsync(), "request after disposal");
                return;
            }
            await service.RemoveAsync();
            Check(!Directory.Exists(module), "a read or cancelled request created a module");
            string recovered = Path.Combine(module, ".analysis-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(recovered);
            await File.WriteAllTextAsync(Path.Combine(recovered, ".scratch"), Path.GetFileName(recovered));
            await File.WriteAllTextAsync(Path.Combine(recovered, "voice.wav"), "synthetic");
            string unowned = Path.Combine(module, ".analysis-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(unowned);
            await File.WriteAllTextAsync(Path.Combine(unowned, "voice.wav"), "keep");
            await service.RemoveAsync();
            Check(!Directory.Exists(recovered) && File.Exists(Path.Combine(unowned, "voice.wav")),
                "stale sample cleanup or ownership");
            string folder = Path.Combine(module, "2.0.3-win-x64");
            Directory.CreateDirectory(folder);
            string sentinel = Path.Combine(folder, "user.txt");
            await File.WriteAllTextAsync(sentinel, "leave me");
            await Reject<IOException>(() => service.RemoveAsync(), "deletion of unrelated directory");
            Check(await File.ReadAllTextAsync(sentinel) == "leave me", "foreign file changed");
            service.Dispose();
            await Reject<ObjectDisposedException>(() => service.RemoveAsync(), "request after disposal");
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    private static async Task Integrity(string temporary)
    {
        byte[] sample = [0x00, 0x12, 0xfe, 0x69];
        var digest = Convert.ToHexStringLower(SHA256.HashData(sample));
        string output = Path.Combine(temporary, "asset.bin");
        int progress = 0;
        await SpeakerService.CopyChecked(new MemoryStream(sample), output, sample.Length, digest, n => progress += n, default);
        Check(progress == sample.Length && (await File.ReadAllBytesAsync(output)).SequenceEqual(sample), "verified asset");
        await Reject<IOException>(() => SpeakerService.CopyChecked(new MemoryStream(sample), output, 4, digest, null, default),
            "replacement of a staged asset");
        foreach ((int size, string expected) in new[] { (3, digest), (5, digest), (4, new string('0', 64)) })
        {
            string target = Path.Combine(temporary, Guid.NewGuid().ToString("N"));
            await Reject<InvalidDataException>(() =>
                SpeakerService.CopyChecked(new MemoryStream(sample), target, size, expected, null, default),
                "oversized, truncated or modified asset");
        }
    }

    private static void Wave(string temporary)
    {
        string source = Path.Combine(temporary, "synthetic.wav");
        using (var file = new WaveFileWriter(source, new WaveFormat(48_000, 16, 1)))
        {
            var samples = new short[48_000];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (short)(16_384 * Math.Sin(2 * Math.PI * 440 * i / 48_000));
            file.WriteSamples(samples, 0, samples.Length);
        }
        using var output = new MemoryStream();
        double length = SpeakerService.WriteWave(source, output, default);
        var bytes = output.GetBuffer().AsSpan(0, (int)output.Length);
        Check(length == 1 && bytes.Length == 32_044, "downsampled duration");
        Check(bytes[..4].SequenceEqual("RIFF"u8) && BinaryPrimitives.ReadInt32LittleEndian(bytes[24..]) == 16_000 &&
              BinaryPrimitives.ReadInt32LittleEndian(bytes[40..]) == 32_000, "invalid mono 16 kHz WAV");
        short peak = 0;
        for (int i = 44; i < bytes.Length; i += 2)
            peak = Math.Max(peak, BinaryPrimitives.ReadInt16LittleEndian(bytes[i..]));
        Check(peak is > 16_000 and < 17_000, "resampling level");
    }

    private static void Timeline()
    {
        string text = """
            OfflineSpeakerDiarizationConfig(...)
            Started
            2.000 -- 5.000 speaker_03
            0.000 -- 2.500 speaker_17
            0.200 -- 0.800 speaker_17
            7 -- 10 speaker_17
            nan -- 8 speaker_22
            6 -- 6 speaker_07
            7 -- 8 speaker_-2
            1.123 -- bad speaker_70
            """;
        RecorderPhrase[] phrases =
        [
            new() { Text = "Первый", Start = 0.1, End = 0.9 },
            new() { Text = "Вместе", Start = 2.1, End = 2.4 },
            new() { Text = "Второй", Start = 2.6, End = 4 },
            new() { Start = 4.3, End = 5.3 },
            new() { Start = 4.5, End = 5.5 },
            new() { Start = 7.1, End = 7.8 },
            new() { Start = 7.8, End = 8.8 },
            new() { Start = 7.9, End = 7.9 }
        ];
        var result = SpeakerTurns.Assign(phrases, text, 8);
        Check(result.Select(p => p.Speaker).SequenceEqual(new int?[] { 1, null, 2, 2, null, 1, null, null }),
            "overlap, threshold, voice numbering or end clipping");
        Check(phrases.All(p => p.Speaker == null) &&
              result.Select(p => p with { Speaker = null }).SequenceEqual(phrases), "phrase metadata changed");
        Check(SpeakerTurns.Assign(phrases, "", 8).All(p => p.Speaker == null), "silence was labelled");
    }
}
