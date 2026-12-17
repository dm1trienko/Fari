using System.Globalization;
using System.Text;
using System.Text.Json;
using static Fari.LibraryFiles;
using static Fari.LibraryMetadata;

namespace Fari;

public sealed partial class RecordingLibrary
{
    private static void ValidateFolders(Dictionary<Guid, RecorderFolder> tree)
    {
        var siblings = new HashSet<(Guid?, string)>();
        HashSet<Guid> complete = [];
        foreach (var folder in tree.Values)
        {
            if (string.IsNullOrWhiteSpace(folder.Name) || folder.Id == Guid.Empty)
                throw new InvalidDataException("Укажи название папки.");
            string name = folder.Name.Normalize().Trim().ToUpperInvariant();
            if (!siblings.Add((folder.ParentId, name))) throw new InvalidDataException("Здесь уже есть папка с таким названием.");
            HashSet<Guid> path = [];
            for (Guid? current = folder.Id; current is Guid id && !complete.Contains(id);)
            {
                if (!path.Add(id)) throw new InvalidDataException("Нельзя переместить папку внутрь нее самой.");
                if (!tree.TryGetValue(id, out var item)) throw new InvalidDataException("Родительская папка не найдена.");
                current = item.ParentId;
            }
            complete.UnionWith(path);
        }
    }

    private (Dictionary<Guid, RecorderFolder>, string?) ReadFolders()
    {
        string path = Path.Combine(Root, FolderFile);
        if (!IsFile(path)) return ([], null);
        var bytes = Read(path, FolderLimit);
        using var doc = JsonDocument.Parse(bytes, StrictJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Проверь файл папок.");
        foreach (var value in doc.RootElement.EnumerateArray()) Require(value, "id", "name");
        var result = RecorderCodec.Deserialize<List<RecorderFolder>>(bytes).ToDictionary(f => f.Id);
        ValidateFolders(result);
        return (result, Fingerprint(bytes));
    }

    private void CheckFolderRevision()
    {
        if (foldersReadOnly) throw new InvalidDataException("Не удалось прочитать папки. Их файл оставлен без изменений.");
        string path = Path.Combine(Root, FolderFile);
        string? revision = IsFile(path) ? Fingerprint(Read(path, FolderLimit)) : null;
        if (revision != folderRevision) throw new IOException("Структура папок изменилась в другом окне. Обнови библиотеку.");
    }

    private void CheckFolder(Guid? id)
    {
        if (id == null) return;
        CheckFolderRevision();
        if (!folders.ContainsKey(id.Value)) throw new InvalidDataException("Папка не найдена в библиотеке.");
    }

    private void CommitFolders(Dictionary<Guid, RecorderFolder> next)
    {
        ValidateFolders(next);
        var bytes = RecorderCodec.Serialize(next.Values.ToArray());
        if (bytes.Length > FolderLimit) throw new InvalidDataException("Слишком большой файл с данными папок.");
        CheckFolderRevision();
        WriteAtomic(Path.Combine(Root, FolderFile), bytes);
        folderRevision = Fingerprint(bytes);
        folders = next;
    }

    public void SetFolder(RecorderFolder folder)
    {
        lock (gate)
        {
            Ready();
            using var catalog = Lease(Root, CatalogLock);
            string name = (folder.Name ?? "").ReplaceLineEndings(" ").Trim();
            var next = new Dictionary<Guid, RecorderFolder>(folders) { [folder.Id] = folder with { Name = name } };
            CommitFolders(next);
        }
    }

    public void RemoveFolder(Guid id)
    {
        lock (gate)
        {
            Ready();
            using var catalog = Lease(Root, CatalogLock);
            CheckFolder(id);
            if (folders.Values.Any(f => f.ParentId == id))
                throw new InvalidDataException("Сначала перенеси вложенные папки.");
            // Other windows may have created recordings after this view was loaded.
            foreach (var location in Locate(_ => throw new InvalidDataException("Не удалось проверить содержимое папки.")))
            {
                if (ReadEntry(location.Path, location.Id).Session.FolderId == id)
                    throw new InvalidDataException(location.Trash
                        ? "В корзине есть запись из этой папки. Сначала восстанови ее и перенеси."
                        : "Сначала перенеси записи из этой папки.");
            }
            var next = new Dictionary<Guid, RecorderFolder>(folders);
            next.Remove(id);
            CommitFolders(next);
        }
    }

    private IEnumerable<RecorderFolder> Ancestors(Guid? id)
    {
        while (id.HasValue && folders.TryGetValue(id.Value, out var folder))
        {
            yield return folder;
            id = folder.ParentId;
        }
    }

    public string FolderPath(Guid? id)
    {
        lock (gate)
        {
            var path = string.Join(" / ", Ancestors(id).Reverse().Select(f => f.Name));
            return path.Length == 0 ? "Без папки" : path;
        }
    }

    private static string Fold(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) builder.Append(char.ToLowerInvariant(ch));
        return builder.ToString();
    }

    private bool Matches(RecorderSession session, string[] terms, Guid? folderId)
    {
        if (folderId.HasValue && !Ancestors(session.FolderId).Any(f => f.Id == folderId)) return false;
        if (terms.Length == 0) return true;
        var mode = session.Mode switch { RecorderMode.Voice => "Диктофон", RecorderMode.Conversation => "Разговор", _ => "Своя схема" };
        var day = session.Date.ToLocalTime();
        var parts = new[] { session.Title, session.Notes, mode, FolderPath(session.FolderId),
                            day.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
                            day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
            .Concat(session.Tracks.Select(t => t.Source.Name)).Concat(session.Bookmarks.Select(b => b.Title))
            .Concat(session.Phrases.Select(p => p.Text)).Concat(session.Events.Select(e => e.Message));
        string searchable = Fold(string.Join(' ', parts));
        return terms.All(term => searchable.Contains(term, StringComparison.Ordinal));
    }

    public IReadOnlyList<RecorderSession> Search(string query, Guid? folderId = null)
    {
        var terms = Fold(query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        lock (gate) return Snapshots(Live().Where(item => Matches(item.Session, terms, folderId)));
    }

    /// <summary>A preview only. Pinned recordings are never suggested for removal.</summary>
    public IReadOnlyList<RecorderSession> CleanupCandidates(int olderThanDays = 0, long maxBytes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(olderThanDays);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            var ordered = Live().Select(e => e.Session).OrderBy(s => s.Date).ThenBy(s => s.Id).ToArray();
            decimal total = ordered.Sum(s => (decimal)s.Bytes);
            List<RecorderSession> result = [];
            foreach (var session in ordered)
            {
                if (session.Pinned) continue;
                if ((olderThanDays > 0 && (now - session.Date).TotalDays >= olderThanDays) ||
                    (maxBytes > 0 && total > maxBytes))
                {
                    total -= session.Bytes;
                    result.Add(session.DeepCopy());
                }
            }
            return result;
        }
    }

    public void Trash(Guid id) => MoveSession(id, restore: false);
    public void Restore(Guid id) => MoveSession(id, restore: true);

    private void MoveSession(Guid id, bool restore)
    {
        lock (gate)
        {
            Ready();
            if (leases.ContainsKey(id)) throw new IOException("Сначала заверши запись.");
            using var catalog = Lease(Root, CatalogLock);
            var (from, to) = restore ? (deleted, entries) : (entries, deleted);
            var item = Get(from, id);
            if (!item.Session.Finished || to.ContainsKey(id)) throw new IOException("Проверь состояние записи.");
            if (restore) CheckFolder(item.Session.FolderId);

            // The local trash mirrors YYYY/MM/id so restore never relies on an
            // absolute path from a manifest and also works after moving drives.
            var month = Directory.GetParent(item.Directory)!;
            var root = restore ? Root : Path.Combine(Root, TrashName);
            string target = Path.Combine(root, month.Parent!.Name, month.Name);
            DirectoryAt(target, create: true);
            var destination = Path.Combine(target, id.ToString("D"));
            if (Probe(destination) != null) throw new IOException("На этом месте уже есть запись.");
            // A Windows directory cannot be moved while its exclusive handle
            // is open. The root lease remains held across the atomic rename.
            using (Lease(item.Directory)) VerifyRevision(item);
            Directory.Move(item.Directory, destination);
            from.Remove(id);
            to.Add(id, item with { Directory = destination });
        }
    }
}
