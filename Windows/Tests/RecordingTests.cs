using System.Buffers.Binary;
using System.Runtime.InteropServices;
using static Fari.RecordingClock;

namespace Fari.Tests;

public static partial class RecordingTests
{
    private static void Check(bool success, string detail)
    {
        if (!success) throw new InvalidOperationException("Recording test failed: " + detail);
    }

    private static void Reject<T>(Action action, string detail) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Recording test should reject: " + detail);
    }

    private static async Task RejectAsync<T>(Func<Task> action, string detail) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Recording test should reject: " + detail);
    }

    public static async Task Run()
    {
        ClockAndBuffer();
        FullPreRoll();
        BufferJournal();
        Dsp();
        string root = Directory.CreateTempSubdirectory("Fari.Recording.").FullName;
        try
        {
            Wav(root);
            await LiveSession(Path.Combine(root, "full"));
            await MemoryOnly(Path.Combine(root, "history"));
            await Faults(Path.Combine(root, "failures"));
            await ConversationAdmission(Path.Combine(root, "conversation"));
            await SlowConnections(Path.Combine(root, "slow-connections"));
            await BufferedOutages(Path.Combine(root, "buffer-outages"));
            await ChangedDefault(Path.Combine(root, "changed-default"));
            await Routes(Path.Combine(root, "routes"));
            await VirtualMic(Path.Combine(root, "virtual-mic"));
            await ConcurrentInputs(Path.Combine(root, "parallel"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void FullPreRoll()
    {
        // Move eight minutes through both channels at 10 ms granularity. A
        // large, unaligned OS clock catches 32-bit and half-page boundaries.
        const int block = Rate / 100;
        const long start = 10L * 24 * 3600 * Rate + 179;
        long end = start + 480L * Rate + 37;
        var buffer = new RecordingHistory(300, start);
        Guid mic = Guid.NewGuid(), app = Guid.NewGuid();
        var data = new short[block];
        static short Value(long i) => (short)(1 + i % 30_000);
        for (long at = start; at < end; at += block)
        {
            long i = (at - start) / block;
            int n = (int)Math.Min(end - at, block);
            Array.Fill(data, Value(i));
            buffer.Insert(mic, data.AsSpan(0, n), at);
            Array.Fill(data, (short)-Value(i));
            buffer.Insert(app, data.AsSpan(0, n), at);
        }
        void Verify(Guid id, int sign, int seconds)
        {
            long cursor = end - seconds * Rate;
            Check(buffer.Origin(end, [id]) == cursor, "pre-roll retained wrong origin");
            buffer.Replay(id, (samples, at) =>
            {
                Check(at == cursor, "gap or overlap at a RAM page boundary");
                while (!samples.IsEmpty)
                {
                    long elapsed = cursor - start;
                    int n = Math.Min(block - (int)(elapsed % block), samples.Length);
                    Check(!samples[..n].ContainsAnyExcept((short)(sign * Value(elapsed / block))),
                        "wrong source or expired samples in pre-roll");
                    cursor += n;
                    samples = samples[n..];
                }
            });
            Check(cursor == end, "pre-roll lost the last packet");
        }
        Verify(mic, 1, 300);
        Verify(app, -1, 300);
        buffer.Configure(120, [mic, app], end);
        Verify(mic, 1, 120);
        buffer.Configure(30, [app], end);
        Verify(app, -1, 30);
        buffer.Configure(300, [mic, app], end);
        Check(buffer.Origin(end, [mic]) == end, "removed source reappeared after increasing the window");
        Verify(app, -1, 30);
        buffer.Clear();
        Console.WriteLine("PASS 480 synthetic seconds, two channels, sample-exact 300/120/30 s pre-roll and removal");
    }

    private static void BufferJournal()
    {
        var buffer = new RecordingHistory(1, 0);
        Guid mic = Guid.NewGuid(), other = Guid.NewGuid();
        List<RecordingNotice> notes = [];
        buffer.Note(new(0, mic, "resolved", RecordingNoticeKind.Fault));
        buffer.Note(new(Rate, mic, "fixed", RecordingNoticeKind.Recovery));
        buffer.Note(new(Rate, other, "removed", RecordingNoticeKind.Fault));
        buffer.Note(new(Rate, null, "removed output", RecordingNoticeKind.Fault, "cable"));
        buffer.Configure(1, [mic], 2 * Rate);
        buffer.ReplayNotices(Rate, notes.Add);
        Check(notes.Count == 1 && notes[0].Text == "fixed",
            "recovery at clip start supersedes old outage, removed routes are forgotten");
        buffer.Clear();
        notes.Clear();
        for (int i = 0; i < 5000; i++)
            buffer.Note(new(2 * Rate, mic, "event " + i, RecordingNoticeKind.Info));
        buffer.ReplayNotices(2 * Rate, notes.Add);
        Check(notes.Count < 5000 && notes[0].Source == null && notes[^1].Text == "event 4999",
            "buffered journal is bounded and keeps recent entries");
        notes.Clear();
        buffer.Clear();
        buffer.ReplayNotices(2 * Rate, notes.Add);
        Check(notes.Count == 0, "discard clears all notices, faults and overflow state");
    }

    private static void ClockAndBuffer()
    {
        Check(Stamp(double.NaN) == -1 && Stamp(1.25) == 60000, "monotonic timestamps");
        var clock = new RecordingClock(12);
        clock.SetPaused(true, 18);
        clock.SetPaused(false, 23);
        clock.SetPaused(true, 26);
        clock.SetPaused(false, 27);
        short[] output = new short[clock.Elapsed(32)];
        clock.Route(Enumerable.Range(10, 22).Select(x => (short)x).ToArray(), 10,
            (samples, at) => samples.CopyTo(output.AsSpan((int)at)));
        Check(output.SequenceEqual<short>([12, 13, 14, 15, 16, 17, 23, 24, 25, 27, 28, 29, 30, 31]),
            "one late packet spanning multiple pauses");
        float[] ramp = Enumerable.Range(0, 960).Select(x => x / 959f).ToArray();
        foreach (int d in new[] { -2, -1, 0, 1, 2 })
        {
            var (start, data) = Align(ramp, 1000 + d, 1000);
            Check(start == 1000 && data.Length == 960 + d && data[0] == 0 &&
                  Math.Abs(data[^1] - 1) < 1e-6, "small host drift correction");
        }
        Check(Align(ramp, 1300, 1000).Start == 1300, "real gaps remain gaps");
        Check(Pcm16(1) == 32767 && Pcm16(-1) == -32768 && Pcm16(float.NaN) == 0, "PCM16 conversion");

        var ring = new RecordingHistory(1, 0);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        ring.Insert(a, [1, 2, 3], 10);
        ring.Insert(a, [0, 0], 3000);
        ring.Insert(b, [9], 6000);
        Check(ring.Origin(Rate + 100) == 3000, "real silent samples start the retained interval");
        Check(ring.Origin(Rate + 100, [b]) == 6000, "origin excludes deselected tracks");
        ring.Configure(1, [b], Rate + 100);
        int count = 0;
        ring.Replay(a, (samples, _) => count += samples.Length);
        Check(count == 0, "removed source history erased");
        Check(ring.Origin(Rate + 6001) == Rate + 6001, "expiry continues without callbacks");
        ring.Clear();
        var startup = new RecordingHistory(0, 0);
        startup.Insert(a, [1], 0);
        Check(startup.Origin(9 * Rate) == 9 * Rate && startup.MissedStart(a, 0), "bounded launch hand-off");
    }

    private static void Dsp()
    {
        static float[] Tone(double hz, double amplitude = .1) => Enumerable.Range(0, 24000)
            .Select(i => (float)(amplitude * Math.Sin(i * hz * 2 * Math.PI / Rate))).ToArray();
        static double Power(float[] data) => data.Skip(12000).Average(x => (double)x * x);
        static double Ratio(float[] data, RecorderEffects effects) =>
            Math.Sqrt(Power(new RecorderDsp().Apply(data, 1, effects)) / Power(data));

        Check(Ratio(Tone(30), new() { Enabled = true, HighPass = true }) < .2, "high-pass attenuation");
        Check(Ratio(Tone(55), new() { Enabled = true, Bass = 9 }) > 2.5, "bass boost");
        Check(Ratio(Tone(12500), new() { Enabled = true, Treble = -9 }) < .5, "high shelf");
        Check(Ratio(Tone(800, .001), new() { Enabled = true, NoiseReduction = true }) < .15, "noise expansion");
        Check(Ratio(Tone(800, .8), new() { Enabled = true, Compression = true }) < .6, "compression");
        var source = Tone(96, .4);
        var original = source.ToArray();
        var effects = RecorderEffects.Voice with { Bass = 8, Treble = -2, Order = [RecorderStage.Tone] };
        var whole = new RecorderDsp().Apply(source, .75, effects);
        Check(source.SequenceEqual(original), "non-destructive processing");
        var partial = new RecorderDsp();
        for (int i = 0; i < original.Length; i += 307)
            partial.Process(original.AsSpan(i, Math.Min(307, original.Length - i)), .75, effects.DeepCopy());
        Check(whole.SequenceEqual(original), "packet boundary independence");
        effects.Order = [RecorderStage.Compression, RecorderStage.Compression];
        var changed = partial.Apply(source, .75, effects);
        Check(whole.Zip(changed, (a, b) => Math.Abs(a - b)).Skip(12000).Average() > .025,
            "stage order affects the signal");
        Check(partial.Apply(source, 0, effects).All(x => x == 0), "immediate zero gain");
        Check(new RecorderDsp().Apply([float.NaN, -.25f, .5f], 1, new()).SequenceEqual([0f, -.25f, .5f]),
            "bypass and invalid input");
        Check(RecorderDsp.Limit(.7f) == .7f && RecorderDsp.Limit(-2) >= -1 &&
              RecorderDsp.Limit(float.PositiveInfinity) == 0, "mix limiter");
    }

    private static void Wav(string directory)
    {
        string path = Path.Combine(directory, $"{Guid.NewGuid():D}.wav");
        using (var wav = new RecordingWav(path))
        {
            wav.Write([6, -7], 6);
            wav.Checkpoint();
            Check(wav.SyncedFrames == 8, "checkpoint");
            wav.Write([1, 2], 1);
            Check(wav.SyncedFrames == 1, "late fill invalidates saved interval");
            wav.Resize(10);
            Reject<IOException>(() => RecordingWav.Repair(path), "active WAV");
        }
        Reject<IOException>(() => new RecordingWav(path), "overwrite");
        byte[] file = File.ReadAllBytes(path);
        Check(file.AsSpan(0, 80).SequenceEqual(RecordingWav.Header(10)), "exact WAV header");
        Check(MemoryMarshal.Cast<byte, short>(file.AsSpan(80)).SequenceEqual<short>([0, 1, 2, 0, 0, 0, 6, -7, 0, 0]),
            "sparse writes and late fills");
        byte[] stale = [.. RecordingWav.Header(0), .. file.AsSpan(80), (byte)42];
        File.WriteAllBytes(path, stale);
        Check(RecordingWav.Repair(path) == Seconds(10) && File.ReadAllBytes(path).SequenceEqual(file),
            "crash repair uses real length and drops a torn sample");
        var large = RecordingWav.Header(1L << 31);
        Check(large.AsSpan().StartsWith("RF64"u8) && large.AsSpan(8).StartsWith("WAVEds64"u8) &&
            BinaryPrimitives.ReadInt64LittleEndian(large.AsSpan(28)) == 1L << 32 &&
            BinaryPrimitives.ReadInt64LittleEndian(large.AsSpan(36)) == 1L << 31, "in-place RF64 transition");
        var unknown = Path.Combine(directory, $"{Guid.NewGuid():D}.wav");
        File.WriteAllBytes(unknown, new byte[128]);
        Reject<InvalidDataException>(() => RecordingWav.Repair(unknown), "foreign data");
        Check(File.ReadAllBytes(unknown).All(x => x == 0), "foreign data unchanged");
        if (!OperatingSystem.IsWindows())
        {
            string link = Path.Combine(directory, $"{Guid.NewGuid():D}.wav");
            File.CreateSymbolicLink(link, path);
            Reject<IOException>(() => RecordingWav.Repair(link), "symlink");
        }
    }
}
