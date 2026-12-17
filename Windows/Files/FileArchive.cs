using System.Text.Json.Serialization;

namespace Fari;

public enum FilePhase { Waiting, Running, Done, Failed, Cancelled, Interrupted }

/// A single, independently recoverable history/queue row. Paths to ordinary
/// imports are read-only references. Managed audio always derives from Id.
public sealed record FileTranscript
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset Created { get; init; } = DateTimeOffset.Now;
    public string Name { get; init; } = "";
    public string Model { get; init; } = "";
    public string? Source { get; init; }
    public string? Origin { get; init; }
    public bool Dictation { get; init; }
    public bool Speakers { get; init; }
    public bool InQueue { get; init; } = true;
    public FilePhase Phase { get; init; }
    public string? Error { get; init; }
    public string Text { get; init; } = "";
    public string? Revision { get; init; }
    public RecorderPhrase[] Phrases { get; init; } = [];
    public AudioStamp? Audio { get; init; }
    public bool Retained { get; init; }
    [JsonIgnore] public bool Ready => Phase == FilePhase.Done;
    [JsonIgnore] public bool Active => Phase is FilePhase.Running or FilePhase.Waiting;
    [JsonIgnore] public string Status => Phase switch
    {
        FilePhase.Waiting => "В очереди", FilePhase.Running => "Расшифровка",
        FilePhase.Done => "Готово", FilePhase.Cancelled => "Остановлено",
        FilePhase.Interrupted => "Прервано", _ => "Ошибка"
    };
}

public sealed record AudioStamp(long Bytes, long Created, long Modified)
{
    internal static AudioStamp Inspect(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("Звук диктовки недоступен.");
        return new(file.Length, file.CreationTimeUtc.Ticks, file.LastWriteTimeUtc.Ticks);
    }
}

internal sealed class FileArchive
{
    internal const string SaveWarning = "Текст готов. Записать его в историю не удалось.";
    private readonly string records;
    private readonly string dictations;
    private readonly Action<string> alert;
    private const int Limit = 128 * 1024 * 1024;
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public FileArchive(string root, Action<string> alert)
    {
        this.alert = alert;
        records = Path.GetFullPath(Path.Combine(root, "Transcripts"));
        dictations = Path.GetFullPath(Path.Combine(root, "Dictations"));
    }

    private static void CheckFolder(string folder)
    {
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Папка истории не должна быть ссылкой.");
    }

    private string Manifest(Guid id) => Path.Combine(records, $"{id:D}.json");
    private string Wave(Guid id) => Path.Combine(dictations, $"{id:D}.wav");

    public string Resolve(FileTranscript row)
    {
        if (!row.Dictation) return MediaTools.FileInput(row.Source ?? "");
        if (row.Audio is null) throw new IOException("Аудиозапись не сохранена.");
        CheckFolder(dictations);
        string file = Wave(row.Id);
        if (AudioStamp.Inspect(file) != row.Audio) throw new IOException("Файл диктовки изменился.");
        return file;
    }

    // Only the recorder's own folder, exact filename, header and closed file
    // are eligible for recovery or cleanup. Never trust a path from JSON.
    public (Guid Id, AudioStamp Stamp) Managed(string file)
    {
        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out Guid id) ||
            !string.Equals(Path.GetFullPath(file), Wave(id), Comparison))
            throw new IOException("Файл вне папки диктовок оставлен без изменений.");
        CheckFolder(dictations);
        string path = Wave(id);
        if (RecordingWav.Repair(path) <= 0) throw new IOException("В диктовке нет звука.");
        return (id, AudioStamp.Inspect(path));
    }

    public void RemoveWave(FileTranscript row)
    {
        if (!row.Dictation || row.Audio is null || !File.Exists(Wave(row.Id))) return;
        string path = Resolve(row);
        if (Managed(path).Stamp != row.Audio) throw new IOException("Звук изменился и оставлен на диске.");
        File.Delete(path);
    }

    public void Delete(FileTranscript row)
    {
        if (row.Dictation && (!row.Ready || row.Retained)) RemoveWave(row);
        if (!Directory.Exists(records)) return;
        CheckFolder(records);
        File.Delete(Manifest(row.Id));
    }

    public void Save(FileTranscript row)
    {
        string part = Prepare(row);
        try { Commit(row.Id, part); }
        finally { Clean(part); }
    }

    // Console processes only append independent finished rows. They must never
    // run dictation recovery or replace an existing entry from another process.
    internal void AppendExternal(string origin, string path, string model, bool speakers,
        string text, IReadOnlyList<RecorderPhrase> phrases, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (phrases.Count == 0 || string.IsNullOrWhiteSpace(text)) return;
        var row = new FileTranscript {
            Origin = origin, Source = path, Name = Path.GetFileName(path), Model = model, Speakers = speakers,
            Phase = FilePhase.Done, InQueue = false, Text = text, Phrases = phrases.ToArray()
        };
        if (!External(row) || row.Phrases.Any(p => !ValidPhrase(p)))
            throw new InvalidDataException("Проверь данные расшифровки.");
        LibraryFiles.DirectoryAt(records, create: true);
        string part = Prepare(row);
        try
        {
            LibraryFiles.DirectoryAt(records);
            token.ThrowIfCancellationRequested();
            File.Move(part, Manifest(row.Id), overwrite: false);
        }
        catch { Clean(part); throw; }
    }

    internal static bool ValidPhrase(RecorderPhrase? p) => p?.Text != null &&
        double.IsFinite(p.Start) && double.IsFinite(p.End) && p.Start >= 0 && p.End >= p.Start && p.End <= 999999999;

    // Validate the shape, never open an input path from a history manifest.
    // A console result cannot be a queue job or own a dictation WAV.
    private static bool External(FileTranscript row) =>
        row is { Origin: "cli" or "mcp", Ready: true, InQueue: false, Dictation: false, Error: null,
            Retained: false, Audio: null, Phrases.Length: > 0, Source: not null } &&
        !string.IsNullOrWhiteSpace(row.Model) && !string.IsNullOrWhiteSpace(row.Text) &&
        !row.Source.StartsWith(@"\\", StringComparison.Ordinal) && !row.Source.StartsWith("//", StringComparison.Ordinal) &&
        Path.IsPathFullyQualified(row.Source) && Path.GetFileName(LibraryFiles.Normalize(row.Source)) == row.Name &&
        MediaTools.Supported(row.Source) && row.Phrases.All(p => !string.IsNullOrWhiteSpace(p?.Text));

    private static FileTranscript ReadRow(string file, Guid id)
    {
        var row = RecorderCodec.Deserialize<FileTranscript>(LibraryFiles.Read(file, Limit));
        if (row.Id != id || string.IsNullOrEmpty(row.Name) || row.Text is null || row.Model is null ||
            (row.Ready && string.IsNullOrWhiteSpace(row.Text)) ||
            (row.Dictation ? row.Source != null : row.Source == null || row.Audio != null) ||
            !Enum.IsDefined(row.Phase) || row.Phrases is null || row.Phrases.Any(p => !ValidPhrase(p)) ||
            (row.Origin != null && !External(row)))
            throw new InvalidDataException();
        return row;
    }

    // Read only previously unseen manifests. A new transcript is published by
    // rename, so a partially written .part file cannot enter the UI.
    internal List<FileTranscript> ReadExternal(IReadOnlySet<Guid> known)
    {
        var fresh = new List<FileTranscript>();
        if (!Directory.Exists(records)) return fresh;
        LibraryFiles.DirectoryAt(records);
        foreach (var file in Directory.EnumerateFiles(records, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var id) ||
                known.Contains(id) || !string.Equals(file, Manifest(id), StringComparison.Ordinal)) continue;
            try
            {
                var row = ReadRow(file, id);
                if (row.Origin != null) fresh.Add(row);
            }
            // A concurrent delete can race enumeration. Malformed files are
            // reported once by Load at startup, not on every window activation.
            catch (Exception ex) when (LibraryFiles.IsFileProblem(ex)) { }
        }
        return fresh;
    }

    // Slow serialization and flushing of long transcripts runs on the worker.
    // Publication happens after a final cancellation check on the UI thread.
    public string Prepare(FileTranscript row)
    {
        Directory.CreateDirectory(records);
        CheckFolder(records);
        string part = Path.Combine(records, $".{Guid.NewGuid():N}.part");
        byte[] bytes = RecorderCodec.Serialize(row);
        if (bytes.Length > Limit) throw new IOException("Расшифровка слишком большая для истории.");
        var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                output.Write(bytes);
                output.Flush(true);
            }
            return part;
        }
        catch { Clean(part); throw; }
    }

    public void Commit(Guid id, string part)
    {
        CheckFolder(records);
        File.Move(part, Manifest(id), true);
    }

    // An automatic style result can return after a manual edit, a deletion
    // or an external update. Compare the original on disk before publishing.
    public bool Matches(FileTranscript before)
    {
        CheckFolder(records);
        var source = new FileInfo(Manifest(before.Id));
        if (!source.Exists || (source.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        var original = RecorderCodec.Serialize(before);
        return source.Length == original.Length && File.ReadAllBytes(source.FullName).AsSpan().SequenceEqual(original);
    }

    internal static void Clean(string part)
    {
        try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public List<FileTranscript> Load(string model)
    {
        var rows = new List<FileTranscript>();
        var reserved = new HashSet<Guid>();
        int unreadable = 0;
        if (Directory.Exists(records))
        {
            CheckFolder(records);
            foreach (string file in Directory.EnumerateFiles(records, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out Guid id) ||
                    !reserved.Add(id)) continue;
                try
                {
                    var row = ReadRow(file, id);
                    // No task or potentially private source is opened just because the app restarted.
                    if (row.Active) row = row with { Phase = FilePhase.Interrupted, Error = "Задание не завершилось. Его можно повторить." };
                    rows.Add(row);
                    if (row.Dictation && row.Ready && !row.Retained && row.Audio != null && File.Exists(Wave(id)))
                        RemoveWave(row);
                }
                catch (Exception) { unreadable++; }
            }
        }
        if (Directory.Exists(dictations))
        {
            string[] audioFiles;
            try { CheckFolder(dictations); audioFiles = Directory.GetFiles(dictations, "*.wav"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                alert("Не удалось открыть папку диктовок. " + ex.Message);
                audioFiles = [];
            }
            foreach (string file in audioFiles)
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out Guid id) ||
                    reserved.Contains(id)) continue;
                try
                {
                    var audio = Managed(file);
                    var row = new FileTranscript {
                        Id = id, Dictation = true, Audio = audio.Stamp, Name = "Диктовка", Model = model,
                        Created = File.GetCreationTimeUtc(file), Phase = FilePhase.Interrupted,
                        Error = "Fari закрылась до завершения диктовки. Звук восстановлен."
                    };
                    rows.Add(row);
                    Save(row);
                }
                catch (Exception) { unreadable++; }
            }
        }
        if (unreadable > 0) alert($"Некоторые файлы истории не открылись ({unreadable}). Они оставлены на диске.");
        return rows.OrderBy(x => x.Created).ToList();
    }

    public bool ProtectedPath(string file)
    {
        string path = Path.GetFullPath(file);
        string? directory = Path.GetDirectoryName(path);
        if (directory != null && File.Exists(Path.Combine(directory, "session.json")) &&
            (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out _) ||
             new[] { "session.json", "transcript.txt", "transcript.json" }.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)))
            return true;
        return new[] { records, dictations }.Any(dir => path.StartsWith(dir + Path.DirectorySeparatorChar, Comparison));
    }
}
