using System.Buffers.Binary;
using System.Text;

namespace Fari;

// One bounded buffer per file. Never materialize the full recording in RAM.
internal sealed class SpeechWave : IDisposable
{
    private readonly FileStream? file;
    private readonly PrivateSpeechBuffer? temporary;
    private readonly int channels, bytesPerSample, bytesPerFrame, rate;
    private readonly bool floating;
    private readonly long total;
    private long remaining;
    private readonly byte[] raw;
    private readonly float[] mono;
    private readonly SpeechDecimator? decimator;
    private bool flushed;
    public double Duration => (double)(total / bytesPerFrame) / rate;
    public double Fraction => total == 0 ? 1 : (double)(total - remaining) / total;
    public const int Block = 8000;

    // The dictation owns the encrypted file until the final decoder returns.
    internal SpeechWave(PrivateSpeechBuffer source, bool wideBand = false)
    {
        source.PrepareRead();
        temporary = source;
        rate = 48000;
        channels = 1;
        bytesPerFrame = bytesPerSample = 2;
        remaining = total = checked(source.Frames * bytesPerFrame);
        mono = new float[Block * 3];
        raw = new byte[mono.Length * bytesPerFrame];
        decimator = new(wideBand);
    }

    public SpeechWave(string path, bool wideBand = false)
    {
        file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        try
        {
            using var reader = new BinaryReader(file, Encoding.ASCII, leaveOpen: true);
            uint riff = reader.ReadUInt32();
            uint size = reader.ReadUInt32();
            if ((riff != 0x46464952 && riff != 0x34364652) || reader.ReadUInt32() != 0x45564157)
                throw Invalid();
            long limit = size == uint.MaxValue ? file.Length : size + 8L;
            if (limit > file.Length) throw Invalid();
            long? rfData = null;
            long offset = -1;
            int bits = 0, format = 0;
            while (file.Position + 8 <= limit)
            {
                uint tag = reader.ReadUInt32();
                long length = reader.ReadUInt32();
                long start = file.Position;
                if (tag == 0x61746164 && length == uint.MaxValue) length = rfData ?? (limit - start);
                if (length < 0 || length > limit - start) throw Invalid();
                switch (tag)
                {
                    case 0x34367364: // ds64
                        if (length < 28) throw Invalid();
                        _ = reader.ReadUInt64();
                        rfData = reader.ReadInt64();
                        break;
                    case 0x20746d66: // fmt
                        if (length < 16 || channels != 0) throw Invalid();
                        format = reader.ReadUInt16();
                        channels = reader.ReadUInt16();
                        rate = reader.ReadInt32();
                        _ = reader.ReadUInt32();
                        bytesPerFrame = reader.ReadUInt16();
                        bits = reader.ReadUInt16();
                        if (format == 0xfffe)
                        {
                            if (length < 40 || reader.ReadUInt16() < 22) throw Invalid();
                            file.Position += 6;
                            var codec = new Guid(reader.ReadBytes(16));
                            format = codec == new Guid("00000001-0000-0010-8000-00aa00389b71") ? 1 :
                                     codec == new Guid("00000003-0000-0010-8000-00aa00389b71") ? 3 : 0;
                        }
                        break;
                    case 0x61746164: // data
                        offset = start;
                        total = length;
                        break;
                }
                if (offset >= 0 && channels != 0) break;
                file.Position = start + length + (length & 1);
            }
            floating = format == 3;
            bytesPerSample = bits / 8;
            if (offset < 0 || rate is not (16000 or 48000) || channels is < 1 or > 8 ||
                !(format == 1 && bits is 16 or 24 or 32 || floating && bits == 32) ||
                bytesPerFrame != channels * bytesPerSample || total % bytesPerFrame != 0)
                throw Invalid();
            remaining = total;
            file.Position = offset;
            mono = new float[Block * (rate / 16000)];
            raw = new byte[mono.Length * bytesPerFrame];
            if (rate == 48000) decimator = new(wideBand);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static InvalidDataException Invalid() =>
        new("Не удалось прочитать WAV. Нужен файл PCM 16 или 48 кГц.");

    // Returns up to Block mono samples at 16 kHz, carrying filter history across chunks.
    public int Read(Span<float> output)
    {
        if (output.Length < Block) throw new ArgumentException(nameof(output));
        while (remaining > 0)
        {
            int bytes = (int)Math.Min(remaining, raw.Length);
            if (temporary != null) temporary.ReadExactly(raw.AsSpan(0, bytes));
            else file!.ReadExactly(raw.AsSpan(0, bytes));
            remaining -= bytes;
            int frames = bytes / bytesPerFrame;
            int offset = 0;
            for (int i = 0; i < frames; i++)
            {
                float sum = 0;
                for (int channel = 0; channel < channels; channel++, offset += bytesPerSample)
                {
                    var value = raw.AsSpan(offset, bytesPerSample);
                    float sample = bytesPerSample switch
                    {
                        2 => BinaryPrimitives.ReadInt16LittleEndian(value) / 32768f,
                        3 => (value[0] | (value[1] << 8) | ((sbyte)value[2] << 16)) / 8388608f,
                        _ => floating ? BinaryPrimitives.ReadSingleLittleEndian(value)
                                      : BinaryPrimitives.ReadInt32LittleEndian(value) / 2147483648f
                    };
                    if (!float.IsFinite(sample)) throw Invalid();
                    sum += Math.Clamp(sample, -1, 1);
                }
                mono[i] = sum / channels;
            }
            if (decimator == null)
            {
                mono.AsSpan(0, frames).CopyTo(output);
                return frames;
            }
            int count = decimator.Convert(mono.AsSpan(0, frames), output);
            if (count > 0) return count;
        }
        if (flushed || decimator == null) return 0;
        flushed = true;
        return decimator.Finish(output);
    }

    public void Dispose() => file?.Dispose();
}

// Linear-phase FIR, 48 kHz -> 16 kHz. Use the short filter for live tinyASR
// and its file equivalent. The offline GigaAM models need the full speech
// band through 7.2 kHz. A longer Blackman filter narrows the transition to
// 7.2–8 kHz without aliasing. Both paths compensate their entire group delay.
internal sealed class SpeechDecimator
{
    private static readonly float[] Short = Coefficients(48, 7200d / 48000, false);
    private static readonly float[] Wide = Coefficients(192, 7600d / 48000, true);
    private readonly float[] kernel, history;
    private readonly int half, taps;
    private int position, untilOutput;

    internal SpeechDecimator(bool wideBand = false)
    {
        kernel = wideBand ? Wide : Short;
        taps = kernel.Length;
        half = untilOutput = taps / 2;
        history = new float[taps * 2];
    }

    private static float[] Coefficients(int half, double cutoff, bool blackman)
    {
        var values = new float[half * 2 + 1];
        for (int i = -half; i <= half; i++)
        {
            double sinc = i == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * i) / (Math.PI * i);
            double angle = Math.PI * i / half;
            double window = blackman ? .42 + .5 * Math.Cos(angle) + .08 * Math.Cos(2 * angle)
                                     : .54 + .46 * Math.Cos(angle);
            values[i + half] = (float)(sinc * window);
        }
        float scale = values.Sum();
        for (int i = 0; i < values.Length; i++) values[i] /= scale;
        return values;
    }

    public int Convert(ReadOnlySpan<float> samples, Span<float> output)
    {
        int count = 0;
        foreach (float sample in samples)
        {
            history[position + taps] = history[position] = float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
            if (++position == taps) position = 0;
            if (untilOutput-- > 0) continue;
            untilOutput = 2;
            var frame = history.AsSpan(position, taps);
            float sum = kernel[half] * frame[half];
            for (int i = 0; i < half; i++) sum += kernel[i] * (frame[i] + frame[taps - 1 - i]);
            output[count++] = Math.Clamp(sum, -1, 1);
        }
        return count;
    }

    public int Finish(Span<float> output)
    {
        Span<float> tail = stackalloc float[half];
        tail.Clear();
        return Convert(tail, output);
    }
}
