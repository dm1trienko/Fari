using System.Security.Cryptography;
using static Fari.LibraryFiles;
using static Fari.LibraryMetadata;

namespace Fari;

public sealed partial class RecordingLibrary
{
    private readonly record struct FileStamp(long Size, DateTime Created, DateTime Modified, string? ExpectedHash);
    private static FileStamp Stamp(string path, string? expectedHash)
    {
        if (!IsFile(path)) throw new FileNotFoundException("Не найден обязательный файл библиотеки.", path);
        var file = new FileInfo(path);
        if ((file.Attributes & FileAttributes.Hidden) != 0) throw new InvalidDataException("Проверь скрытый файл библиотеки.");
        return new FileStamp(file.Length, file.CreationTimeUtc, file.LastWriteTimeUtc, expectedHash);
    }

    // Only the archive allowlist is transferred, including the reversible trash.
    // Unknown files, caches, indexes, helper locks and unrelated directories stay put.
    private Dictionary<string, FileStamp> Inventory(CancellationToken ct)
    {
        Dictionary<string, FileStamp> files = new(StringComparer.Ordinal);
        void Add(string path, string? hash = null, long size = 0)
        {
            ct.ThrowIfCancellationRequested();
            var stamp = Stamp(path, hash);
            if (size > 0 && stamp.Size != size) throw new InvalidDataException("Размер дорожки не совпадает с записью.");
            files.Add(Path.GetRelativePath(Root, path), stamp);
        }
        var (_, revision) = ReadFolders();
        if (revision != null) Add(Path.Combine(Root, FolderFile), revision);
        HashSet<Guid> seen = [];
        foreach (var location in Locate(_ => throw new InvalidDataException("Проверь папки записей перед копированием."), ct: ct))
        {
            var directory = location.Path;
            string manifest = Path.Combine(directory, Manifest);
            if (!IsFile(manifest) && !IsFile(Path.Combine(directory, SessionLock))) continue;
            if (!seen.Add(location.Id)) throw new InvalidDataException("В библиотеке есть дубликат записи.");
            // Do not create a lock in an imported Mac archive.
            using var claim = IsFile(Path.Combine(directory, SessionLock)) ? OpenRead(Path.Combine(directory, SessionLock)) : null;
            var item = ReadEntry(directory, location.Id);
            if (!item.Session.Finished) throw new IOException("Сначала заверши запись или восстанови ее, открыв библиотеку заново.");
            Add(manifest, item.Hash);
            foreach (var track in item.Session.Tracks)
            {
                string audio = Path.Combine(directory, track.File);
                Add(audio, track.Sha256, track.Bytes);
                if (new FileInfo(audio).Length == 0) throw new InvalidDataException("В библиотеке есть пустая дорожка.");
                string wav = Path.Combine(directory, track.Source.Filename);
                if (track.File != track.Source.Filename && IsFile(wav)) Add(wav);
            }
            foreach (string name in Sidecars)
            {
                var path = Path.Combine(directory, name);
                if (IsFile(path)) Add(path);
            }
        }
        return files;
    }

    public async Task<string> CopyToAsync(string destination, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string target = Normalize(destination);
        string parent = Path.GetDirectoryName(target)!;
        DirectoryAt(parent);
        if (Inside(target, Root) || Path.GetFileName(target).StartsWith('.'))
            throw new IOException("Выбери новую папку за пределами исходной библиотеки.");
        if (Probe(target) != null) throw new IOException("Это имя уже занято. Выбери новую папку.");
        CancellationTokenSource owner;
        lock (gate)
        {
            Ready();
            if (leases.Count != 0) throw new IOException("Сначала заверши запись.");
            owner = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            transferring = true;
        }
        try
        {
            return await Task.Run(() => Transfer(target, parent, progress, owner.Token), owner.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (gate) transferring = false;
            owner.Dispose();
        }
    }

    private string Transfer(string target, string parent, IProgress<double>? progress, CancellationToken ct)
    {
        using var catalog = Lease(Root, CatalogLock);
        progress?.Report(0);
        ct.ThrowIfCancellationRequested();
        var plan = Inventory(ct);
        var changed = new IOException("Во время копирования файлы изменились. Обнови библиотеку и попробуй снова.");
        double total = plan.Values.Sum(s => (double)s.Size);
        if (FreeBytes(parent) < total) throw new IOException("На диске не хватает места для копии.");
        var parentCreated = Directory.GetCreationTimeUtc(parent);
        string stage = Path.Combine(parent, $".fari-transfer-{Guid.NewGuid():N}");
        if (Probe(stage) != null) throw new IOException("Не удалось создать временную папку.");
        DirectoryAt(stage, create: true);
        Dictionary<string, DateTime> directories = new(StringComparer.Ordinal) { [stage] = Directory.GetCreationTimeUtc(stage) };
        Dictionary<string, FileStamp> outputs = new(StringComparer.Ordinal);
        bool published = false;
        var buffer = new byte[1024 * 1024];
        double done = 0, last = 0;

        string StreamHash(FileStream input, FileStream? output, long size)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long left = size;
            if (input.Length != size) throw changed;
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                int count = input.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (count == 0) throw changed;
                hash.AppendData(buffer, 0, count);
                output?.Write(buffer, 0, count);
                left -= count;
                done += count;
                double fraction = 0.99 * done / Math.Max(1, total * 2);
                if (fraction >= last + 0.001) { progress?.Report(fraction); last = fraction; }
            }
            ct.ThrowIfCancellationRequested();
            if (input.Length != size) throw changed;
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        try
        {
            foreach (var (relative, stamp) in plan.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                string source = Path.Combine(Root, relative), copy = Path.Combine(stage, relative);
                if (!Inside(source, Root) || !Inside(copy, stage)) throw changed;
                DirectoryAt(Path.GetDirectoryName(source)!);
                if (Stamp(source, stamp.ExpectedHash) != stamp) throw changed;
                string folder = stage;
                foreach (string part in relative.Split(Path.DirectorySeparatorChar).SkipLast(1))
                {
                    folder = Path.Combine(folder, part);
                    if (directories.ContainsKey(folder)) continue;
                    if (Probe(folder) != null) throw changed;
                    DirectoryAt(folder, create: true);
                    directories.Add(folder, Directory.GetCreationTimeUtc(folder));
                }
                DirectoryAt(folder);
                using var input = OpenRead(source);
                string hash;
                using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    outputs.Add(copy, new FileStamp(0, File.GetCreationTimeUtc(output.SafeFileHandle), default, null));
                    hash = StreamHash(input, output, stamp.Size);
                    output.Flush(flushToDisk: true);
                }
                if (stamp.ExpectedHash != null && !string.Equals(hash, stamp.ExpectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Исходный файл не прошел проверку контрольной суммы.");
                using var check = OpenRead(copy);
                var saved = Stamp(copy, hash);
                if (saved.Created != outputs[copy].Created || saved.Size != stamp.Size ||
                    StreamHash(check, null, saved.Size) != hash || Stamp(copy, hash) != saved)
                    throw new IOException("Копия не прошла проверку. Исходная библиотека сохранена.");
                outputs[copy] = saved;
            }

            var final = Inventory(ct);
            if (final.Count != plan.Count || plan.Any(p => !final.TryGetValue(p.Key, out var stamp) || stamp != p.Value))
                throw changed;
            foreach (var (directory, date) in directories)
            {
                ct.ThrowIfCancellationRequested();
                DirectoryAt(directory);
                if (date != Directory.GetCreationTimeUtc(directory)) throw changed;
                foreach (var file in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (directories.ContainsKey(file)) continue;
                    if (!outputs.TryGetValue(file, out var stamp) || Stamp(file, stamp.ExpectedHash) != stamp) throw changed;
                }
            }
            if (outputs.Any(p => !IsFile(p.Key))) throw changed;
            DirectoryAt(parent);
            if (Directory.GetCreationTimeUtc(parent) != parentCreated || Directory.GetCreationTimeUtc(Root) != created) throw changed;
            if (Probe(target) != null) throw new IOException("Пока шло копирование, выбранное имя заняли.");
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage, target);
            published = true;
            progress?.Report(1);
            return target;
        }
        finally
        {
            if (!published)
            {
                // Remove only files created by this transfer. Never recurse
                // into a directory another process may have substituted.
                foreach (var (file, stamp) in outputs) TryDeleteFile(file, stamp.Created);
                foreach (var (directory, date) in directories.OrderByDescending(p => p.Key.Length))
                    TryDeleteDirectory(directory, date);
            }
        }
    }
}
