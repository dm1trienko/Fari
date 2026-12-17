using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fari;

/// <summary>
/// A single writer owns this file exclusively. Positions are 48 kHz sample
/// offsets, so an input that was temporarily missing can catch up after a flush.
/// </summary>
public sealed class RecordingWav : IDisposable
{
    public const int HeaderBytes = 80;
    private static ReadOnlySpan<byte> Signature => "Fari/1 PCM16LE 48000 Mono"u8;
    internal static bool HasSignature(ReadOnlySpan<byte> header) =>
        header.Length >= 20 + Signature.Length && header[20..].StartsWith(Signature);
    private readonly SafeFileHandle handle;
    private bool dirty = true;
    public long Frames { get; private set; }
    public long SyncedFrames { get; private set; }

    public RecordingWav(string path)
    {
        path = Path.GetFullPath(path);
        ValidateDirectory(path);
        handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.RandomAccess);
        try
        {
            ValidateSingleLink(handle);
            RandomAccess.Write(handle, Header(0), 0);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static long Position(long frame)
    {
        if (frame < 0 || frame > (long.MaxValue - HeaderBytes) / 2)
            throw new ArgumentOutOfRangeException(nameof(frame));
        return HeaderBytes + 2 * frame;
    }

    public void Write(ReadOnlySpan<short> pcm, long at)
    {
        if (pcm.IsEmpty) return;
        long offset = Position(at);
        Position(checked(at + pcm.Length));
        // A late packet that fills a previously silent gap invalidates the
        // saved position until the bytes and the header reach disk together.
        SyncedFrames = Math.Min(SyncedFrames, at);
        dirty = true;
        try
        {
            RandomAccess.Write(handle, MemoryMarshal.AsBytes(pcm), offset);
            Frames = Math.Max(Frames, at + pcm.Length);
        }
        catch (IOException)
        {
            // Recover complete samples even when disk space ran out partway.
            long size = RandomAccess.GetLength(handle);
            Frames = Math.Max(0, (size - HeaderBytes) / 2);
            if ((size & 1) != 0 && size >= HeaderBytes) RandomAccess.SetLength(handle, Position(Frames));
            throw;
        }
    }

    public void Resize(long frames)
    {
        if (Frames == frames) return;
        RandomAccess.SetLength(handle, Position(frames));
        Frames = frames;
        SyncedFrames = Math.Min(SyncedFrames, frames);
        dirty = true;
    }

    public void Checkpoint()
    {
        if (!dirty) return;
        RandomAccess.Write(handle, Header(Frames), 0);
        RandomAccess.FlushToDisk(handle);
        SyncedFrames = Frames;
        dirty = false;
    }

    public void Dispose()
    {
        if (handle.IsClosed) return;
        try { Checkpoint(); }
        finally { handle.Dispose(); }
    }

    /// <summary>
    /// Reserve a ds64-sized JUNK chunk in RIFF to transition to RF64 in place,
    /// without re-encoding or copying any samples when the file reaches 4 GiB.
    /// The layout matches the Mac recorder, including its ownership marker.
    /// </summary>
    public static byte[] Header(long frames)
    {
        long size = Position(frames) - 8;
        long bytes = frames * 2;
        bool large = size > uint.MaxValue;
        byte[] raw = new byte[HeaderBytes];
        Span<byte> h = raw;
        (large ? "RF64"u8 : "RIFF"u8).CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], large ? uint.MaxValue : (uint)size);
        (large ? "WAVEds64"u8 : "WAVEJUNK"u8).CopyTo(h[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], 28);
        if (large)
        {
            BinaryPrimitives.WriteInt64LittleEndian(h[20..], size);
            BinaryPrimitives.WriteInt64LittleEndian(h[28..], bytes);
            BinaryPrimitives.WriteInt64LittleEndian(h[36..], frames);
        }
        else Signature.CopyTo(h[20..]);

        "fmt "u8.CopyTo(h[48..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[52..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(h[56..], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(h[58..], 1); // mono
        BinaryPrimitives.WriteUInt32LittleEndian(h[60..], AudioClock.Rate);
        BinaryPrimitives.WriteUInt32LittleEndian(h[64..], AudioClock.Rate * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(h[68..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(h[70..], 16);
        "data"u8.CopyTo(h[72..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[76..], large ? uint.MaxValue : (uint)bytes);
        return raw;
    }

    /// <summary>
    /// Rebuild stale lengths left after a crash. Never repair an active file,
    /// foreign recording, directory, reparse point or multiply linked track.
    /// </summary>
    public static double Repair(string path)
    {
        path = Path.GetFullPath(path);
        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out Guid id) ||
            Path.GetFileName(path) != $"{id:D}.wav")
            throw new InvalidDataException("Неизвестное имя исходной дорожки.");
        ValidateDirectory(path);
        ValidateFileAttributes(File.GetAttributes(path));
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        ValidateSingleLink(handle);
        ValidateFileAttributes(File.GetAttributes(path));
        long length = RandomAccess.GetLength(handle);
        if (length < HeaderBytes) throw new InvalidDataException("Заголовок WAV поврежден.");
        long frames = (length - HeaderBytes) / 2;
        byte[] expected = Header(frames);
        Span<byte> actual = stackalloc byte[HeaderBytes];
        int offset = 0;
        while (offset < actual.Length)
        {
            int read = RandomAccess.Read(handle, actual[offset..], offset);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
        bool recognized = HasSignature(actual) ||
            (actual.StartsWith("RF64"u8) && actual[8..].StartsWith("WAVEds64"u8)
             && actual[48..76].SequenceEqual(expected.AsSpan(48, 28)));
        if (!recognized) throw new InvalidDataException("Этот файл не похож на исходную дорожку Fari.");
        if ((length & 1) != 0) RandomAccess.SetLength(handle, Position(frames));
        if (!actual.SequenceEqual(expected)) RandomAccess.Write(handle, expected, 0);
        RandomAccess.FlushToDisk(handle);
        return frames / (double)AudioClock.Rate;
    }

    private static void ValidateDirectory(string path)
    {
        var parent = Directory.GetParent(path) ?? throw new IOException("Не найдена папка сессии.");
        for (DirectoryInfo? directory = parent; directory != null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Папка сессии не должна быть ссылкой.");
            if (!OperatingSystem.IsWindows()) break;
        }
    }

    private static void ValidateFileAttributes(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Вместо дорожки обнаружена ссылка или устройство.");
    }

    public static void ValidateSingleLink(SafeFileHandle handle)
    {
        ValidateFileAttributes(File.GetAttributes(handle));
        if (!OperatingSystem.IsWindows()) return;
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("Не удалось проверить файл.", new Win32Exception(Marshal.GetLastWin32Error()));
        if (info.NumberOfLinks != 1) throw new IOException("У этой дорожки есть жесткая ссылка.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, LastAccess, LastWrite;
        public uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
