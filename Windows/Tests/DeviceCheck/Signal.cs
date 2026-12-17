namespace Fari.DeviceCheck;

// Three brief 700 / 1100 / 700 Hz tones at -46 dBFS peak. A short ramp
// at either end of each note avoids clicks. No device volume changes.
internal static class Signal
{
    internal const int Rate = AudioClock.Rate, Block = Rate / 50;
    internal const int Low = 700, High = 1100;
    private const int Lead = 10, Note = 18, Gap = 4;
    internal const int Blocks = Lead + 3 * Note + 2 * Gap + 10;

    internal static void Fill(Span<float> samples, int block, bool wrongOrder = false)
    {
        samples.Clear();
        int n = block - Lead;
        if (n < 0 || n >= 3 * Note + 2 * Gap || n % (Note + Gap) >= Note) return;
        int offset = n % (Note + Gap) * Block;
        int frequency = (n / (Note + Gap) == 1) ^ wrongOrder ? High : Low;
        for (int i = 0; i < samples.Length; i++)
        {
            int frame = offset + i;
            double edge = Math.Min(frame, Note * Block - 1 - frame);
            double gain = .005 * Math.Min(1, edge / (Rate * .015));
            samples[i] = (float)(gain * Math.Sin(2 * Math.PI * frequency * frame / Rate));
        }
    }

    internal static bool SelfTest()
    {
        var meter = new MicrophoneMeter();
        var detector = new Detector();
        var reverse = new Detector();
        var silence = new Detector();
        var data = new float[Block];
        for (int block = 0; block < Blocks; block++)
        {
            Fill(data, block);
            // Shift the detector's frame boundaries and simulate 16-bit WASAPI packets.
            for (int i = 0; i < Block; i++) data[i] = (short)(data[i] * 32768) / 32768f;
            if (block == 0) detector.Add(data.AsSpan(0, 97));
            detector.Add(data.AsSpan(0, 321));
            detector.Add(data.AsSpan(321));
            meter.Add(new AudioPacket(0, data));
            if (data.Any(s => s != 0)) return false;
            silence.Add(data);
            Fill(data, block, wrongOrder: true);
            reverse.Add(data);
        }
        var stats = meter.Snapshot();
        return detector.Match && !reverse.Match && !silence.Match &&
            stats.Frames == Blocks * Block && stats.Peak is > .004 and < .0051 && stats.Rms > 0;
    }
}

// Goertzel power for two integer DFT bins in a 10 ms window. Each note
// must explain most of the signal in at least 12 consecutive windows.
// No microphone samples enter this detector.
internal sealed class Detector
{
    private const int Window = Signal.Rate / 100;
    private static readonly double Low = 2 * Math.Cos(2 * Math.PI * Signal.Low / Signal.Rate);
    private static readonly double High = 2 * Math.Cos(2 * Math.PI * Signal.High / Signal.Rate);
    private double a, b, c, d, energy;
    private int count, run, notes;
    internal bool Match => notes == 3;
    internal long Frames { get; private set; }

    internal void Add(ReadOnlySpan<float> samples)
    {
        Frames += samples.Length;
        foreach (float sample in samples)
        {
            if (Match) return;
            (a, b) = (sample + Low * a - b, a);
            (c, d) = (sample + High * c - d, c);
            energy += sample * sample;
            if (++count < Window) continue;
            double power = notes == 1 ? c*c + d*d - High*c*d : a*a + b*b - Low*a*b;
            bool expected = energy > Window * 1e-8 && 2 * power > .72 * Window * energy;
            run = expected ? run + 1 : 0;
            if (run >= 12) { notes++; run = 0; }
            a = b = c = d = energy = 0;
            count = 0;
        }
    }
}

internal readonly record struct Meter(long Frames, double Peak, double Rms)
{
    internal double Seconds => Frames / (double)Signal.Rate;
    internal static double Db(double amplitude) => 20 * Math.Log10(Math.Max(1e-6, amplitude));
}

// The input transfers ownership of each packet. Keep only scalar totals,
// clear each buffer immediately, and never connect the input to an output.
internal sealed class MicrophoneMeter
{
    private readonly Lock gate = new();
    private double squares, peak;
    private long frames;

    internal void Add(AudioPacket packet)
    {
        double sum = 0, max = 0;
        foreach (var sample in packet.Samples)
        {
            sum += sample * sample;
            max = Math.Max(max, Math.Abs(sample));
        }
        Array.Clear(packet.Samples);
        lock (gate)
        {
            frames += packet.Samples.Length;
            squares += sum;
            peak = Math.Max(peak, max);
        }
    }

    internal Meter Snapshot()
    {
        lock (gate) return new(frames, peak, Math.Sqrt(squares / Math.Max(1, frames)));
    }
}
