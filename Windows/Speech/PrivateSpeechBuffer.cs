using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Fari;

// Text-only dictation may need a second pass after the microphone closes.
// Hold only two fixed-size PCM blocks in memory, even over long recordings.
// The backing store contains authenticated ciphertext, never a WAV. The OS
// closes its sole handle on process exit. A power loss can leave ciphertext
// without the ephemeral key; there is no recovery path in the library.
internal sealed class PrivateSpeechBuffer : IDisposable
{
    private const int Block = 32 * 1024, Tag = 16;
    private readonly byte[] plain = new byte[Block], encrypted = new byte[Block + Tag];
    private readonly FileStream file;
    private readonly AesGcm cipher;
    private int count, offset;
    private long index, remaining;
    private bool reading, disposed;
    internal long Frames { get; private set; }

    internal PrivateSpeechBuffer(string directory)
    {
        Span<byte> key = stackalloc byte[32];
        RandomNumberGenerator.Fill(key);
        try { cipher = new AesGcm(key, Tag); }
        finally { CryptographicOperations.ZeroMemory(key); }
        try
        {
            string path = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions
            {
                Access = FileAccess.ReadWrite, Mode = FileMode.CreateNew,
                Share = FileShare.None, BufferSize = 1, Options = FileOptions.SequentialScan
            };
            if (OperatingSystem.IsWindows()) options.Options |= FileOptions.DeleteOnClose;
            else options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            file = new FileStream(path, options);
            if (!OperatingSystem.IsWindows()) File.Delete(path); // Test hosts can unlink the open file.
        }
        catch
        {
            file?.Dispose();
            cipher.Dispose();
            throw;
        }
    }

    internal void Write(ReadOnlySpan<short> pcm, long position)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (reading || position < Frames) throw new InvalidOperationException();
        long silence = checked((position - Frames) * 2);
        while (silence > 0)
        {
            int length = (int)Math.Min(silence, Block - count);
            plain.AsSpan(count, length).Clear();
            count += length;
            silence -= length;
            if (count == Block) SealBlock();
        }
        var input = MemoryMarshal.AsBytes(pcm);
        while (!input.IsEmpty)
        {
            int length = Math.Min(input.Length, Block - count);
            input[..length].CopyTo(plain.AsSpan(count));
            count += length;
            input = input[length..];
            if (count == Block) SealBlock();
        }
        Frames = checked(position + pcm.Length);
    }

    private void SealBlock()
    {
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteInt64LittleEndian(nonce, index++);
        cipher.Encrypt(nonce, plain.AsSpan(0, count), encrypted.AsSpan(0, count), encrypted.AsSpan(count, Tag));
        file.Write(encrypted.AsSpan(0, count + Tag));
        count = 0;
    }

    internal void PrepareRead()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (reading) throw new InvalidOperationException();
        if (count != 0) SealBlock();
        reading = true;
        file.Position = 0;
        index = 0;
        remaining = checked(Frames * 2);
    }

    internal void ReadExactly(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!reading) throw new InvalidOperationException();
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        while (!destination.IsEmpty)
        {
            if (count == offset)
            {
                if (remaining <= 0) throw new EndOfStreamException();
                count = (int)Math.Min(remaining, Block);
                offset = 0;
                file.ReadExactly(encrypted.AsSpan(0, count + Tag));
                BinaryPrimitives.WriteInt64LittleEndian(nonce, index++);
                cipher.Decrypt(nonce, encrypted.AsSpan(0, count), encrypted.AsSpan(count, Tag), plain.AsSpan(0, count));
                remaining -= count;
            }
            int length = Math.Min(destination.Length, count - offset);
            plain.AsSpan(offset, length).CopyTo(destination);
            offset += length;
            destination = destination[length..];
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(plain);
        try { cipher.Dispose(); }
        finally { file.Dispose(); }
    }
}
