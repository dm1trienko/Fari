using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Map = System.Collections.Generic.Dictionary<string, object?>;

namespace Fari;

/// <summary>Newline-delimited JSON-RPC. Catalog tools never run a model or mutate a library.</summary>
public sealed class McpServer
{
    internal sealed record Transcript(string Text, IReadOnlyList<RecorderPhrase> Phrases);
    private readonly string libraryRoot;
    private readonly Func<string, string, CancellationToken, Task<Transcript>> transcribe;
    private readonly Func<IReadOnlyList<string>> models;
    private readonly FileArchive? history;

    public McpServer(string libraryRoot, Func<string, string, CancellationToken, Task<string>> transcribe,
                     Func<IReadOnlyList<string>> models)
        : this(libraryRoot, async (path, model, token) =>
            new Transcript(await transcribe(path, model, token).ConfigureAwait(false), []), models, null) { }

    internal McpServer(string libraryRoot, Func<string, string, CancellationToken, Task<Transcript>> transcribe,
                       Func<IReadOnlyList<string>> models, FileArchive? history)
    {
        this.libraryRoot = libraryRoot;
        this.transcribe = transcribe;
        this.models = models;
        this.history = history;
    }

    public const long MaxMediaBytes = LocalMediaFile.MaxBytes;
    private const int MessageLimit = 1024 * 1024, ResultLimit = 8 * 1024 * 1024;
    private static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private sealed class Problem(string message) : Exception(message);

    private static readonly Dictionary<string, (string Description, string[] Required, Map Fields)> Tools = new()
    {
        ["list_models"] = ("List installed local speech models and the selected model.", [], new()),
        ["transcribe_file"] = ("Transcribe an explicitly supplied local audio or video file offline, up to 8 GiB. Never opens a microphone.",
            ["path"], new() { ["path"] = new { type = "string", description = "Absolute local path" }, ["model"] = new { type = "string" } }),
        ["list_recording_folders"] = ("List local recording folders and parent UUIDs, without modifying files.", [], Paging()),
        ["list_recordings"] = ("List completed recordings, newest first. Search titles, notes, folders, dates, bookmarks, sources and transcript phrases. Includes nested folders.",
            [], Paging(("query", new { type = "string", maxLength = 256 }), ("folder_id", new { type = "string", format = "uuid" }))),
        ["get_recording"] = ("Read a completed recording, its local track paths and original overlapping timeline entries. Offset and limit apply separately to each timeline.",
            ["id"], Paging(("id", new { type = "string", format = "uuid" }), ("start", new { type = "number", minimum = 0 }),
                           ("end", new { type = "number", exclusiveMinimum = 0 })))
    };

    private static Map Paging(params (string Name, object Spec)[] extra)
    {
        Map result = new()
        {
            ["offset"] = new { type = "integer", minimum = 0, maximum = 10_000_000 },
            ["limit"] = new { type = "integer", minimum = 1, maximum = 100 }
        };
        foreach (var (name, spec) in extra) result.Add(name, spec);
        return result;
    }

    private object Definitions() => new
    {
        tools = Tools.Select(p => new
        {
            name = p.Key, description = p.Value.Description + (p.Key == "transcribe_file" && history != null
                ? " Saves successful transcripts and the local source path to Fari history." : ""),
            annotations = new { readOnlyHint = p.Key != "transcribe_file" || history == null,
                destructiveHint = false, openWorldHint = false },
            inputSchema = new { type = "object", properties = p.Value.Fields, required = p.Value.Required, additionalProperties = false }
        })
    };

    private static string Text(JsonElement args, string key, string fallback = "")
    {
        if (!args.TryGetProperty(key, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string text || text.Contains('\0'))
            throw new Problem($"Проверь параметр «{key}».");
        return text;
    }

    private static Guid? Id(JsonElement args, string key)
    {
        if (!args.TryGetProperty(key, out _)) return null;
        var text = Text(args, key);
        return text.Length == 36 && Guid.TryParseExact(text, "D", out var id)
            ? id : throw new Problem($"Укажи корректный UUID в параметре «{key}».");
    }

    private static double Number(JsonElement args, string key, double fallback)
    {
        if (!args.TryGetProperty(key, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var n) || !double.IsFinite(n) || n < 0)
            throw new Problem($"Проверь число в параметре «{key}».");
        return n;
    }

    private static int Integer(JsonElement args, string key, int fallback, int min, int max)
    {
        var n = Number(args, key, fallback);
        return n == Math.Truncate(n) && n >= min && n <= max ? (int)n : throw new Problem($"Проверь параметр «{key}».");
    }

    private static string Clip(string value, int max)
    {
        if (value.Length <= max) return value;
        if (char.IsHighSurrogate(value[max - 1])) max--;
        return value[..max];
    }

    private async Task<object> Execute(string name, JsonElement args, CancellationToken ct)
    {
        var schema = Tools[name];
        if (schema.Required.Any(k => !args.TryGetProperty(k, out _)) ||
            args.EnumerateObject().Any(p => !schema.Fields.ContainsKey(p.Name)))
            throw new Problem("Проверь параметры инструмента.");

        if (name == "list_models" || name == "transcribe_file")
        {
            var installed = models().Where(m => !string.IsNullOrWhiteSpace(m)).Select(TranscriptModels.Canonical)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (name == "list_models")
                return new { models = installed.Select((id, i) => new { id, aliases = TranscriptModels.Aliases(id),
                    installed = true, selected = i == 0 }) };
            string model = TranscriptModels.Canonical(Text(args, "model", installed.FirstOrDefault() ?? ""));
            if (!installed.Contains(model, StringComparer.Ordinal)) throw new Problem("Выбери установленную модель из list_models.");
            static FileStream OpenMedia(string path)
            {
                try { return LocalMediaFile.Open(path); }
                catch (InvalidDataException ex) { throw new Problem(ex.Message); }
            }
            using var input = OpenMedia(Text(args, "path"));
            ct.ThrowIfCancellationRequested();
            var transcript = await transcribe(input.Name, model, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            string text = transcript.Text;
            var result = new { text, model };
            // Validate the full escaped response before recording a successful
            // tool invocation, including JSON control characters and model ID.
            if (Encoding.UTF8.GetByteCount(text) > ResultLimit ||
                JsonSerializer.SerializeToUtf8Bytes(result, Json).Length > ResultLimit)
                throw new Problem("Расшифровка слишком длинная. Раздели запись.");
            try { history?.AppendExternal("mcp", input.Name, model, false, text, transcript.Phrases, ct); }
            catch (Exception ex) when (LibraryFiles.IsFileProblem(ex))
            {
                return new { text, model, historyWarning = FileArchive.SaveWarning };
            }
            return result;
        }

        int offset = Integer(args, "offset", 0, 0, 10_000_000), limit = Integer(args, "limit", 30, 1, 100);
        string query = Text(args, "query");
        if (query.EnumerateRunes().Count() > 256) throw new Problem("Сократи запрос до 256 символов.");
        query = query.Trim();
        var id = Id(args, "id");
        var folder = Id(args, "folder_id");
        double start = Number(args, "start", 0), end = Number(args, "end", double.PositiveInfinity);
        if (end <= start) throw new Problem("Конец отрывка должен быть позже начала.");
        using var library = new RecordingLibrary(libraryRoot);
        library.ReadForTools(id, name == "list_recording_folders", ct);
        if (library.FoldersReadOnly && (folder != null || name == "list_recording_folders"))
            throw new Problem("Не удалось прочитать папки библиотеки.");

        Map Page(int total)
        {
            Map page = new() { ["total"] = total, ["offset"] = offset, ["limit"] = limit };
            if (offset + limit < total) page["next_offset"] = offset + limit;
            return page;
        }

        if (name == "list_recording_folders")
        {
            var folders = library.Folders;
            var rows = folders.Skip(offset).Take(limit).Select(f =>
            {
                Map value = new() { ["id"] = f.Id, ["name"] = Clip(f.Name, 512), ["path"] = Clip(library.FolderPath(f.Id), 1024) };
                if (f.ParentId != null) value["parent_id"] = f.ParentId;
                return value;
            }).ToArray();
            return new { folders = rows, page = Page(folders.Count) };
        }
        if (folder != null && !library.Folders.Any(f => f.Id == folder)) throw new Problem("Папка не найдена.");
        if (id is Guid selected)
        {
            var item = library.Session(selected) ?? throw new Problem("Запись не найдена или еще не завершена.");
            if (start > item.Duration) throw new Problem("Начало отрывка выходит за пределы записи.");
            end = Math.Min(end, item.Duration);
            var result = Summary(item, library, "")!;
            var phrases = item.Phrases.Where(p => p.End > start && p.Start < end).ToArray();
            var marks = item.Bookmarks.Where(b => b.Time >= start && b.Time <= end).ToArray();
            var events = item.Events.Where(e => e.Time >= start && e.Time <= end).ToArray();
            result["start"] = start;
            result["end"] = end;
            result["url"] = item.Link(start);
            result["model"] = Clip(item.Model, 512);
            result["notes"] = Clip(item.Notes, 16384);
            result["notes_truncated"] = item.Notes.Length > 16384;
            string directory = library.DirectoryFor(selected);
            result["tracks"] = item.Tracks.Select(t => Track(directory, t)).ToArray();
            result["phrases"] = phrases.Skip(offset).Take(limit).Select(p =>
            {
                Map row = new() { ["source_id"] = p.SourceId, ["start"] = p.Start, ["end"] = p.End,
                                  ["text"] = p.Text, ["url"] = item.Link(p.Start) };
                if (p.Speaker != null) row["speaker"] = p.Speaker;
                return row;
            }).ToArray();
            result["bookmarks"] = marks.Skip(offset).Take(limit).Select(b => new { time = b.Time, title = b.Title, url = item.Link(b.Time) }).ToArray();
            result["events"] = events.Skip(offset).Take(limit).Select(e =>
            {
                Map row = new() { ["time"] = e.Time, ["message"] = e.Message, ["url"] = item.Link(e.Time) };
                if (e.SourceId != null) row["source_id"] = e.SourceId;
                return row;
            }).ToArray();
            var page = Page(Math.Max(phrases.Length, Math.Max(marks.Length, events.Length)));
            page["phrases"] = phrases.Length;
            page["bookmarks"] = marks.Length;
            page["events"] = events.Length;
            result["page"] = page;
            return result;
        }

        List<Map> recordings = [];
        int total = 0;
        foreach (var item in library.Search("", folder))
        {
            ct.ThrowIfCancellationRequested();
            if (Summary(item, library, query) is not { } entry) continue;
            if (total++ >= offset && recordings.Count < limit) recordings.Add(entry);
        }
        return new { recordings, page = Page(total), skipped = library.UnreadableCount };
    }

    private static Map Track(string folder, RecorderTrack track)
    {
        Map data = new() { ["id"] = track.Id, ["kind"] = track.Source.Kind.ToString().ToLowerInvariant(),
            ["name"] = Clip(track.Source.Name, 128), ["duration"] = track.Duration, ["available"] = false };
        if (track.Issue != null) data["issue"] = Clip(track.Issue, 512);
        try
        {
            var path = Path.Combine(folder, track.File);
            LibraryFiles.DirectoryAt(folder);
            using var input = LibraryFiles.OpenRead(path);
            if (input.Length > 0) { data["available"] = true; data["path"] = path; }
        }
        catch (Exception ex) when (LibraryFiles.IsFileProblem(ex)) { }
        return data;
    }

    private static Map? Summary(RecorderSession item, RecordingLibrary library, string query)
    {
        var day = item.Date.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        var date = item.Date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var folder = item.FolderId.HasValue ? Clip(library.FolderPath(item.FolderId), 1024) : "";
        string? match = null;
        double time = 0;
        if (query.Length != 0)
        {
            bool Matches(string text) => CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, query,
                    CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
            var mode = item.Mode switch { RecorderMode.Voice => "Диктофон", RecorderMode.Conversation => "Разговор", _ => "Своя схема" };
            if (item.Phrases.FirstOrDefault(p => Matches(p.Text)) is { } phrase) { match = phrase.Text; time = phrase.Start; }
            else if (item.Bookmarks.FirstOrDefault(b => Matches(b.Title)) is { } mark) { match = mark.Title; time = mark.Time; }
            else if (!(Matches(item.Title) || Matches(item.Notes) || Matches(day) || Matches(date) || Matches(folder)
                    || Matches(mode) || item.Tracks.Any(t => Matches(t.Source.Name)))) return null;
        }
        Map row = new()
        {
            ["id"] = item.Id, ["title"] = Clip(item.Title, 512), ["date"] = date, ["local_date"] = day,
            ["duration"] = item.Duration, ["mode"] = item.Mode.ToString().ToLowerInvariant(), ["pinned"] = item.Pinned,
            ["sources"] = item.Tracks.Select(t => Clip(t.Source.Name, 128)).ToArray(), ["interrupted"] = item.Interrupted,
            ["phrase_count"] = item.Phrases.Count, ["bookmark_count"] = item.Bookmarks.Count, ["url"] = item.Link(time)
        };
        if (item.FolderId != null) { row["folder_id"] = item.FolderId; row["folder_path"] = folder; }
        if (match != null) row["match"] = Clip(match, 512);
        return row;
    }

    // JsonDocument defers decoding escaped Unicode until a field is read.
    // An unpaired surrogate in one request must not terminate the stdio loop.
    private static string? Field(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    private static object? RequestId(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String when Field(id) is { Length: <= 256 } text => text,
        JsonValueKind.Number when id.TryGetInt64(out long n) => n,
        _ => null
    };

    public async Task RunAsync(Stream stdin, Stream stdout, CancellationToken ct = default)
    {
        using var sending = new SemaphoreSlim(1);
        using var slots = new SemaphoreSlim(2);
        using var speech = new SemaphoreSlim(1);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Dictionary<object, CancellationTokenSource> active = [];
        List<Task> workers = [];
        string? negotiated = null;

        async Task Send(object data)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);
            await sending.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await stdout.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stdout.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
                await stdout.FlushAsync(ct).ConfigureAwait(false);
            }
            finally { sending.Release(); }
        }
        Task Error(object? id, int code, string message) => Send(new { jsonrpc = "2.0", id, error = new { code, message } });
        Task Result(object id, object result) => Send(new { jsonrpc = "2.0", id, result });
        Task ToolError(object id, string text) => Result(id, new { isError = true, content = new[] { new { type = "text", text } } });

        async Task Invoke(object id, string name, JsonElement args, string version, CancellationTokenSource owner)
        {
            var token = owner.Token;
            var limiter = name == "transcribe_file" ? speech : slots;
            try
            {
                await limiter.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    Map reply;
                    try
                    {
                        var output = await Execute(name, args, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        string text = JsonSerializer.Serialize(output, Json);
                        if (Encoding.UTF8.GetByteCount(text) > ResultLimit)
                            throw new Problem("Слишком большой ответ. Сократи интервал или размер страницы.");
                        reply = new() { ["content"] = new[] { new { type = "text", text } } };
                        if (string.CompareOrdinal(version, "2025-06-18") >= 0) reply["structuredContent"] = output;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        // Do not surface arbitrary exception messages, model arguments or device identifiers.
                        string text = ex is Problem ? ex.Message : "Не удалось выполнить запрос. Проверь доступ к библиотеке или медиафайлу.";
                        if (!token.IsCancellationRequested) await ToolError(id, text).ConfigureAwait(false);
                        return;
                    }
                    if (!token.IsCancellationRequested) await Result(id, reply).ConfigureAwait(false);
                }
                finally { limiter.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                lock (active) active.Remove(id);
                owner.Dispose();
            }
        }

        async Task Receive(ReadOnlyMemory<byte> data)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(data, LibraryMetadata.StrictJson); }
            catch (JsonException) { await Error(null, -32700, "Parse error").ConfigureAwait(false); return; }
            using (doc)
            {
                var obj = doc.RootElement;
                if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("jsonrpc", out var protocol) ||
                    Field(protocol) != "2.0" || !obj.TryGetProperty("method", out var methodElement) ||
                    Field(methodElement) is not string method)
                {
                    await Error(null, -32600, "Invalid Request").ConfigureAwait(false);
                    return;
                }
                var parameters = obj.TryGetProperty("params", out var p) ? p : Empty;
                if (!obj.TryGetProperty("id", out var requestId))
                {
                    if (method == "notifications/cancelled" && parameters.ValueKind == JsonValueKind.Object &&
                        parameters.TryGetProperty("requestId", out var cancel) && RequestId(cancel) is { } key)
                    {
                        lock (active) if (active.TryGetValue(key, out var job)) job.Cancel();
                    }
                    return;
                }
                if (RequestId(requestId) is not { } id) { await Error(null, -32600, "Invalid request ID"); return; }
                if (parameters.ValueKind != JsonValueKind.Object) { await Error(id, -32602, "Invalid params"); return; }
                if (method == "initialize")
                {
                    if (negotiated != null || !parameters.TryGetProperty("protocolVersion", out var v) || Field(v) is not string version)
                    { await Error(id, -32602, "Expected one initialize request with protocolVersion"); return; }
                    negotiated = Versions.FirstOrDefault(x => x == version) ?? Versions[0];
                    await Result(id, new { protocolVersion = negotiated, capabilities = new { tools = new { } },
                        serverInfo = new { name = "fari", version = "1.0" } });
                    return;
                }
                if (method == "ping") { await Result(id, new { }); return; }
                if (negotiated == null) { await Error(id, -32002, "Initialize Fari first"); return; }
                if (method == "tools/list") { await Result(id, Definitions()); return; }
                if (method != "tools/call") { await Error(id, -32601, "Method not found"); return; }
                var args = parameters.TryGetProperty("arguments", out var arguments) ? arguments : Empty;
                if (!parameters.TryGetProperty("name", out var tool) || tool.ValueKind != JsonValueKind.String ||
                    args.ValueKind != JsonValueKind.Object || Field(tool) is not string name || !Tools.ContainsKey(name))
                { await Error(id, -32602, "Invalid tool or arguments"); return; }
                CancellationTokenSource? owner = null;
                lock (active)
                {
                    if (active.Count < 16 && !active.ContainsKey(id))
                    {
                        owner = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                        active.Add(id, owner);
                    }
                }
                if (owner == null) { await ToolError(id, "Запрос уже выполняется или очередь занята."); return; }
                var copy = args.Clone();
                workers.RemoveAll(t => t.IsCompletedSuccessfully);
                workers.Add(Task.Run(() => Invoke(id, name, copy, negotiated, owner)));
            }
        }

        // Reading remains independent of tool execution so cancellation is
        // honored even during long recognition. Discard overlong lines in place.
        byte[] chunk = new byte[8192], line = new byte[MessageLimit];
        int used = 0;
        bool overflow = false;
        try
        {
            while (await stdin.ReadAsync(chunk, ct).ConfigureAwait(false) is int read && read > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    byte value = chunk[i];
                    if (value == '\n')
                    {
                        if (overflow) await Error(null, -32700, "Message too large").ConfigureAwait(false);
                        else if (used != 0) await Receive(line.AsMemory(0, used)).ConfigureAwait(false);
                        used = 0;
                        overflow = false;
                    }
                    else if (used < line.Length) line[used++] = value;
                    else overflow = true;
                }
            }
            if (overflow) await Error(null, -32700, "Message too large").ConfigureAwait(false);
            else if (used > 0) await Receive(line.AsMemory(0, used)).ConfigureAwait(false);
        }
        catch
        {
            stopping.Cancel();
            throw;
        }
        finally { await Task.WhenAll(workers).ConfigureAwait(false); }
    }
}
