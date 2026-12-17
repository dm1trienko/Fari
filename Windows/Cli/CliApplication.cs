using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fari.Cli;

public static class CliApplication
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static string ModelHelp => TranscriptModels.TinyOnly
        ? "Используются tinyASR и язык из настроек Fari. По умолчанию выводится JSON."
        : """
          По умолчанию используются модель и язык из настроек Fari и формат JSON.
          Также подходят имена моделей macOS gigaam-v4 и gigaam-multilingual-v2.
          Параметр --language доступен только для tiny.
          Для --speakers заранее установи модуль разделения голосов в Fari.
          """;
    private static string Help => $"""
        Fari CLI
        Локальное распознавание аудио и видео без запуска окна Fari.

          Fari.Cli.exe list-models
          Fari.Cli.exe transcribe <полный путь> [--model {string.Join('|', TranscriptModels.Supported)}]
                       [--language auto|ru|en|uk|ru,en]
                       [--output json|text|srt]{(TranscriptModels.TinyOnly ? "" : " [--speakers]")} [--no-history]
          Fari.Cli.exe --mcp [--no-history]
          Fari.Cli.exe --version
          Fari.Cli.exe --help

        {ModelHelp}
        Готовый текст и путь к файлу попадают в историю Fari. Для разовой
        расшифровки без сохранения добавь --no-history.
        Максимальный размер файла 8 ГиБ. Результат выводится в UTF-8.
        """;
    private sealed class Usage(string message) : Exception(message);
    private sealed record Options(string Path, string? Model, string? Language, string Output, bool Speakers, bool History);
    internal sealed record Services(Func<IReadOnlyList<string>> Installed, Func<bool> HasSpeakers,
        Func<string, string, string, bool, CancellationToken, Task<IReadOnlyList<RecorderPhrase>>> Recognize);

    internal static Services Bind(AppPaths paths, SpeechService speech, SpeakerService speakers, MediaTools media)
    {
        var jobs = new AudioJobs(media, speech, speakers, paths.Temporary);
        var quiet = new InlineProgress<double>(_ => { });
        return new Services(() => speech.AvailableModels, () => speakers.Installed,
            (path, model, language, identify, token) =>
            {
                speech.Language = language;
                return jobs.FileAsync(path, model, quiet, token, identify);
            });
    }

    private static Options Parse(string[] args)
    {
        if (args.Length < 2 || !Path.IsPathFullyQualified(args[1]) || args[1].StartsWith(@"\\", StringComparison.Ordinal) ||
            args[1].StartsWith("//", StringComparison.Ordinal))
            throw new Usage("Укажи полный путь к локальному аудио или видеофайлу.");
        string? model = null, language = null, output = null;
        bool speakers = false, history = true;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--model" when model == null && i + 1 < args.Length:
                    model = TranscriptModels.Canonical(args[++i]);
                    if (!TranscriptModels.Supported.Contains(model))
                        throw new Usage(TranscriptModels.TinyOnly ? TranscriptModels.TinyOnlyMessage
                            : "Проверь идентификатор модели через list-models.");
                    break;
                case "--language" when language == null && i + 1 < args.Length:
                    language = args[++i];
                    if (language is not ("auto" or "ru" or "en" or "uk" or "ru,en"))
                        throw new Usage("Для --language выбери auto, ru, en, uk или ru,en.");
                    break;
                case "--output" when output == null && i + 1 < args.Length:
                    output = args[++i];
                    if (output is not ("json" or "text" or "srt")) throw new Usage("Для --output выбери json, text или srt.");
                    break;
                case "--speakers" when !speakers:
                    if (TranscriptModels.TinyOnly) throw new Usage("Разделение голосов недоступно в 32-разрядной версии Fari.");
                    speakers = true;
                    break;
                case "--no-history" when history: history = false; break;
                default: throw new Usage("Проверь аргументы и не повторяй параметры.");
            }
        }
        return new Options(args[1], model, language, output ?? "json", speakers, history);
    }

    private static async Task<RecorderPhrase[]> Recognize(Services backend, string path, string model,
        string language, bool speakers, CancellationToken token)
    {
        var result = await backend.Recognize(path, model, language, speakers, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result.Any(p => !FileArchive.ValidPhrase(p)))
            throw new InvalidDataException("Проверь время и текст фрагментов расшифровки.");
        return result.Where(p => !string.IsNullOrWhiteSpace(p.Text))
            .Select(p => p with { Speaker = speakers ? p.Speaker : null }).ToArray();
    }

    private static string Label(RecorderPhrase p, bool speakers) =>
        speakers && p.Speaker is int n ? $"Голос {n} · {p.Text}" : p.Text;

    private static string Text(IReadOnlyList<RecorderPhrase> phrases, bool speakers) =>
        string.Join(speakers ? "\n" : " ", phrases.Select(p => Label(p, speakers)));

    private static string Subtitles(IReadOnlyList<RecorderPhrase> phrases, bool speakers)
    {
        static long Milliseconds(double t)
        {
            if (!double.IsFinite(t) || t < 0 || t > 1_000_000_000)
                throw new InvalidDataException("Проверь время фрагмента расшифровки.");
            return (long)Math.Round(t * 1000, MidpointRounding.AwayFromZero);
        }
        static string Stamp(long ms) => FormattableString.Invariant($"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}");
        var result = new StringBuilder();
        for (int i = 0; i < phrases.Count; i++)
        {
            var p = phrases[i];
            long start = Milliseconds(p.Start);
            long end = Math.Max(start + 1, Milliseconds(p.End));
            result.Append(i + 1).Append("\r\n").Append(Stamp(start)).Append(" --> ").Append(Stamp(end)).Append("\r\n")
                  .Append(Label(p, speakers).ReplaceLineEndings("\r\n")).Append("\r\n\r\n");
        }
        return result.ToString();
    }

    private static async Task Write(Stream stream, string text, CancellationToken ct)
    {
        if (text.Length != 0 && !text.EndsWith('\n')) text += "\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task<int> RunAsync(string[] args, AppPaths paths, Stream stdin, Stream stdout, Stream stderr,
                                      CancellationToken ct = default) =>
        Execute(args, paths, stdin, stdout, stderr, null, ct);

    internal static async Task<int> Execute(string[] args, AppPaths paths, Stream stdin, Stream stdout, Stream stderr,
                                             Services? backend, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (args is [] or ["--help"])
            {
                await Write(stdout, Help, ct).ConfigureAwait(false);
                return 0;
            }
            if (args is ["--version"])
            {
                await Write(stdout, "Fari CLI " + typeof(CliApplication).Assembly.GetName().Version?.ToString(3), ct).ConfigureAwait(false);
                return 0;
            }
            var options = args[0] is "transcribe" or "--transcribe" ? Parse(args) : null;
            bool mcp = args is ["--mcp"] or ["--mcp", "--no-history"];
            if (options == null && !mcp && args is not ["list-models" or "--list-models"])
                throw new Usage("Неизвестная команда или лишний параметр.");

            var settings = new PreferencesStore(paths).Read();
            string preferred = TranscriptModels.Preferred(settings.Model);
            using var speech = backend == null ? new SpeechService(null, paths.Models) : null;
            using var speakers = backend == null ? new SpeakerService(paths.Data) : null;
            backend ??= Bind(paths, speech!, speakers!, new MediaTools());

            var history = options?.History == true || args is ["--mcp"] ? new FileArchive(paths.Data, _ => { }) : null;
            if (mcp)
            {
                var server = new McpServer(settings.LibraryPath ?? paths.DefaultLibrary,
                    async (path, model, token) =>
                    {
                        var items = await Recognize(backend, path, model, settings.Language, false, token).ConfigureAwait(false);
                        return new McpServer.Transcript(Text(items, false), items);
                    },
                    () => backend.Installed().Where(TranscriptModels.Supported.Contains)
                        .OrderByDescending(model => model == preferred).ToArray(), history);
                await server.RunAsync(stdin, stdout, ct).ConfigureAwait(false);
                return 0;
            }

            var installed = backend.Installed();
            if (options == null)
            {
                var models = TranscriptModels.Supported.Select(id => new
                {
                    id, aliases = TranscriptModels.Aliases(id),
                    name = id switch { "giga" => "GigaAM v4", "gigaMultilingual" => "GigaAM Multilingual v2", _ => "tinyASR" },
                    installed = installed.Contains(id), selected = preferred == id
                });
                await Write(stdout, JsonSerializer.Serialize(new { models }, Json), ct).ConfigureAwait(false);
                return 0;
            }

            string selected = options.Model ?? preferred;
            if (selected != "tiny" && options.Language != null)
                throw new Usage("Параметр --language доступен только для --model tiny.");
            if (!installed.Contains(selected))
                throw new InvalidOperationException(selected == "tiny"
                    ? "Не найдены файлы tinyASR. Запусти Fari.Cli.exe из полного комплекта Fari."
                    : "Модель не установлена. Установи ее в настройках Fari или выбери другую через --model.");
            if (options.Speakers && !backend.HasSpeakers())
                throw new InvalidOperationException("Сначала установи модуль разделения голосов в настройках Fari.");
            using var input = LocalMediaFile.Open(options.Path);
            var phrases = await Recognize(backend, input.Name, selected, options.Language ?? settings.Language, options.Speakers, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            string text = Text(phrases, options.Speakers);
            var output = options.Output switch
            {
                "text" => text,
                "srt" => Subtitles(phrases, options.Speakers),
                _ => JsonSerializer.Serialize(new
                {
                    model = selected, text,
                    phrases = phrases.Select(p => new { p.Start, p.End, p.Text, speaker = options.Speakers ? p.Speaker : null })
                }, Json)
            };
            await Write(stdout, output, ct).ConfigureAwait(false);
            try { history?.AppendExternal("cli", input.Name, selected, options.Speakers, text, phrases, ct); }
            catch (Exception ex) when (LibraryFiles.IsFileProblem(ex))
            {
                await Write(stderr, FileArchive.SaveWarning, CancellationToken.None).ConfigureAwait(false);
            }
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 130; }
        catch (Usage error)
        {
            await Write(stderr, error.Message + " Справка доступна по --help.", CancellationToken.None).ConfigureAwait(false);
            return 2;
        }
        catch (Exception error)
        {
            string message = error switch
            {
                InvalidDataException or InvalidOperationException or ArgumentException => error.Message,
                UnauthorizedAccessException => "Нет доступа к файлу или папке Fari.",
                FileNotFoundException or DirectoryNotFoundException => "Файл или папка недоступны. Проверь путь и комплект Fari.",
                IOException => "Не удалось прочитать файл или сохранить временные данные.",
                _ => "Не удалось завершить операцию. Проверь комплект Fari и выбранную модель."
            };
            await Write(stderr, message, CancellationToken.None).ConfigureAwait(false);
            return 1;
        }
    }

    public static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; stop.Cancel(); }
        Console.CancelKeyPress += Cancel;
        try
        {
            return await RunAsync(args, AppPaths.Current, Console.OpenStandardInput(), Console.OpenStandardOutput(),
                                  Console.OpenStandardError(), stop.Token).ConfigureAwait(false);
        }
        finally { Console.CancelKeyPress -= Cancel; }
    }
}
