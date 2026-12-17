namespace Fari;

/// <summary>
/// Stateful mono 48 kHz processor shared by the monitor, playback and export.
/// Keep one instance per source, call in timeline order. Originals bypass it.
/// </summary>
public sealed class RecorderDsp
{
    private const int Fade = AudioClock.Rate / 200;
    private Chain? chain, outgoing;
    private int remaining;
    private double? gainState;

    public float[] Apply(ReadOnlySpan<float> samples, double gain, RecorderEffects effects)
    {
        float[] processed = samples.ToArray();
        Process(processed, gain, effects);
        return processed;
    }

    public void Process(Span<float> samples, double gain, RecorderEffects effects)
    {
        if (samples.IsEmpty) return;
        if (chain == null || !chain.Matches(effects))
        {
            // Crossfade changes for 5 ms, independent of packet boundaries.
            outgoing = chain?.Profile.Enabled == true && effects.Enabled ? chain : null;
            remaining = outgoing == null ? 0 : Fade;
            chain = new Chain(effects, outgoing);
        }
        double target = double.IsFinite(gain) ? Math.Clamp(gain, 0, 2) : 1;
        double level = target == 0 ? 0 : gainState ?? target;
        foreach (ref float value in samples)
        {
            double input = float.IsFinite(value) ? value : 0;
            double sample = chain.Run(input);
            if (outgoing != null)
            {
                sample += (outgoing.Run(input) - sample) * remaining / Fade;
                if (--remaining == 0) outgoing = null;
            }
            level += (target - level) * .01;
            value = (float)Math.Clamp(sample * level, -1, 1);
        }
        gainState = level;
    }

    /// <summary>Apply once to the sum, after mixing the sources.</summary>
    public static float Limit(float sample)
    {
        if (!float.IsFinite(sample)) return 0;
        float magnitude = MathF.Abs(sample);
        return magnitude <= .9f ? sample :
            MathF.CopySign(.9f + .1f * MathF.Tanh((magnitude - .9f) * 10), sample);
    }

    private sealed class Chain
    {
        public readonly RecorderEffects Profile;
        private readonly RecorderStage[] stages;
        private Biquad highPass, low, high;
        private Dynamics noise = new(), compressor = new();

        public Chain(RecorderEffects settings, Chain? previous)
        {
            Profile = settings.DeepCopy();
            stages = settings.Enabled ? settings.Stages.Where(Active).ToArray() : [];
            highPass = previous?.Profile.HighPass == true && settings.HighPass ? previous.highPass : Biquad.HighPass();
            low = previous != null && previous.Profile.Bass == settings.Bass
                ? previous.low : Biquad.Shelf(settings.Bass, low: true);
            high = previous != null && previous.Profile.Treble == settings.Treble
                ? previous.high : Biquad.Shelf(settings.Treble, low: false);
            if (previous?.Profile.NoiseReduction == true && settings.NoiseReduction) noise = previous.noise;
            if (previous?.Profile.Compression == true && settings.Compression) compressor = previous.compressor;
        }

        // RecorderEffects is mutable. Its record equality would also compare
        // order by reference, causing a crossfade on every freshly copied block.
        public bool Matches(RecorderEffects settings) =>
            Profile.Enabled == settings.Enabled && (!settings.Enabled ||
            (Profile.HighPass == settings.HighPass && Profile.NoiseReduction == settings.NoiseReduction &&
             Profile.Compression == settings.Compression && Profile.Bass.Equals(settings.Bass) &&
             Profile.Treble.Equals(settings.Treble) && (Profile.Order == settings.Order ||
             (Profile.Order != null && settings.Order != null && Profile.Order.SequenceEqual(settings.Order)))));

        private bool Active(RecorderStage stage) => stage switch
        {
            RecorderStage.HighPass => Profile.HighPass,
            RecorderStage.NoiseReduction => Profile.NoiseReduction,
            RecorderStage.Tone => Profile.Bass != 0 || Profile.Treble != 0,
            RecorderStage.Compression => Profile.Compression,
            _ => false
        };

        public double Run(double value)
        {
            foreach (var stage in stages)
                value = stage switch
                {
                    RecorderStage.HighPass => highPass.Run(value),
                    RecorderStage.NoiseReduction => noise.Run(value, compress: false),
                    RecorderStage.Tone => high.Run(low.Run(value)),
                    RecorderStage.Compression => compressor.Run(value, compress: true),
                    _ => value
                };
            return value;
        }
    }

    private struct Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        private readonly double x0 = b0 / a0, x1 = b1 / a0, x2 = b2 / a0, y1 = a1 / a0, y2 = a2 / a0;
        private double s1, s2;

        public static Biquad HighPass()
        {
            const double angle = 2 * Math.PI * 85 / AudioClock.Rate;
            double c = Math.Cos(angle), a = Math.Sin(angle) / Math.Sqrt(2);
            return new((1 + c) / 2, -(1 + c), (1 + c) / 2, 1 + a, -2 * c, 1 - a);
        }

        public static Biquad Shelf(double db, bool low)
        {
            if (!double.IsFinite(db) || db == 0) return new(1, 0, 0, 1, 0, 0);
            double a = Math.Pow(10, Math.Clamp(db, -12, 12) / 40);
            double angle = 2 * Math.PI * (low ? 180 : 4500) / AudioClock.Rate;
            double c = Math.Cos(angle), k = Math.Sqrt(2 * a) * Math.Sin(angle), p = a + 1, m = a - 1;
            return low
                ? new(a * (p - m * c + k), 2 * a * (m - p * c), a * (p - m * c - k),
                      p + m * c + k, -2 * (m + p * c), p + m * c - k)
                : new(a * (p + m * c + k), -2 * a * (m + p * c), a * (p + m * c - k),
                      p - m * c + k, 2 * (m - p * c), p - m * c - k);
        }

        public double Run(double sample)
        {
            double value = x0 * sample + s1;
            s1 = x1 * sample - y1 * value + s2;
            s2 = x2 * sample - y2 * value;
            return value;
        }
    }

    private struct Dynamics
    {
        private double envelope, gain = 1, target = 1;
        private int counter;
        public Dynamics() { }

        public double Run(double sample, bool compress)
        {
            double level = Math.Abs(sample);
            envelope += (level - envelope) * (level > envelope ? .015 : .00024);
            if (counter == 0)
            {
                if (compress)
                    target = envelope > .20 ? Math.Pow(.20 / envelope, 2.0 / 3) : 1;
                else
                {
                    // Soft downward expansion, preserving low-level speech.
                    double t = Math.Clamp((envelope - .0015) / .0105, 0, 1);
                    target = .10 + .90 * t * t * (3 - 2 * t);
                }
                counter = AudioClock.Rate / 1000;
            }
            counter--;
            gain += (target - gain) * .01;
            return sample * gain;
        }
    }
}
