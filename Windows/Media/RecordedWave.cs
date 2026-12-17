using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Fari;

public sealed partial class MediaTools
{
    // Our recorder and the Mac recorder write the same 80-byte header. Keep the
    // reader on that exact layout, including RF64. Other WAVs use the codecs.
    private static FileStream? OpenOriginal(string path)
    {
        if (!Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)) return null;
        FileStream? input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BlockFrames * 2,
            FileOptions.SequentialScan | FileOptions.Asynchronous);
        try
        {
            Span<byte> header = stackalloc byte[RecordingWav.HeaderBytes];
            var count = input.ReadAtLeast(header, header.Length, throwOnEndOfStream:false);
            long length = input.Length;
            bool exact = count == header.Length && length >= count && (length & 1) == 0 &&
                header.SequenceEqual(RecordingWav.Header((length - count) / 2));
            if (!exact)
            {
                if (RecordingWav.HasSignature(header[..count]))
                    throw new InvalidDataException("Заголовок дорожки Fari не совпадает с размером WAV. Проверь исходный файл.");
                return null;
            }
            var verified = input;
            input = null;
            return verified;
        }
        finally { input?.Dispose(); }
    }

    private static long OriginalFrames(FileStream input) => (input.Length - RecordingWav.HeaderBytes) / 2;

    private static async IAsyncEnumerable<float[]> ReadOriginal(FileStream input, double start, double? end,
        [EnumeratorCancellation] CancellationToken ct)
    {
        long frames = OriginalFrames(input);
        long At(double seconds) => (long)Math.Min(frames, Math.Round(seconds * AudioClock.Rate, MidpointRounding.AwayFromZero));
        long first = At(start);
        long remaining = (end is double limit ? At(limit) : frames) - first;
        if (remaining <= 0) yield break;
        input.Position = checked(RecordingWav.HeaderBytes + first * 2);
        var bytes = new byte[BlockFrames * 2];
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int samples = (int)Math.Min(BlockFrames, remaining);
            await input.ReadExactlyAsync(bytes.AsMemory(0, samples * 2), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var chunk = new float[samples];
            for (int i = 0; i < samples; i++)
                chunk[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2, 2)) / 32768f;
            yield return chunk;
            remaining -= samples;
        }
    }
}
