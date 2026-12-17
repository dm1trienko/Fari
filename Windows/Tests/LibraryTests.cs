using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fari.Tests;

public static class LibraryTests
{
    internal static void Check(bool success, string message, [CallerLineNumber] int line = 0)
    {
        if (!success) throw new InvalidOperationException($"Library test line {line}: {message}");
    }

    private static void Reject(Action operation, [CallerLineNumber] int line = 0)
    {
        try { operation(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or ArgumentException)
        { return; }
        throw new Exception($"Library test line {line}: expected failure");
    }

    private static async Task RejectCopy(Task<string> operation, [CallerLineNumber] int line = 0)
    {
        try { await operation; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) { return; }
        throw new Exception($"Library test line {line}: expected copy failure");
    }

    private sealed class Progress(Action<double> receive) : IProgress<double>
    {
        public void Report(double value) => receive(value);
    }

    private static RecorderSession Session(int inputs = 1) => new()
    {
        Title = "Проверка", Date = DateTimeOffset.UtcNow.AddDays(-40),
        Tracks = Enumerable.Range(0, inputs).Select(i =>
        {
            var source = RecorderSource.Mic($"local.test.{i}", $"Микрофон {i}");
            return new RecorderTrack { Source = source, File = source.Filename };
        }).ToList()
    };

    private static void SwiftCompatibility(string root)
    {
        var path = LibrarySwiftFixture.Create(root);
        var id = LibrarySwiftFixture.Id;
        var manifest = Path.Combine(path, "session.json");
        using var preview = new RecordingLibrary(root);
        preview.LoadReadOnly();
        Check(preview.Sessions.Count == 1 && !Directory.EnumerateFiles(root, "*.lock").Any(), "readonly touched root");
        Check(!File.Exists(Path.Combine(path, ".recording.lock")), "readonly claimed session");
        Reject(() => preview.Trash(id));
        Reject(() => preview.Load());
        Check(File.ReadAllText(manifest) == LibrarySwiftFixture.Manifest, "readonly rewrote manifest");
        using var library = new RecordingLibrary(root);
        library.Load();
        var session = library.Session(id)!;
        Check(session.Date.ToUnixTimeMilliseconds() == 1790000123456 && session.Tracks.Single().Source.Effects.Compression, "Swift fields");
        Check(session.Transcript == "[00:00] Конференция · Голос 2\nЁмкость системы", "Swift transcript");
        Check(library.FolderPath(session.FolderId) == "Обучение / Механика", "Swift folder IDs");
        var parent = library.Folders.Single(x => x.ParentId == null);
        Check(library.Search("ЕМКОСТЬ тезис", parent.Id).Single().Id == id, "nested folded search");
        session.Tracks[0].Source.ExcludeIds.Clear();
        session.Bookmarks[0].Title = "не сохранять";
        Check(library.Session(id)!.Tracks[0].Source.ExcludeIds.Count == 1 &&
              library.Session(id)!.Bookmarks[0].Title == "Тезис", "mutable snapshot leaked");
        Reject(() => library.SetFolder(parent with { ParentId = session.FolderId }));
        Reject(() => library.SetFolder(new RecorderFolder { Name = " обучение " }));
        Reject(() => library.RemoveFolder(session.FolderId!.Value));
        var empty = new RecorderFolder { Name = "Лекции" };
        library.SetFolder(empty);
        library.SetFolder(parent with { ParentId = empty.Id, Name = "Курс" });
        Check(library.FolderPath(session.FolderId) == "Лекции / Курс / Механика", "rename or move lost children");
        using var stale = new RecordingLibrary(root);
        stale.Load();
        var edited = library.Update(id, item => item.Notes = "Обновление");
        Check(edited.Notes == "Обновление", "Update result");
        Reject(() => stale.Update(id, item => item.Notes = "потеря данных"));
        Reject(() => library.Update(id, item => item.Id = Guid.NewGuid()));
        Reject(() => library.Update(id, item => item.Tracks[0].File = "../escape.wav"));
        Reject(() => library.Update(id, item => item.Tracks[0].Waveform = [float.NaN]));
        Check(File.ReadAllText(Path.Combine(path, "transcript.txt")) == session.Transcript, "transcript.txt");
        Check(RecorderCodec.Deserialize<List<RecorderPhrase>>(File.ReadAllBytes(Path.Combine(path, "transcript.json")))[0].Speaker == 2,
              "transcript.json");
        using (var doc = JsonDocument.Parse(File.ReadAllBytes(manifest)))
        {
            var json = doc.RootElement;
            Check(json.GetProperty("date").GetInt64() == 1790000123456 &&
                  json.GetProperty("folderID").GetGuid() == session.FolderId &&
                  json.GetProperty("tracks")[0].GetProperty("source").GetProperty("outputUIDs").GetArrayLength() == 1,
                  "Windows rewrite is not Swift v1");
        }
        var fresh = new RecorderFolder { Name = "Избранное" };
        library.SetFolder(fresh);
        Reject(() => stale.SetFolder(new RecorderFolder { Name = "Конфликт" }));
        library.RemoveFolder(fresh.Id);
        Check(library.CleanupCandidates(1, 1).Count == 0, "pinned item listed for cleanup");
        Reject(() => library.TrashDirectoryFor(id));
        library.Trash(id);
        Check(library.Sessions.Count == 0 && library.TrashItems.Single().Id == id, "not in trash");
        library.Load();
        string trash = library.TrashDirectoryFor(id);
        Check(trash == Path.Combine(library.Root, ".fari-trash", "2026", "09", id.ToString("D")) &&
              File.Exists(Path.Combine(trash, "session.json")), "wrong local trash path");
        library.Restore(id);
        Reject(() => library.TrashDirectoryFor(id));
        Check(library.Session(id)?.Notes == "Обновление" && File.Exists(manifest), "restore after restart");
        Parallel.For(0, 6, i => library.Update(id, item => item.Bookmarks.Add(new RecorderBookmark { Title = i.ToString() })));
        library.Load();
        Check(library.Session(id)!.Bookmarks.Count == 7, "lost concurrent updates");
    }

    private static void Recovery(string root)
    {
        var item = Session(4);
        string directory;
        using var peer = new RecordingLibrary(root);
        using (var owner = new RecordingLibrary(root))
        {
            directory = owner.Create(item);
            foreach (var t in item.Tracks.Take(2))
            {
                using var file = File.Create(Path.Combine(directory, t.File));
                file.Write(RecordingWav.Header(0));
                file.SetLength(RecordingWav.HeaderBytes + (t == item.Tracks[0] ? 48001 : 192000));
            }
            File.WriteAllText(Path.Combine(directory, item.Tracks[2].File), "foreign data");
            peer.Load();
            Check(peer.Sessions.Count == 0 && peer.Notices.Count == 0, "peer recovered active recording");
            Check(owner.Session(item.Id) == null, "active session visible");
            Reject(() => owner.Trash(item.Id));
            owner.Save(item);
        }
        var audioPath = Path.Combine(directory, item.Tracks[0].File);
        using (var view = new RecordingLibrary(root))
        {
            view.LoadReadOnly();
            Check(view.Sessions.Count == 0 && new FileInfo(audioPath).Length % 2 == 1, "read-only repaired WAV");
        }
        peer.Load();
        var restored = peer.Session(item.Id)!;
        Check(restored.Interrupted && restored.Finished && restored.Duration == 2 && restored.Tracks[0].Duration == 0.5,
              "incorrect recovered duration");
        Check(new FileInfo(audioPath).Length == 48080 &&
              File.ReadAllBytes(audioPath).AsSpan(0, 80).SequenceEqual(RecordingWav.Header(24000)), "WAV lengths not repaired");
        Check(restored.Tracks[2].Issue != null && restored.Tracks[3].Issue != null &&
              File.ReadAllText(Path.Combine(directory, item.Tracks[2].File)) == "foreign data", "damaged track mishandled");
        peer.Load();
        Check(peer.Session(item.Id)!.Events.Count == 1, "repeated recovery");
        Check(peer.CleanupCandidates(10).Single().Id == item.Id && peer.CleanupCandidates(maxBytes: 1).Count == 1,
              "cleanup preview");
        var abandoned = Session();
        var empty = peer.Create(abandoned);
        peer.AbandonEmpty(abandoned.Id);
        Check(!Directory.Exists(empty), "empty admission leaked");
        var keep = Session();
        var path = peer.Create(keep);
        File.WriteAllText(Path.Combine(path, "foreign"), "stay");
        peer.AbandonEmpty(keep.Id);
        peer.Release(keep.Id);
        Check(File.ReadAllText(Path.Combine(path, "foreign")) == "stay", "removed unknown files");
        peer.MinimumFreeBytes = long.MaxValue;
        Reject(() => peer.Create(Session()));
    }

    private static void DelayedWaves(string root)
    {
        var item = Session(4);
        string directory;
        var verified = RecordingWav.Header(24_000).Concat(new byte[48_000]).ToArray();
        item.Tracks[2].Sha256 = Convert.ToHexStringLower(SHA256.HashData(verified));
        item.Tracks[2].Bytes = verified.Length;
        item.Tracks[3].Bytes = verified.Length;
        using (var owner = new RecordingLibrary(root))
        {
            directory = owner.Create(item);
            // Simulate a crash before any audio arrived on this computer.
        }
        string FileAt(int i) => Path.Combine(directory, item.Tracks[i].File);
        string manifest = Path.Combine(directory, "session.json");
        using (var first = new RecordingLibrary(root))
        {
            first.Load();
            var row = first.Session(item.Id)!;
            Check(row is { Interrupted: true, Finished: true, Duration: 0 } && row.Tracks.All(t => t.Issue != null),
                "first recovery did not retain missing tracks");
            first.Update(item.Id, s => s.Notes = "Заметка после прерывания");
        }
        var stale = RecordingWav.Header(0).Concat(Enumerable.Repeat((byte)45, 96_000)).ToArray();
        File.WriteAllBytes(FileAt(0), stale);
        File.WriteAllText(FileAt(1), new string('x', 160));
        var changed = verified.ToArray();
        changed[^1] ^= 0x7f;
        File.WriteAllBytes(FileAt(2), changed);
        File.WriteAllBytes(FileAt(3), stale[..200]);
        var before = File.ReadAllBytes(manifest);
        using (var preview = new RecordingLibrary(root))
        {
            preview.LoadReadOnly();
            Check(preview.Session(item.Id)!.Duration == 0 && before.SequenceEqual(File.ReadAllBytes(manifest)) &&
                stale.SequenceEqual(File.ReadAllBytes(FileAt(0))), "read-only view repaired a returning track");
        }
        using (var retry = new RecordingLibrary(root))
        {
            retry.Load();
            var row = retry.Session(item.Id)!;
            Check(row.Duration == 1 && row.Tracks[0] is { Issue: null, Duration: 1, Bytes: 96_080 } &&
                row.Notes == "Заметка после прерывания" && row.Interrupted && row.Events.Count == 1,
                "returning WAV was not restored or lost edits");
            var audio = File.ReadAllBytes(FileAt(0));
            Check(audio.AsSpan(0, 80).SequenceEqual(RecordingWav.Header(48_000)) &&
                audio.AsSpan(80).SequenceEqual(stale.AsSpan(80)), "recovery changed PCM or left a stale header");
            Check(row.Tracks.Skip(1).All(t => t.Issue != null) && File.ReadAllText(FileAt(1)) == new string('x', 160) &&
                changed.SequenceEqual(File.ReadAllBytes(FileAt(2))) && stale[..200].SequenceEqual(File.ReadAllBytes(FileAt(3))),
                "recovery accepted a foreign, replaced or partial track");
        }
        File.WriteAllBytes(FileAt(2), verified);
        File.WriteAllBytes(FileAt(3), verified);
        using var last = new RecordingLibrary(root);
        last.Load();
        var final = last.Session(item.Id)!;
        Check(final.Tracks.Skip(2).All(t => t.Duration == .5 && t.Issue == null) && final.Duration == 1 &&
            final.Tracks[2].Sha256 == item.Tracks[2].Sha256 && verified.SequenceEqual(File.ReadAllBytes(FileAt(2))),
            "a later retry lost the longest duration or the checksum");
        var committed = File.ReadAllBytes(manifest);
        last.Load();
        Check(last.Session(item.Id)!.Events.Count == 1 && committed.SequenceEqual(File.ReadAllBytes(manifest)),
            "reopening the repaired archive ran recovery again");
    }

    private static void InvalidData(string root)
    {
        var dir = LibrarySwiftFixture.Create(root);
        var file = Path.Combine(dir, "session.json");
        var original = LibrarySwiftFixture.Manifest;
        var track = "b2345678-abcd-ef01-2345-6789abcdef00.wav";
        using var library = new RecordingLibrary(root);
        foreach (var bad in new[] { "{", "{}", original.Replace(track, "../outside.wav"),
                  original.Replace(track, "C:/bad.wav"), original.Replace(track, track + ":alternate"),
                  original.Replace("\"version\": 1", "\"version\": 2"),
                  original.Replace("\"version\": 1", "\"version\": 1, \"version\": 1"), original.Replace("\"tracks\": [", "\"tracks\": [null,") })
        {
            File.WriteAllText(file, bad);
            library.Load();
            Check(library.Sessions.Count == 0 && library.Notices.Count != 0 && File.ReadAllText(file) == bad, "invalid manifest accepted");
        }
        File.WriteAllText(file, original);
        string folders = Path.Combine(root, "folders.json");
        File.WriteAllText(folders, "[");
        library.Load();
        Check(library.FoldersReadOnly && library.Sessions.Count == 1, "folder damage hid valid archive");
        Reject(() => library.SetFolder(new RecorderFolder { Name = "Не сохранять" }));
        Check(File.ReadAllText(folders) == "[", "damaged folder file replaced");
        var missing = Path.Combine(root, "nonexistent");
        using var view = new RecordingLibrary(missing);
        view.LoadReadOnly();
        Check(!Directory.Exists(missing), "read-only created root");
    }

    public static async Task Run()
    {
        var scratch = Directory.CreateTempSubdirectory("fari-library-tests-").FullName;
        try
        {
            await RecordingTranscriptTests.Run(scratch);
            SwiftCompatibility(Path.Combine(scratch, "Swift"));
            Recovery(Path.Combine(scratch, "Crash"));
            DelayedWaves(Path.Combine(scratch, "Delayed"));
            InvalidData(Path.Combine(scratch, "Invalid"));
            await CopyTests(scratch);
            await LibraryMcpTests.Run(scratch);
        }
        finally { Directory.Delete(scratch, true); }
    }



    private static async Task CopyTests(string scratch)
    {
        string source = Path.Combine(scratch, "Библиотека");
        string target = Path.Combine(scratch, "Копия");
        string spare = Path.Combine(scratch, "Другая копия");
        var swift = LibrarySwiftFixture.Create(source);
        using var owner = new RecordingLibrary(source);
        owner.Load();
        owner.Update(LibrarySwiftFixture.Id, x => x.Notes = "Сохранить");
        var item = Session(2);
        var directory = owner.Create(item);
        await RejectCopy(owner.CopyToAsync(target));
        byte[] content = new byte[2_097_157];
        Array.Fill(content, (byte)83);
        foreach (var t in item.Tracks)
        {
            t.File = t.Id.ToString("D") + (t == item.Tracks[0] ? ".flac" : ".m4a");
            t.Bytes = content.Length;
            t.Sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
            File.WriteAllBytes(Path.Combine(directory, t.File), content);
        }
        var original = item.Tracks[0].Source.Filename;
        using (var wav = new RecordingWav(Path.Combine(directory, original))) wav.Resize(AudioClock.Rate);
        item.Finished = true;
        owner.Save(item);
        using (var locked = new RecordingLibrary(source))
        {
            locked.LoadReadOnly();
            Check(locked.Session(item.Id) == null, "readonly exposed a finished manifest before recorder release");
        }
        using (var locked = new RecordingLibrary(source))
        {
            locked.Load();
            await RejectCopy(locked.CopyToAsync(target));
        }
        owner.Release(item.Id);
        File.WriteAllText(Path.Combine(directory, "external.wav"), "unrelated");
        File.WriteAllText(Path.Combine(source, ".fari-index.sqlite3"), "unrelated");
        File.WriteAllText(Path.Combine(swift, ".hidden"), "unrelated");
        owner.Trash(item.Id);
        var values = new List<double>();
        var copied = await owner.CopyToAsync(target, new Progress(v =>
        {
            Check(v is >= 0 and <= 1 && (values.Count == 0 || values[^1] <= v), "copy progress");
            Check(v == 1 || !Directory.Exists(target), "premature publication");
            values.Add(v);
        }));
        Check(values.Count > 2 && values[0] == 0 && values[^1] == 1, "missing copy progress");
        Check(Directory.EnumerateFiles(copied, "*", SearchOption.AllDirectories)
            .All(p => !Path.GetFileName(p).StartsWith('.') && Path.GetFileName(p) != "external.wav"), "copied foreign data");
        using var replica = new RecordingLibrary(copied);
        replica.Load();
        Check(replica.Session(LibrarySwiftFixture.Id)?.Notes == "Сохранить" && replica.TrashItems.Single().Id == item.Id,
              "history not transferred");
        replica.Restore(item.Id);
        foreach (var t in item.Tracks)
            Check(File.ReadAllBytes(Path.Combine(replica.DirectoryFor(item.Id), t.File)).SequenceEqual(content), "bad destination bytes");
        Check(File.Exists(Path.Combine(replica.DirectoryFor(item.Id), original)), "lost retained WAV");
        Check(File.Exists(Path.Combine(swift, "transcript.txt")) && owner.TrashItems.Count == 1, "modified original library");
        await RejectCopy(owner.CopyToAsync(target));
        await RejectCopy(owner.CopyToAsync(Path.Combine(swift, "nested")));

        string sentinel = Directory.CreateDirectory(Path.Combine(scratch, ".fari-transfer-existing")).FullName;
        using var cancel = new CancellationTokenSource();
        try
        {
            await owner.CopyToAsync(spare, new Progress(v => { if (v > 0) cancel.Cancel(); }), cancel.Token);
            throw new Exception("ignored copy cancellation");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(!Directory.Exists(spare), "cancelled copy was published");
        string folderFile = Path.Combine(source, "folders.json");
        byte[] previous = File.ReadAllBytes(folderFile);
        bool updated = false;
        await RejectCopy(owner.CopyToAsync(spare, new Progress(v =>
        {
            if (v <= 0 || updated) return;
            updated = true;
            File.AppendAllText(folderFile, " ");
        })));
        Check(updated && !Directory.Exists(spare) && new FileInfo(folderFile).Length == previous.Length + 1,
              "mid-copy changes ignored or overwritten");
        File.WriteAllBytes(folderFile, previous);
        bool collided = false;
        await RejectCopy(owner.CopyToAsync(spare, new Progress(v =>
        {
            if (v <= 0 || collided) return;
            collided = true;
            Directory.CreateDirectory(spare);
            File.WriteAllText(Path.Combine(spare, "keep"), "stay");
        })));
        Check(collided && File.ReadAllText(Path.Combine(spare, "keep")) == "stay", "replaced racing target");
        owner.Restore(item.Id);
        string track = Path.Combine(directory, item.Tracks[0].File);
        var changed = content.ToArray();
        changed[^1] ^= 0x7f;
        File.WriteAllBytes(track, changed);
        string invalidTarget = Path.Combine(scratch, "Непроверенные файлы");
        await RejectCopy(owner.CopyToAsync(invalidTarget));
        Check(!Directory.Exists(invalidTarget), "published damaged recording");
        owner.Load();
        Check(owner.Session(item.Id)!.Tracks[0].File == original, "retained original not used");
        Check(File.ReadAllBytes(track).SequenceEqual(changed), "removed damaged file");
        File.WriteAllBytes(track, content);
        owner.Load();

        string other = Path.Combine(scratch, "unrelated-file");
        File.WriteAllBytes(other, content);
        try
        {
            File.Delete(track);
            File.CreateSymbolicLink(track, other);
            await RejectCopy(owner.CopyToAsync(invalidTarget));
            owner.Load();
            Check(owner.Session(item.Id) == null, "followed symlink in recording");
            Check(File.ReadAllBytes(other).SequenceEqual(content), "changed link target");
            File.Delete(track);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() &&
            (ex is UnauthorizedAccessException || ex is IOException && (ex.HResult & 0xffff) == 1314))
        {
            // Developer Mode or the create-symlink privilege may be missing on Windows.
        }
        Check(Directory.Exists(sentinel) && Directory.EnumerateDirectories(scratch, ".fari-transfer-*").Count() == 1,
              "leaked staging or removed a foreign directory");
    }
}
