namespace Fari;

/// <summary>Shared validation for explicitly supplied CLI and MCP media inputs.</summary>
public static class LocalMediaFile
{
    public const long MaxBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>Hold this read handle until processing finishes. On Windows this also prevents replacement.</summary>
    public static FileStream Open(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 32767 || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
            OperatingSystem.IsWindows() && (!char.IsAsciiLetter(path[0]) || path[1] != ':') ||
            !MediaTools.Supported(path))
            throw new InvalidDataException("Укажи полный путь к локальному аудио или видеофайлу.");
        path = LibraryFiles.Normalize(path);
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType is not
            (DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom))
            throw new InvalidDataException("Выбери файл на локальном диске.");
        LibraryFiles.DirectoryAt(Path.GetDirectoryName(path)!);
        if (!LibraryFiles.IsFile(path) || (File.GetAttributes(path) & FileAttributes.Offline) != 0 ||
            new FileInfo(path).Length is <= 0 or > MaxBytes)
            throw new InvalidDataException("Проверь, что файл существует, не пуст и не превышает 8 ГиБ.");
        var input = LibraryFiles.OpenRead(path, allowReplace: false);
        try
        {
            if (input.Length <= 0 || input.Length > MaxBytes)
                throw new InvalidDataException("Медиафайл должен быть непустым и не больше 8 ГиБ.");
            return input;
        }
        catch { input.Dispose(); throw; }
    }
}
