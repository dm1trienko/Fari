using System.Security.Cryptography;
using System.Text.Json;

namespace Fari;

/// <summary>Filesystem primitives shared by the library, recovery and verified copy.</summary>
internal static class LibraryFiles
{
    internal const int ManifestLimit = 64 * 1024 * 1024;
    internal const int FolderLimit = 8 * 1024 * 1024;
    internal const string Manifest = "session.json";
    internal const string FolderFile = "folders.json";
    internal const string SessionLock = ".recording.lock";
    internal const string CatalogLock = ".fari-library.lock";
    internal const string TrashName = ".fari-trash";
    internal static readonly string[] Sidecars = ["transcript.json", "transcript.txt"];

    internal static bool IsFileProblem(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or JsonException or ArgumentException or NotSupportedException;

    // macOS maps its temporary-directory aliases to /private even on a fresh
    // install. Only these two system ancestors are exempt from the link check.
    private static string SystemPath(string path) => OperatingSystem.IsMacOS() &&
        (path is "/tmp" or "/var" || path.StartsWith("/var/", StringComparison.Ordinal) ||
        path.StartsWith("/tmp/", StringComparison.Ordinal)) ? "/private" + path : path;

    internal static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.IndexOfAny(['\0', '\n', '\r']) >= 0 ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("Выбери обычную папку с полным путем.");
        var root = Path.GetPathRoot(path)!;
        foreach (var part in path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') || part.Contains(':'))
                throw new ArgumentException("В пути библиотеки есть недопустимое имя.");
            if (OperatingSystem.IsWindows())
            {
                var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
                if (stem is "CON" or "NUL" or "PRN" or "AUX" ||
                    stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                          stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(stem[3]))
                    throw new ArgumentException("Выбери другое имя папки.");
            }
        }
        var result = SystemPath(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        if (Path.GetDirectoryName(result) is null)
            throw new ArgumentException("Выбери отдельную папку внутри диска.");
        return result;
    }

    internal static bool Inside(string path, string root) =>
        string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static FileAttributes? Probe(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("Ссылка или специальный файл внутри библиотеки. Проверь путь.");
            return attributes;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (new FileInfo(path).LinkTarget != null)
                throw new InvalidDataException("В библиотеке обнаружена ссылка на недоступный путь.");
            return null;
        }
    }

    internal static bool IsFile(string path)
    {
        var attrs = Probe(path);
        if (attrs is null) return false;
        if ((attrs & FileAttributes.Directory) != 0) throw new InvalidDataException("Вместо файла обнаружена папка.");
        return true;
    }

    internal static void DirectoryAt(string path, bool create = false)
    {
        var chain = new Stack<string>();
        for (var entry = new DirectoryInfo(SystemPath(path)); entry != null; entry = entry.Parent)
            chain.Push(entry.FullName);
        foreach (var item in chain)
        {
            var attributes = Probe(item);
            if (attributes == null && create)
            {
                Directory.CreateDirectory(item);
                attributes = Probe(item);
            }
            if (attributes == null || (attributes & FileAttributes.Directory) == 0)
                throw new DirectoryNotFoundException("Папка библиотеки недоступна. Проверь подключение диска.");
        }
    }

    internal static FileStream OpenRead(string path, bool allowReplace = true)
    {
        if (!IsFile(path)) throw new FileNotFoundException("Файл записи не найден.", path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, allowReplace ? FileShare.Read | FileShare.Delete : FileShare.Read,
                                    64 * 1024, FileOptions.SequentialScan);
        try
        {
            RecordingWav.ValidateSingleLink(stream.SafeFileHandle);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static byte[] Read(string path, int limit)
    {
        DirectoryAt(Path.GetDirectoryName(path)!);
        using var file = OpenRead(path);
        long length = file.Length;
        if (length <= 0 || length > limit) throw new InvalidDataException("Неверный размер файла с метаданными.");
        var result = GC.AllocateUninitializedArray<byte>((int)length);
        file.ReadExactly(result);
        if (file.Length != length) throw new IOException("Библиотека изменилась во время чтения.");
        return result;
    }

    internal sealed class InUseException(IOException inner)
        : IOException("Библиотека или запись занята другим процессом.", inner);

    internal static FileStream Lease(string directory, string name = SessionLock)
    {
        DirectoryAt(directory);
        var path = Path.Combine(directory, name);
        _ = IsFile(path);
        FileStream stream;
        try { stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new InUseException(ex); }
        try
        {
            RecordingWav.ValidateSingleLink(stream.SafeFileHandle);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static void WriteAtomic(string path, ReadOnlySpan<byte> contents, bool overwrite = true)
    {
        var directory = Path.GetDirectoryName(path)!;
        DirectoryAt(directory);
        var replacing = IsFile(path);
        if (!overwrite && replacing) throw new IOException("Этот файл уже существует.");
        var temp = Path.Combine(directory, $".fari-{Guid.NewGuid():N}.tmp");
        bool owned = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                file.Write(contents);
                file.Flush(flushToDisk: true);
            }
            DirectoryAt(directory);
            if (IsFile(path) != replacing) throw new IOException("Файл изменился в другом окне.");
            File.Move(temp, path, overwrite: replacing);
            owned = false;
        }
        finally
        {
            if (owned) TryDeleteFile(temp);
        }
    }

    internal static void TryDeleteFile(string path, DateTime? creationTime = null)
    {
        try
        {
            DirectoryAt(Path.GetDirectoryName(path)!);
            if (IsFile(path) && (!creationTime.HasValue || File.GetCreationTimeUtc(path) == creationTime))
                File.Delete(path);
        }
        catch (Exception ex) when (IsFileProblem(ex)) { }
    }

    internal static void TryDeleteDirectory(string path, DateTime? creationTime = null)
    {
        try
        {
            DirectoryAt(path);
            if (!creationTime.HasValue || Directory.GetCreationTimeUtc(path) == creationTime)
                Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (IsFileProblem(ex)) { }
    }

    internal static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static string Hash(string path)
    {
        using var input = OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    internal static long FreeBytes(string path)
    {
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (!OperatingSystem.IsWindows())
        {
            drive = DriveInfo.GetDrives().Where(d => d.IsReady &&
                    (d.Name == "/" || path.StartsWith(Path.TrimEndingDirectorySeparator(d.Name) + "/", StringComparison.Ordinal)))
                .MaxBy(d => d.Name.Length) ?? drive;
        }
        return drive.AvailableFreeSpace;
    }
}
