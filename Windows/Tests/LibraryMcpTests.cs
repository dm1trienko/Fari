using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Fari.Tests.LibraryTests;

namespace Fari.Tests;

internal static class LibraryMcpTests
{
    private static string Rpc(object id, string method, object? fields = null) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = fields ?? new { } });
    private static string Init(string version = "2025-11-25") => Rpc(0, "initialize", new { protocolVersion = version });
    private static string Call(int id, string name, object? args = null) => Rpc(id, "tools/call", new { name, arguments = args ?? new { } });

    private static async Task<JsonElement[]> Exchange(McpServer server, params string[] lines)
    {
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"));
        using var stdout = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await server.RunAsync(stdin, stdout, timeout.Token);
        var text = Encoding.UTF8.GetString(stdout.ToArray());
        Check(!text.Contains("private.", StringComparison.Ordinal), "MCP leaked private UIDs or exception details");
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
    }

    private static JsonElement Reply(JsonElement[] results, int id) => results.Single(x => x.GetProperty("id").ValueKind == JsonValueKind.Number &&
        x.GetProperty("id").GetInt32() == id);
    private static JsonElement Body(JsonElement[] results, int id)
    {
        var result = Reply(results, id).GetProperty("result");
        Check(!result.TryGetProperty("isError", out _), $"MCP request {id} failed: {result}");
        var content = result.GetProperty("content")[0];
        var body = result.GetProperty("structuredContent");
        Check(content.GetProperty("type").GetString() == "text" && content.GetProperty("text").GetString() == body.GetRawText(),
              "text/structuredContent mismatch");
        return body;
    }

    private static string[] State(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .OrderBy(x => x).Select(x => x + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(x)))).ToArray();

    internal static async Task Run(string scratch)
    {
        string root = Path.Combine(scratch, "MCP");
        var directory = LibrarySwiftFixture.Create(root);
        var id = LibrarySwiftFixture.Id;
        var file = Directory.GetFiles(directory, "*.wav").Single();
        var before = State(root);
        var requests = new ConcurrentQueue<(string Path, string Model)>();
        var server = new McpServer(root, (path, model, ct) =>
        {
            requests.Enqueue((path, model));
            if (model == "bad") throw new IOException("private.exception");
            return Task.FromResult("Проверка модели");
        }, () => ["first", "second", "bad"]);

        var catalog = await Exchange(server,
            Rpc(-1, "tools/list"), Init(), """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            Rpc(1, "tools/list"), Call(2, "list_models"), Call(3, "list_recording_folders", new { limit = 1 }),
            Call(4, "list_recordings", new { query = "емкость", folder_id = "c2345678-abcd-ef01-2345-6789abcdef00" }),
            Call(5, "get_recording", new { id, start = 0.2, end = 0.5 }),
            Call(6, "get_recording", new { id, start = 0.7 }),
            Call(7, "list_recordings", new { query = "тезис" }), Rpc("ok", "ping"));
        Check(catalog.Length == 10 && Reply(catalog, -1).GetProperty("error").GetProperty("code").GetInt32() == -32002,
              "MCP handshake");
        Check(Reply(catalog, 0).GetProperty("result").GetProperty("protocolVersion").GetString() == "2025-11-25", "protocol version");
        Check(Reply(catalog, 1).GetProperty("result").GetProperty("tools").GetArrayLength() == 5, "tool count");
        Check(Body(catalog, 2).GetProperty("models")[0].GetProperty("selected").GetBoolean(), "selected model");
        Check(Body(catalog, 3).GetProperty("page").GetProperty("next_offset").GetInt32() == 1, "folder paging");
        var row = Body(catalog, 4).GetProperty("recordings")[0];
        Check(row.GetProperty("url").GetString() == $"fari://recording/{id:D}?t=0.1" &&
              row.GetProperty("match").GetString() == "Ёмкость системы", "search results and timestamp");
        var detail = Body(catalog, 5);
        Check(detail.GetProperty("tracks")[0].GetProperty("available").GetBoolean() &&
              File.Exists(detail.GetProperty("tracks")[0].GetProperty("path").GetString()), "available track path");
        Check(detail.GetProperty("phrases")[0].GetProperty("speaker").GetInt32() == 2 &&
              detail.GetProperty("bookmarks").GetArrayLength() == 1 && detail.GetProperty("events").GetArrayLength() == 1,
              "overlapping timeline bounds");
        Check(Body(catalog, 6).GetProperty("phrases").GetArrayLength() == 0, "phrase end is exclusive");
        Check(Body(catalog, 7).GetProperty("recordings")[0].GetProperty("url").GetString()!.EndsWith("?t=0.5"), "bookmark URL");
        Check(requests.IsEmpty && before.SequenceEqual(State(root)), "catalog launched recognition or wrote files");

        var media = await Exchange(server, Init(), Call(1, "transcribe_file", new { path = file }),
            Call(2, "transcribe_file", new { path = file, model = "second" }),
            Call(3, "transcribe_file", new { path = file, model = "bad" }));
        Check(requests.Count == 3 && Body(media, 1).GetProperty("model").GetString() == "first" &&
              Body(media, 2).GetProperty("text").GetString() == "Проверка модели", "speech delegation");
        Check(Reply(media, 3).GetProperty("result").GetProperty("isError").GetBoolean(), "raw transcribe failure");
        var invalid = await Exchange(server, Init(),
            Call(1, "list_models", new { path = file }), Call(2, "transcribe_file", new { path = "https://example.invalid/a.wav" }),
            Call(3, "transcribe_file", new { path = "../a.wav" }), Call(4, "transcribe_file", new { path = file, model = "absent" }),
            Call(5, "transcribe_file", new { path = Path.Combine(directory, "session.json") }),
            Call(6, "list_recordings", new { offset = true }), Call(7, "list_recordings", new { limit = 101 }),
            Call(8, "get_recording", new { id, start = 1, end = 0.5 }), Call(9, "get_recording", new { id = "bad" }),
            Call(10, "list_recordings", new { folder_id = Guid.NewGuid() }), Call(11, "list_recordings", new { query = new string('a', 257) }),
            Call(12, "transcribe_file", new { path = @"\\invalid-server\share\audio.wav" }),
            Call(13, "transcribe_file", new { path = Path.Combine(scratch, "missing.wav") }));
        foreach (int i in Enumerable.Range(1, 13))
            Check(Reply(invalid, i).GetProperty("result").GetProperty("isError").GetBoolean(), $"accepted invalid tool arguments {i}");
        Check(requests.Count == 3 && before.SequenceEqual(State(root)), "invalid request opened a file or altered catalog");
        var legacy = await Exchange(server, Init("2024-11-05"), Call(1, "list_models"));
        Check(!Reply(legacy, 1).GetProperty("result").TryGetProperty("structuredContent", out _), "legacy MCP compatibility");

        var malformed = await Exchange(server, "{", new string('x', 1_048_577),
                                         """{"jsonrpc":"2.0","id":"\uD800","method":"ping"}""",
                                         Init(), Rpc(1, "ping"), Rpc(2, "write"),
                                         Call(3, "remove_file"), """{"jsonrpc":"2.0","id":true,"method":"ping"}""");
        Check(malformed.Count(x => x.GetProperty("id").ValueKind == JsonValueKind.Null) == 4 &&
              Reply(malformed, 1).TryGetProperty("result", out _) && Reply(malformed, 2).TryGetProperty("error", out _) &&
              Reply(malformed, 3).TryGetProperty("error", out _), "MCP framing and unsupported methods");

        var blocking = new McpServer(root, async (_, _, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return "must never be delivered";
        }, () => ["first"]);
        var cancelled = await Exchange(blocking, Init(), Call(1, "transcribe_file", new { path = file }),
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}""", Rpc(2, "ping"));
        Check(cancelled.Length == 2 && Reply(cancelled, 2).TryGetProperty("result", out _), "request cancellation");

        using var owner = new RecordingLibrary(root);
        var open = new RecorderSession { Title = "Не завершена" };
        var active = owner.Create(open);
        string unfinished = Path.Combine(active, "session.json");
        var saved = File.ReadAllBytes(unfinished);
        var live = await Exchange(server, Init(), Call(1, "list_recordings"), Call(2, "get_recording", new { id = open.Id }));
        Check(Body(live, 1).GetProperty("page").GetProperty("total").GetInt32() == 1 &&
              Reply(live, 2).GetProperty("result").GetProperty("isError").GetBoolean(), "MCP exposed live recording");
        Check(saved.SequenceEqual(File.ReadAllBytes(unfinished)), "MCP repaired in-progress session");
        owner.AbandonEmpty(open.Id);
    }
}
