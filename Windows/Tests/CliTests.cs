using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Fari.Cli;

namespace Fari.Tests;

public static class CliTests
{
    private static void Check(bool success, string detail, [CallerLineNumber] int line = 0)
    {
        if (!success) throw new InvalidOperationException($"CLI test line {line}: {detail}");
    }

    private sealed record Result(int Status, string Output, string Error)
    {
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Output);
    }

    private static async Task<Result> Invoke(AppPaths paths, string[] args, CliApplication.Services? backend = null,
                                             string input = "", CancellationToken ct = default)
    {
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        int status = backend == null
            ? await CliApplication.RunAsync(args, paths, stdin, stdout, stderr, ct)
            : await CliApplication.Execute(args, paths, stdin, stdout, stderr, backend, ct);
        return new(status, Encoding.UTF8.GetString(stdout.ToArray()), Encoding.UTF8.GetString(stderr.ToArray()));
    }

    // Runs inside the headless Avalonia dispatcher, separately from CLI tests.
    public static async Task RefreshHistory()
    {
        string scratch = Directory.CreateTempSubdirectory("fari-cli-refresh-").FullName;
        try
        {
            var paths = AppPaths.FromRoot(scratch);
            var alerts = new List<string>();
            using var ui = new FileWorkspace(paths.Data, () => "tiny", (_, _, _, _) =>
                throw new InvalidOperationException("Unexpected recognition"), alerts.Add);
            var archive = new FileArchive(paths.Data, alerts.Add);
            string source = Path.Combine(scratch, "Тест.wav");
            File.WriteAllBytes(source, RecordingWav.Header(0));
            void Publish(string text) => archive.AppendExternal("cli", source, "tiny", false, text,
                [new RecorderPhrase { Text = text, Start = 0, End = 1 }], default);
            var voice = ui.AddDictation("Только текст", "tiny", "");
            Check(voice.HasValue && ui.AddDictation("  ", "tiny", null) == null, "text-only ID");
            var revision = ui.StoreRevisionAsync(voice!.Value, "Обработано", default);
            Publish("Новый файл");
            ui.RefreshExternalTranscripts();
            Check(ui.Entries.Count == 1, "refresh interrupted an automatic revision");
            await revision;
            var saved = ui.Entries.Single();
            Check(saved.Revision == "Обработано", "text-only revision");
            int changes = 0;
            ui.Changed += () => changes++;
            ui.ConfirmingDeletion = true;
            ui.RefreshExternalTranscripts();
            Check(changes == 0 && ui.Entries.Count == 1, "refresh during a delete confirmation");
            ui.ConfirmingDeletion = false;
            ui.RefreshExternalTranscripts();
            ui.RefreshExternalTranscripts();
            Check(changes == 1 && ui.Entries.Count == 2 && ReferenceEquals(saved, ui.Entries.Single(x => x.Id == voice)),
                "replaced an existing object or duplicated entries");
            var draft = ui.Entries.Single(x => x.Origin == "cli");
            draft.Phrases[0].Text = "Локальная правка";
            ui.SetPaused(true);
            ui.Add([source]);
            var queued = ui.Entries.Single(x => x.Active);
            Publish("Второй файл");
            ui.RefreshExternalTranscripts();
            Check(ui.Entries.Count == 3 && ui.Added == queued.Id, "refresh changed a pending queue");
            ui.Cancel(queued.Id);
            ui.RemoveFromQueue(queued.Id);
            var orphan = Path.Combine(Directory.CreateDirectory(Path.Combine(paths.Data, "Dictations")).FullName,
                $"{Guid.NewGuid():D}.wav");
            File.WriteAllBytes(orphan, [1, 2, 3]);
            ui.RefreshExternalTranscripts();
            Check(ui.Entries.Count == 3 && ui.Entries.Single(x => x.Id == draft.Id).Phrases[0].Text == "Локальная правка" &&
                File.ReadAllBytes(orphan).SequenceEqual(new byte[] { 1, 2, 3 }) && alerts.Count == 0, "draft or orphan changed");
            ui.Delete(draft.Id);
            ui.RefreshExternalTranscripts();
            Check(ui.Entries.Count == 2 && ui.Entries.All(x => x.Id != draft.Id), "deleted transcript reappeared");
            ui.Dispose();
            Publish("После закрытия");
            ui.RefreshExternalTranscripts();
            Check(ui.Entries.Count == 2 && alerts.Count == 0, "refresh after close");
        }
        finally { Directory.Delete(scratch, true); }
    }

    public static async Task Run()
    {
        string scratch = Directory.CreateTempSubdirectory("fari-cli-tests-").FullName;
        try
        {
            var paths = AppPaths.FromRoot(scratch);
            var help = await Invoke(paths, ["--help"]);
            var version = await Invoke(paths, ["--version"]);
            var list = await Invoke(paths, ["list-models"]);
            bool tinyOnly = TranscriptModels.TinyOnly;
            string preferred = tinyOnly ? "tiny" : "giga";
            Check(help is { Status: 0, Error.Length: 0 } && help.Output.Contains("--no-history") &&
                help.Output.Contains("--speakers") == !tinyOnly && help.Output.Contains("giga") == !tinyOnly, "help");
            Check(version.Status == 0 && version.Output.StartsWith("Fari CLI "), "version");
            Check(list.Status == 0 && list.Json.GetProperty("models").GetArrayLength() == (tinyOnly ? 1 : 3), "real model catalog");
            Check(!Directory.Exists(paths.Data) && !Directory.Exists(paths.DefaultLibrary), "read command changed app data");

            string chosen = Path.Combine(scratch, "Свои записи");
            var directory = LibrarySwiftFixture.Create(chosen);
            string file = Directory.GetFiles(directory, "*.wav").Single();
            var existing = File.ReadAllBytes(file);
            await CheckNative(AppPaths.FromRoot(Path.Combine(scratch, "native")), file);
            new PreferencesStore(paths).Save(new Preferences { Model = "giga", Language = "ru,en", LibraryPath = chosen });
            string receipt = File.ReadAllText(paths.Settings);
            int calls = 0;
            string? lastLanguage = null;
            var fake = new CliApplication.Services(() => ["tiny", "giga"], () => true, (path, model, language, speakers, token) =>
            {
                Check(File.Exists(path) && model is "tiny" or "giga", "wrong media or model");
                Check(!tinyOnly || model == "tiny" && !speakers, "x86 caller requested x64 service");
                token.ThrowIfCancellationRequested();
                lastLanguage = language;
                Interlocked.Increment(ref calls);
                IReadOnlyList<RecorderPhrase> items =
                [
                    new() { Start = 0.125, End = 1.5, Text = "Привет!", Speaker = speakers ? 1 : null },
                    new() { Start = 90061.123, End = 90061.123, Text = "Вторая строка.", Speaker = speakers ? 2 : null }
                ];
                return Task.FromResult(items);
            });
            var catalog = await Invoke(paths, ["list-models"], fake);
            var selected = catalog.Json.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("selected").GetBoolean());
            Check(selected.GetProperty("id").GetString() == preferred && selected.GetProperty("installed").GetBoolean() &&
                  (tinyOnly ? selected.GetProperty("aliases").GetArrayLength() == 0
                      : selected.GetProperty("aliases")[0].GetString() == "gigaam-v4"),
                  "selected model not read from preferences");
            var defaults = await Invoke(paths, ["transcribe", file], fake);
            Check(defaults.Status == 0 && defaults.Error == "" && defaults.Json.GetProperty("model").GetString() == preferred &&
                  defaults.Json.GetProperty("text").GetString() == "Привет! Вторая строка.", "JSON default");
            Check(!defaults.Json.GetProperty("phrases")[0].TryGetProperty("speaker", out _), "unsolicited speaker");
            var text = await Invoke(paths, ["transcribe", file, "--model", "tiny", "--output", "text", "--no-history"], fake);
            Check(text is { Status: 0, Output: "Привет! Вторая строка.\n", Error: "" } && lastLanguage == "ru,en",
                  "text output or configured language");
            string[] labels = tinyOnly ? [] : ["--speakers"];
            var srt = await Invoke(paths, ["transcribe", file, ..labels, "--output", "srt"], fake);
            Check(srt.Status == 0 && srt.Output == "1\r\n00:00:00,125 --> 00:00:01,500\r\n" +
                (tinyOnly ? "" : "Голос 1 · ") + "Привет!\r\n\r\n2\r\n25:01:01,123 --> 25:01:01,124\r\n" +
                (tinyOnly ? "" : "Голос 2 · ") + "Вторая строка.\r\n\r\n", "SRT cue format");
            var identified = await Invoke(paths, ["--transcribe", file, "--model", "tiny", "--language", "ru", ..labels, "--no-history"], fake);
            bool labeled = identified.Json.GetProperty("phrases")[1].TryGetProperty("speaker", out var who);
            Check((tinyOnly ? !labeled : labeled && who.GetInt32() == 2) && lastLanguage == "ru", "speaker labels or language");
            string[][] invalid =
            [
                ["bogus"], ["--mcp", "extra"], ["transcribe"], ["transcribe", "relative.wav"],
                ["list-models", "--no-history"], ["--mcp", "--no-history", "--no-history"],
                ["transcribe", file, "--no-history", "--no-history"],
                ["transcribe", "https://example.invalid/a.wav"], ["transcribe", file, "--model", "invalid"],
                ["transcribe", file, "--output"], ["transcribe", file, "--output", "xml"],
                ["transcribe", file, "--speakers", "--speakers"], ["transcribe", file, "--model", "tiny", "--model", "giga"],
                tinyOnly ? ["transcribe", file, "--model", "giga"] : ["transcribe", file, "--language", "ru"],
                ["transcribe", file, "--model", "tiny", "--language", "bad"],
                ["transcribe", file, "--model", "tiny", "--language", "en", "--language", "ru"],
                ["transcribe", file, "--output", "json", "--output", "text"], ["transcribe", file, "--download"]
            ];
            foreach (var args in invalid)
            {
                var response = await Invoke(paths, args, fake);
                Check(response is { Status: 2, Output.Length: 0, Error.Length: > 0 }, "invalid arguments accepted");
            }
            var unavailable = await Invoke(paths, ["transcribe", file, "--model", "gigaMultilingual"], fake);
            var noSpeakers = await Invoke(paths, ["transcribe", file, "--speakers"], fake with { HasSpeakers = () => false });
            var wrongType = await Invoke(paths, ["transcribe", paths.Settings], fake);
            int blocked = tinyOnly ? 2 : 1;
            Check(unavailable.Status == blocked && noSpeakers.Status == blocked && wrongType.Status == 1 && calls == 4, "silent fallback");
            if (tinyOnly)
                Check((await Invoke(paths, ["transcribe", file, "--speakers"], fake)).Status == 2 && calls == 4,
                    "x86 enabled speaker labels on a shared installation");
            var cancelled = await Invoke(paths, ["transcribe", file], fake, ct: new CancellationToken(true));
            Check(cancelled is { Status: 130, Output.Length: 0 } && calls == 4, "cancel ignored");

            var hello = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""";
            var query = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"list_recordings"}}""";
            var transcribe = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "transcribe_file", arguments = new { path = file } } });
            var mcp = await Invoke(paths, ["--mcp"], fake, $"{hello}\n{query}\n{transcribe}\n");
            var replies = mcp.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToDictionary(j => j.GetProperty("id").GetInt32());
            Check(mcp is { Status: 0, Error.Length: 0 } && replies.Count == 3 && calls == 5, "MCP framing");
            Check(replies[1].GetProperty("result").GetProperty("structuredContent").GetProperty("recordings")[0]
                  .GetProperty("id").GetGuid() == LibrarySwiftFixture.Id, "wrong library root");
            Check(replies[2].GetProperty("result").GetProperty("structuredContent").GetProperty("model").GetString() == preferred &&
                  lastLanguage == "ru,en", "MCP model or language selection");
            Check(receipt == File.ReadAllText(paths.Settings) && existing.SequenceEqual(File.ReadAllBytes(file)) &&
                  !Directory.Exists(paths.DefaultLibrary) && !Directory.Exists(paths.Models), "CLI changed preferences, input or models");
            var history = new FileArchive(paths.Data, message => throw new InvalidOperationException(message));
            var records = history.Load("tiny");
            Check(records.Count == 3, $"expected three saved transcripts, received {records.Count}");
            Check(records.All(row => row is { Ready: true, InQueue: false, Dictation: false,
                Audio: null, Phrases.Length: 2 } && row.Model == preferred && row.Name == Path.GetFileName(file) &&
                row.Source == LibraryFiles.Normalize(file) && row.Phrases[0].Start == .125), "unexpected history row or loss of source and timing");
            if (tinyOnly) Check(records.All(row => !row.Speakers), "x86 history labels");
            else Check(records.Single(row => row.Speakers) is { Origin: "cli" } speaker &&
                speaker.Phrases[1].Speaker == 2 && speaker.Text == "Голос 1 · Привет!\nГолос 2 · Вторая строка.", "speaker history");
            Check(records.Single(row => row.Origin == "mcp").Text == defaults.Json.GetProperty("text").GetString(),
                "MCP history");
            await CheckExternalWrites(AppPaths.FromRoot(Path.Combine(scratch, "external")), file, hello);
        }
        finally { Directory.Delete(scratch, true); }
    }

    private static async Task CheckNative(AppPaths paths, string silencePath)
    {
        string assets = Environment.GetEnvironmentVariable("FARI_SPEECH_DIR") ?? AppContext.BaseDirectory;
        string tools = Path.Combine(assets, "Media");
        string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        using var speech = new SpeechService(assets, paths.Models);
        if (!speech.AvailableModels.Contains("tiny") || !File.Exists(Path.Combine(tools, "ffmpeg" + suffix)) ||
            !File.Exists(Path.Combine(tools, "ffprobe" + suffix))) return;
        using var speakers = new SpeakerService(paths.Data);
        var backend = CliApplication.Bind(paths, speech, speakers, new MediaTools(tools));
        var silence = await Invoke(paths, ["transcribe", silencePath, "--model", "tiny", "--language", "ru", "--no-history"], backend);
        Check(silence is { Status: 0, Error.Length: 0 } && silence.Json.GetProperty("text").GetString() == "" &&
            silence.Json.GetProperty("phrases").GetArrayLength() == 0, "native CLI on silent WAV");
        var fixture = Environment.GetEnvironmentVariable("FARI_SPEECH_WAV");
        if (!string.IsNullOrWhiteSpace(fixture))
        {
            string path = Path.GetFullPath(fixture);
            var spoken = await Invoke(paths, ["transcribe", path], backend);
            Check(spoken is { Status: 0, Error.Length: 0 } && !string.IsNullOrWhiteSpace(spoken.Json.GetProperty("text").GetString()),
                "native CLI on voiced sample");
            string hello = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""";
            string call = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "transcribe_file", arguments = new { path } } });
            var mcp = await Invoke(paths, ["--mcp", "--no-history"], backend, $"{hello}\n{call}\n");
            var response = mcp.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => JsonSerializer.Deserialize<JsonElement>(s)).Single(j => j.GetProperty("id").GetInt32() == 1);
            var rows = new FileArchive(paths.Data, message => throw new InvalidOperationException(message)).Load("tiny");
            Check(mcp is { Status: 0, Error.Length: 0 } && rows.Count == 1 && rows[0] is { Origin: "cli", Phrases.Length: > 0 } &&
                rows[0].Text == spoken.Json.GetProperty("text").GetString() &&
                response.GetProperty("result").GetProperty("structuredContent").GetProperty("text").GetString() == rows[0].Text,
                "native CLI or MCP output and history disagree");
            Console.WriteLine("PASS native CLI and MCP transcription, history and --no-history.");
        }
        Check(!Directory.Exists(paths.Temporary) || !Directory.EnumerateFiles(paths.Temporary).Any(), "temporary WAV leaked");
    }

    private static async Task CheckExternalWrites(AppPaths paths, string file, string hello)
    {
        string records = Path.Combine(paths.Data, "Transcripts");
        var fake = new CliApplication.Services(() => ["tiny", "giga", "gigaMultilingual"], () => true,
            (_, model, _, _, _) => Task.FromResult<IReadOnlyList<RecorderPhrase>>([new() { Text = model, End = 1 }]));
        string Call(string model) => JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = "transcribe_file", arguments = new { path = file, model } } });
        const string definitions = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
        const string list = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_models"}}""";
        static JsonElement Reply(Result response, int id) => response.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => JsonSerializer.Deserialize<JsonElement>(s)).Single(j => j.GetProperty("id").GetInt32() == id)
            .GetProperty("result");
        static bool ReadOnly(Result response) => Reply(response, 1).GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "transcribe_file")
            .GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean();

        bool tinyOnly = TranscriptModels.TinyOnly;
        string toolModel = tinyOnly ? "tiny" : "giga";
        string cliModel = tinyOnly ? "tiny" : "gigaMultilingual";
        var catalog = await Invoke(paths, ["--mcp"], fake, $"{hello}\n{definitions}\n{list}\n");
        Check(!ReadOnly(catalog) && Reply(catalog, 3).GetProperty("structuredContent").GetProperty("models")
            .GetArrayLength() == (tinyOnly ? 1 : 3), "incorrect MCP tool hints or duplicate models");
        foreach (var (alias, canonical) in new[] { ("gigaam-v4", "giga"), ("gigaam-multilingual-v2", "gigaMultilingual") })
        {
            var command = await Invoke(paths, ["transcribe", file, "--model", alias, "--no-history"], fake);
            var tool = await Invoke(paths, ["--mcp", "--no-history"], fake, $"{hello}\n{definitions}\n{Call(alias)}\n");
            Check(ReadOnly(tool), "MCP read-only hint");
            if (tinyOnly)
                Check(command.Status == 2 && Reply(tool, 2).GetProperty("isError").GetBoolean(), "x86 accepted an x64 alias");
            else
                Check(command.Status == 0 && command.Json.GetProperty("text").GetString() == canonical &&
                    Reply(tool, 2).GetProperty("structuredContent").GetProperty("text").GetString() == canonical, "CLI or MCP alias");
        }
        var silence = fake with { Recognize = (_, _, _, _, _) =>
            Task.FromResult<IReadOnlyList<RecorderPhrase>>([new() { Text = "  " }]) };
        var silent = await Invoke(paths, ["transcribe", file], silence);
        var request = $"{hello}\n{Call(toolModel)}\n";
        var empty = await Invoke(paths, ["--mcp"], silence, request);
        Check(silent.Json.GetProperty("text").GetString() == "" &&
            Reply(empty, 2).GetProperty("structuredContent").GetProperty("text").GetString() == "", "silence");
        var failed = fake with { Recognize = (_, _, _, _, _) => throw new InvalidDataException("Сбой") };
        Check((await Invoke(paths, ["transcribe", file], failed)).Status == 1 &&
            Reply(await Invoke(paths, ["--mcp"], failed, request), 2).GetProperty("isError").GetBoolean(), "model failure");
        using var cancel = new CancellationTokenSource();
        var stopped = fake with { Recognize = (path, model, language, speakers, token) =>
        {
            cancel.Cancel();
            return fake.Recognize(path, model, language, speakers, token);
        } };
        Check((await Invoke(paths, ["transcribe", file], stopped, ct: cancel.Token)).Status == 130, "late cancel");
        var large = fake with { Recognize = (_, _, _, _, _) =>
            Task.FromResult<IReadOnlyList<RecorderPhrase>>([new() { Text = new string('"', 4 * 1024 * 1024) }]) };
        Check(Reply(await Invoke(paths, ["--mcp"], large, request), 2).GetProperty("isError").GetBoolean(), "oversized MCP response");
        Check(!Directory.Exists(paths.Data), "history created by read-only, empty, failed, cancelled or oversized command");

        Directory.CreateDirectory(paths.Data);
        File.WriteAllText(records, "keep");
        var warning = await Invoke(paths, ["transcribe", file], fake);
        var warnTool = Reply(await Invoke(paths, ["--mcp"], fake, request), 2).GetProperty("structuredContent");
        Check(warning.Status == 0 && warning.Error.Contains(FileArchive.SaveWarning) && warning.Json.GetProperty("text").GetString() == "tiny" &&
            warnTool.GetProperty("text").GetString() == toolModel && warnTool.GetProperty("historyWarning").GetString() == FileArchive.SaveWarning &&
            File.ReadAllText(records) == "keep", "failed history save discarded text or replaced unrelated file");
        File.Delete(records);
        Directory.CreateDirectory(records);
        string corrupt = Path.Combine(records, $"{Guid.NewGuid():D}.json");
        File.WriteAllText(corrupt, "{");
        var writes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => i % 2 == 0
            ? Invoke(paths, ["transcribe", file, "--model", tinyOnly ? "tiny" : "gigaam-multilingual-v2"], fake)
            : Invoke(paths, ["--mcp"], fake, request))));
        var archive = new FileArchive(paths.Data, _ => { });
        var rows = archive.ReadExternal(new HashSet<Guid>());
        Check(writes.All(r => r is { Status: 0, Error.Length: 0 }) && rows.Count == 8 &&
            rows.Count(x => x.Origin == "cli" && x.Model == cliModel) == 4 &&
            rows.Count(x => x.Origin == "mcp" && x.Model == toolModel) == 4 && rows.Select(x => x.Id).Distinct().Count() == 8 &&
            Directory.EnumerateFiles(records).Count() == 9 && File.ReadAllText(corrupt) == "{", "concurrent append or corrupt file handling");
        var known = rows.Select(row => row.Id).ToHashSet();
        archive.Save(rows[0] with { Id = Guid.NewGuid(), InQueue = true, Phase = FilePhase.Waiting });
        archive.Save(rows[0] with { Id = Guid.NewGuid(), Source = "../outside.wav" });
        archive.Save(rows[0] with { Id = Guid.NewGuid(), Dictation = true, Source = null });
        File.WriteAllBytes(Path.Combine(records, ".unfinished.part"), RecorderCodec.Serialize(rows[0] with { Id = Guid.NewGuid() }));
        Check(archive.ReadExternal(known).Count == 0 && archive.Load("tiny").Count == 8,
            "malformed external manifest entered the queue or became a dictation");
        if (!OperatingSystem.IsWindows())
        {
            var linked = AppPaths.FromRoot(Path.Combine(paths.Data, "linked"));
            Directory.CreateDirectory(linked.Data);
            var target = Directory.CreateDirectory(Path.Combine(paths.Data, "outside"));
            var link = Directory.CreateSymbolicLink(Path.Combine(linked.Data, "Transcripts"), target.FullName);
            try
            {
                var result = await Invoke(linked, ["transcribe", file], fake);
                Check(result.Status == 0 && result.Error.Contains(FileArchive.SaveWarning) && !target.EnumerateFileSystemInfos().Any(),
                    "wrote through a symbolic link");
            }
            finally { link.Delete(); }
        }
    }
}
