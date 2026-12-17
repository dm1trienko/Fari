using System.Globalization;
using static Fari.LibraryFiles;
using static Fari.LibraryMetadata;

namespace Fari;

/// <summary>
/// A v1 directory is authoritative. All returned models are snapshots. A recording
/// owns its session lock from Create through the last Save until Release.
/// </summary>
public sealed partial class RecordingLibrary : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, FileStream> leases = [];
    private readonly CancellationTokenSource lifetime = new();
    private Dictionary<Guid, Entry> entries = [], deleted = [];
    private Dictionary<Guid, RecorderFolder> folders = [];
    private string? folderRevision;
    private List<string> notices = [];
    private bool loaded, disposed, transferring, foldersReadOnly, readOnly;
    private DateTime? created;
    private long minimumFreeBytes = 64L * 1024 * 1024;

    public RecordingLibrary(string root) => Root = Normalize(root);
    public string Root { get; }
    public IReadOnlyList<RecorderSession> Sessions { get { lock (gate) return Snapshots(Live()); } }
    public IReadOnlyList<RecorderSession> TrashItems { get { lock (gate) return Snapshots(deleted.Values); } }
    public IReadOnlyList<RecorderFolder> Folders { get { lock (gate) return folders.Values.Select(f => f with { }).ToArray(); } }
    public IReadOnlyList<string> Notices { get { lock (gate) return notices.ToArray(); } }
    public bool FoldersReadOnly { get { lock (gate) return foldersReadOnly; } }
    public long MinimumFreeBytes
    {
        get { lock (gate) return minimumFreeBytes; }
        set { ArgumentOutOfRangeException.ThrowIfNegative(value); lock (gate) minimumFreeBytes = value; }
    }

    private IEnumerable<Entry> Live() => entries.Values.Where(e => e.Session.Finished && !leases.ContainsKey(e.Session.Id));
    private static RecorderSession[] Snapshots(IEnumerable<Entry> items) => items.OrderByDescending(e => e.Session.Date)
        .ThenBy(e => e.Session.Id).Select(e => e.Session.DeepCopy()).ToArray();

    private void CheckRoot()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        DirectoryAt(Root, create: !readOnly && !loaded && created is null);
        var birth = Directory.GetCreationTimeUtc(Root);
        if (created.HasValue && created.Value != birth)
            throw new IOException("Папка библиотеки изменилась. Открой библиотеку заново.");
        created = birth;
    }

    private void Ready()
    {
        if (readOnly) throw new InvalidOperationException("Библиотека открыта только для чтения.");
        CheckRoot();
        if (transferring) throw new IOException("Дождись завершения копирования библиотеки.");
        if (!loaded) Load();
    }

    public long GetFreeBytes()
    {
        lock (gate) { CheckRoot(); return FreeBytes(Root); }
    }

    private readonly record struct Location(Guid Id, string Path, bool Trash);

    private IEnumerable<Location> Locate(Action<string> invalid, bool includeTrash = true, CancellationToken ct = default,
                                         Guid? only = null)
    {
        static bool Digits(string text, int length) => text.Length == length && text.All(char.IsAsciiDigit);
        IEnumerable<string> Children(string path, Func<string, bool> match, string pattern = "*")
        {
            foreach (var child in Directory.EnumerateDirectories(path, pattern))
            {
                ct.ThrowIfCancellationRequested();
                if (!match(Path.GetFileName(child))) continue;
                try
                {
                    if ((Probe(child) & FileAttributes.Hidden) != 0) continue;
                    DirectoryAt(child);
                }
                catch (Exception ex) when (IsFileProblem(ex)) { invalid(child); continue; }
                yield return child;
            }
        }

        foreach (var trash in new[] { false, true })
        {
            if (trash && !includeTrash) yield break;
            string root = trash ? Path.Combine(Root, TrashName) : Root;
            try
            {
                if (trash && Probe(root) is null) continue;
                DirectoryAt(root);
            }
            catch (Exception ex) when (IsFileProblem(ex)) { invalid(root); continue; }
            foreach (var year in Children(root, n => Digits(n, 4)))
            foreach (var month in Children(year, n => Digits(n, 2) && int.Parse(n, CultureInfo.InvariantCulture) is >= 1 and <= 12))
            foreach (var session in Children(month, n => Guid.TryParseExact(n, "D", out _), only?.ToString("D") ?? "*"))
            {
                var name = Path.GetFileName(session);
                var id = Guid.ParseExact(name, "D");
                if (id.ToString("D") != name) { invalid(session); continue; }
                yield return new Location(id, session, trash);
            }
        }
    }

    public void Load() => Reload(false, null, false, default);
    public void LoadReadOnly(CancellationToken ct = default) => Reload(true, null, false, ct);
    internal void ReadForTools(Guid? id, bool foldersOnly, CancellationToken ct) => Reload(true, id, foldersOnly, ct);
    internal int UnreadableCount { get; private set; }

    private void Reload(bool preview, Guid? only, bool foldersOnly, CancellationToken ct)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if ((loaded || readOnly) && readOnly != preview) throw new InvalidOperationException("Открой отдельный экземпляр библиотеки.");
            readOnly = preview;
            ct.ThrowIfCancellationRequested();
            if (preview && Probe(Root) == null)
            {
                entries.Clear();
                folders.Clear();
                foldersReadOnly = false;
                UnreadableCount = 0;
                notices = ["Папка библиотеки не найдена."];
                loaded = true;
                return;
            }
            CheckRoot();
            if (transferring) throw new IOException("Дождись завершения копирования библиотеки.");
            using var catalog = preview ? null : Lease(Root, CatalogLock);
            List<string> warnings = [];
            Dictionary<Guid, RecorderFolder> nextFolders = [];
            string? revision = null;
            bool damagedFolders = false;
            try { (nextFolders, revision) = ReadFolders(); }
            catch (Exception ex) when (IsFileProblem(ex))
            {
                damagedFolders = true;
                warnings.Add("Не удалось прочитать структуру папок. Исходный файл оставлен без изменений.");
            }

            var active = entries.Where(p => leases.ContainsKey(p.Key)).ToDictionary();
            Dictionary<Guid, Entry> trash = [];
            int failed = 0, recovered = 0;
            var locations = foldersOnly ? Enumerable.Empty<Location>() :
                Locate(_ => failed++, includeTrash: !preview, ct, only);
            long bytesLeft = 256L * 1024 * 1024;
            foreach (var group in locations.GroupBy(x => x.Id))
            {
                ct.ThrowIfCancellationRequested();
                if (leases.ContainsKey(group.Key)) continue;
                if (group.Count() != 1) { failed += group.Count(); continue; }
                var location = group.First();
                try
                {
                    if (preview)
                    {
                        var manifest = Path.Combine(location.Path, Manifest);
                        if (!IsFile(manifest)) throw new FileNotFoundException();
                        bytesLeft -= new FileInfo(manifest).Length;
                        if (bytesLeft < 0) throw new InvalidOperationException("Лимит чтения метаданных превышен. Укажи идентификатор записи.");
                    }
                    var item = ReadEntry(location.Path, location.Id);
                    if (preview && !item.Session.Finished) continue;
                    string lockPath = Path.Combine(location.Path, SessionLock);
                    bool retry = !preview && !location.Trash && NeedsWaveRetry(item.Session);
                    using var claim = !item.Session.Finished || retry || IsFile(lockPath)
                        ? preview ? OpenRead(lockPath) : Lease(location.Path)
                        : null;
                    if (!item.Session.Finished || retry)
                    {
                        if (location.Trash) throw new InvalidDataException("Незавершенная запись в корзине.");
                        item = ReadEntry(location.Path, location.Id);
                        if (!item.Session.Finished) { item = Recover(item); recovered++; }
                        else if (retry && RetryWaves(item) is { } updated) { item = updated; recovered++; }
                    }
                    if (!preview) InspectTracks(item);
                    (location.Trash ? trash : active).Add(location.Id, item);
                }
                catch (InUseException) { /* Another recorder owns this session. */ }
                catch (Exception ex) when (IsFileProblem(ex)) { failed++; }
            }
            if (failed != 0) warnings.Add($"Не удалось открыть записей или папок: {failed}. Оригиналы сохранены.");
            if (recovered != 0) warnings.Add($"После прерывания восстановлено записей: {recovered}. Проверь дорожки.");
            UnreadableCount = failed;
            entries = active;
            deleted = trash;
            folders = nextFolders;
            folderRevision = revision;
            foldersReadOnly = damagedFolders;
            notices = warnings;
            loaded = true;
        }
    }

    private static Entry Get(Dictionary<Guid, Entry> index, Guid id)
    {
        if (!index.TryGetValue(id, out var item)) throw new FileNotFoundException("Запись не найдена в библиотеке.");
        DirectoryAt(item.Directory);
        return item;
    }

    private static void VerifyRevision(Entry entry)
    {
        string path = Path.Combine(entry.Directory, Manifest);
        if (Fingerprint(Read(path, ManifestLimit)) != entry.Hash)
            throw new IOException("Запись изменилась в другом окне. Обнови библиотеку.");
    }

    public string DirectoryFor(Guid id)
    {
        lock (gate) { CheckRoot(); return Get(entries, id).Directory; }
    }

    /// <summary>For revealing an item in Explorer. This never deletes or recycles anything.</summary>
    public string TrashDirectoryFor(Guid id)
    {
        lock (gate)
        {
            CheckRoot();
            var item = Get(deleted, id);
            if (!item.Session.Finished || !Inside(item.Directory, Path.Combine(Root, TrashName)) ||
                Path.GetFileName(item.Directory) != id.ToString("D"))
                throw new InvalidDataException("Проверь путь к записи в корзине.");
            VerifyRevision(item);
            return item.Directory;
        }
    }

    public RecorderSession? Session(Guid id)
    {
        lock (gate)
        {
            return entries.TryGetValue(id, out var item) && item.Session.Finished && !leases.ContainsKey(id)
                ? item.Session.DeepCopy() : null;
        }
    }

    public RecorderSession Update(Guid id, Action<RecorderSession> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            Ready();
            var item = Session(id) ?? throw new FileNotFoundException("Запись не найдена или еще не завершена.");
            var previous = entries[id];
            change(item);
            if (item.Id != id || !item.Finished || !entries.TryGetValue(id, out var current) || !ReferenceEquals(previous, current))
                throw new InvalidOperationException("Во время редактирования изменилась запись.");
            Save(item);
            return entries[id].Session.DeepCopy();
        }
    }

    public string Create(RecorderSession session)
    {
        lock (gate)
        {
            Ready();
            Validate(session, session.Id);
            using var catalog = Lease(Root, CatalogLock);
            CheckFolder(session.FolderId);
            if (entries.ContainsKey(session.Id) || deleted.ContainsKey(session.Id) ||
                Locate(_ => { }, only: session.Id).Any())
                throw new IOException("Запись с таким идентификатором уже существует.");
            if (minimumFreeBytes > 0 && FreeBytes(Root) < minimumFreeBytes)
                throw new IOException("Недостаточно места для записи. Освободи место или выбери другой диск.");

            var date = session.Date.ToLocalTime();
            string month = Path.Combine(Root, date.ToString("yyyy", CultureInfo.InvariantCulture),
                                        date.ToString("MM", CultureInfo.InvariantCulture));
            DirectoryAt(month, create: true);
            string path = Path.Combine(month, session.Id.ToString("D"));
            if (Probe(path) != null) throw new IOException("Папка записи уже существует.");
            var stage = Path.Combine(month, $".creating-{Guid.NewGuid():N}");
            DirectoryAt(stage, create: true);
            Entry item;
            try
            {
                item = Persist(stage, session, initial: true);
                Directory.Move(stage, path);
            }
            catch
            {
                foreach (var name in Sidecars.Append(Manifest)) TryDeleteFile(Path.Combine(stage, name));
                TryDeleteDirectory(stage);
                throw;
            }
            leases.Add(session.Id, Lease(path));
            entries.Add(session.Id, item with { Directory = path });
            return path;
        }
    }

    public void Save(RecorderSession session)
    {
        lock (gate)
        {
            Ready();
            Validate(session, session.Id);
            var prior = Get(entries, session.Id);
            bool recording = leases.ContainsKey(session.Id);
            bool changesFolder = prior.Session.FolderId != session.FolderId;
            if (!recording && !session.Finished) throw new IOException("Нельзя возобновить завершенную запись.");
            // Frequent recording checkpoints only need the session lease.
            // Folder changes must also serialize against deletion in another window.
            using var catalog = recording && !changesFolder ? null : Lease(Root, CatalogLock);
            using var claim = recording ? null : Lease(prior.Directory);
            VerifyRevision(prior);
            if (changesFolder) CheckFolder(session.FolderId);
            foreach (var track in session.Tracks)
                _ = IsFile(Path.Combine(prior.Directory, track.File));
            entries[session.Id] = Persist(prior.Directory, session);
        }
    }

    public void Release(Guid id)
    {
        lock (gate)
        {
            if (!leases.Remove(id, out var lease)) return;
            lease.Dispose();
            if (entries.TryGetValue(id, out var entry) && !entry.Session.Finished) entries.Remove(id);
        }
    }

    public void AbandonEmpty(Guid id)
    {
        lock (gate)
        {
            if (!leases.ContainsKey(id)) return;
            Ready();
            using var catalog = Lease(Root, CatalogLock);
            var item = Get(entries, id);
            if (item.Session.Finished || Directory.EnumerateFileSystemEntries(item.Directory)
                .Any(p => Path.GetFileName(p) is not (SessionLock or Manifest))) return;
            VerifyRevision(item);
            Release(id);
            TryDeleteFile(Path.Combine(item.Directory, Manifest));
            TryDeleteFile(Path.Combine(item.Directory, SessionLock));
            TryDeleteDirectory(item.Directory);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            lifetime.Dispose();
            foreach (var lease in leases.Values) lease.Dispose();
            leases.Clear();
        }
    }
}
