using System.Text;
using System.Text.Json;
using static Fari.LibraryFiles;

namespace Fari;

/// <summary>Validation for Swift v1 archives. No user-provided filenames are joined before validation.</summary>
internal static class LibraryMetadata
{
    internal sealed record Entry(string Directory, RecorderSession Session, string Hash);
    internal static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };
    private static InvalidDataException Invalid() => new("Данные записи повреждены или созданы в другом формате.");
    private static bool ValidTime(double value) => double.IsFinite(value) && value >= 0;

    internal static void Require(JsonElement value, params ReadOnlySpan<string> names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        foreach (var name in names)
            if (!value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null) throw Invalid();
    }

    private static void CheckShape(byte[] bytes)
    {
        // Missing IDs must not be silently synthesized by the model constructors.
        using var doc = JsonDocument.Parse(bytes, StrictJson);
        var root = doc.RootElement;
        Require(root, "version", "id", "title", "date", "mode", "duration", "tracks", "finished",
                      "bookmarks", "events", "phrases", "quality", "notes", "pinned", "interrupted", "model", "manuallyNamed");
        if (root.GetProperty("date").ValueKind != JsonValueKind.Number) throw Invalid();
        foreach (var list in new[] { "tracks", "bookmarks", "events", "phrases" })
        {
            var values = root.GetProperty(list);
            if (values.ValueKind != JsonValueKind.Array) throw Invalid();
            foreach (var value in values.EnumerateArray())
            {
                switch (list)
                {
                    case "tracks":
                        Require(value, "source", "file", "bytes", "duration", "waveform");
                        Require(value.GetProperty("source"), "id", "kind", "name", "gain", "effects",
                                "excludeIDs", "outputUIDs", "record", "transcribe", "muted", "redirect");
                        break;
                    case "bookmarks": Require(value, "id", "time", "title"); break;
                    case "events": Require(value, "id", "time", "message"); break;
                    case "phrases": Require(value, "id", "sourceID", "start", "end", "text"); break;
                }
            }
        }
    }

    internal static void Validate(RecorderSession session, Guid id)
    {
        if (session.Id == Guid.Empty || session.Id != id || session.Version != 1 ||
            session.Title is null || session.Notes is null || session.Model is null ||
            !Enum.IsDefined(session.Mode) || !Enum.IsDefined(session.Quality) || !ValidTime(session.Duration) ||
            session.Tracks is null or { Count: > 256 } || session.Events == null ||
            session.Bookmarks == null || session.Phrases == null) throw Invalid();

        HashSet<Guid> tracks = [];
        foreach (var track in session.Tracks)
        {
            if (track?.Source is not { } source || source.Id == Guid.Empty || !tracks.Add(track.Id) ||
                source.Name == null || source.ExcludeIds == null || source.OutputUids == null ||
                source.ExcludeIds.Any(x => x == null) || source.OutputUids.Any(x => x == null) ||
                source.Effects == null || !Enum.IsDefined(source.Kind) ||
                !double.IsFinite(source.Gain) || source.Gain is < 0 or > 2 ||
                !double.IsFinite(source.Effects.Bass) || !double.IsFinite(source.Effects.Treble) ||
                source.Effects.Order?.Any(x => !Enum.IsDefined(x)) == true ||
                !ValidTime(track.Duration) || track.Bytes is < 0 or > 1_000_000_000_000L ||
                track.Waveform == null || track.Waveform.Any(n => !float.IsFinite(n) || n is < 0 or > 1) ||
                track.Sha256 is string digest && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)))
                throw Invalid();
            var stem = track.Id.ToString("D");
            if (track.File != stem + ".wav" && track.File != stem + ".flac" && track.File != stem + ".m4a")
                throw new InvalidDataException("Проверь имя файла звуковой дорожки.");
        }

        HashSet<Guid> identifiers = [];
        if (session.Bookmarks.Any(x => x == null || x.Id == Guid.Empty || !identifiers.Add(x.Id) ||
                                       !ValidTime(x.Time) || x.Title == null)) throw Invalid();
        identifiers.Clear();
        if (session.Events.Any(x => x == null || x.Id == Guid.Empty || !identifiers.Add(x.Id) ||
                                    !ValidTime(x.Time) || x.Message == null)) throw Invalid();
        identifiers.Clear();
        if (session.Phrases.Any(p => p == null || p.Id == Guid.Empty || !identifiers.Add(p.Id) ||
            !tracks.Contains(p.SourceId) || !ValidTime(p.Start) || !ValidTime(p.End) || p.End < p.Start || p.Text == null))
            throw Invalid();
    }

    internal static Entry ReadEntry(string directory, Guid id)
    {
        DirectoryAt(directory);
        var bytes = Read(Path.Combine(directory, Manifest), ManifestLimit);
        CheckShape(bytes);
        var session = RecorderCodec.Deserialize<RecorderSession>(bytes);
        Validate(session, id);
        return new Entry(directory, session, Fingerprint(bytes));
    }

    internal static Entry Persist(string directory, RecorderSession session, bool initial = false)
    {
        Validate(session, session.Id);
        var bytes = RecorderCodec.Serialize(session);
        if (bytes.Length > ManifestLimit) throw new InvalidDataException("Слишком большой объем метаданных.");
        // The manifest is the commit point. Transcript exports are derived data.
        if (session.Finished)
        {
            string json = Path.Combine(directory, Sidecars[0]), text = Path.Combine(directory, Sidecars[1]);
            var hasJson = IsFile(json);
            var hasText = IsFile(text);
            if (session.Phrases.Count != 0 || hasJson || hasText)
            {
                var nameSizes = session.Tracks.ToDictionary(t => t.Id, t => Encoding.UTF8.GetByteCount(t.Source.Name));
                long estimated = session.Phrases.Sum(p => 64L + nameSizes[p.SourceId] + Encoding.UTF8.GetByteCount(p.Text));
                if (estimated > ManifestLimit) throw new InvalidDataException("Расшифровка слишком велика для экспорта.");
                WriteAtomic(json, RecorderCodec.Serialize(session.Phrases));
                WriteAtomic(text, Encoding.UTF8.GetBytes(session.Transcript));
            }
        }
        WriteAtomic(Path.Combine(directory, Manifest), bytes, overwrite: !initial);
        return new Entry(directory, session.DeepCopy(), Fingerprint(bytes));
    }

    internal static Entry Recover(Entry entry)
    {
        var item = entry.Session;
        double longest = 0;
        foreach (var track in item.Tracks)
        {
            var path = Path.Combine(entry.Directory, track.File);
            if (!IsFile(path))
            {
                track.Issue = "Файл дорожки недоступен.";
                continue;
            }
            if (track.File == track.Source.Filename)
            {
                try
                {
                    track.Duration = RecordingWav.Repair(path);
                    track.Bytes = new FileInfo(path).Length;
                    if (track.Duration == 0) track.Issue = "Нет сохраненных данных.";
                }
                catch (InvalidDataException)
                {
                    track.Issue = "Не удалось восстановить WAV. Исходный файл сохранен.";
                    continue;
                }
            }
            longest = Math.Max(longest, track.Duration);
        }
        item.Duration = longest;
        item.Finished = true;
        item.Interrupted = true;
        item.Events.Add(new RecorderEvent { Time = longest, Message = "Запись была прервана. Проверь сохраненные дорожки." });
        return Persist(entry.Directory, item);
    }

    internal static void InspectTracks(Entry entry)
    {
        foreach (var track in entry.Session.Tracks)
        {
            var path = Path.Combine(entry.Directory, track.File);
            bool exists = IsFile(path);
            if (exists)
            {
                using var input = OpenRead(path);
                if (track.Bytes > 0 && track.Bytes != input.Length) track.Issue = "Изменился размер файла дорожки.";
            }
            else track.Issue ??= "Файл дорожки недоступен.";

            if (track.File == track.Source.Filename) continue;
            var wav = Path.Combine(entry.Directory, track.Source.Filename);
            if (!IsFile(wav) || (exists && (track.Sha256 == null ||
                string.Equals(Hash(path), track.Sha256, StringComparison.OrdinalIgnoreCase)))) continue;
            // Keep both files. Use the original only if its header agrees with its exact size.
            using var original = OpenRead(wav);
            var size = original.Length;
            if (size <= RecordingWav.HeaderBytes || size % 2 != 0) continue;
            long frames = (size - RecordingWav.HeaderBytes) / 2;
            var header = new byte[RecordingWav.HeaderBytes];
            original.ReadExactly(header);
            if (!header.AsSpan().SequenceEqual(RecordingWav.Header(frames))) continue;
            track.File = track.Source.Filename;
            track.Sha256 = null;
            track.Duration = frames / (double)AudioClock.Rate;
            track.Bytes = size;
            track.Issue = "Копия не прошла проверку. Используется исходный WAV.";
        }
    }
}
