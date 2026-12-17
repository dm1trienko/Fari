using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fari.Tests;

public static class StyleTests
{
    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException("Style: " + reason);
    }

    private static async Task Expected<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Style: expected " + typeof(T).Name);
    }

    public static async Task Run()
    {
        var path = Path.Combine(Path.GetTempPath(), "fari-style-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            await Editing();
            await Transfer(path);
            await Archive(path);
            await Lifecycle(path);
        }
        finally { Directory.Delete(path, true); }
    }

    private static async Task Editing()
    {
        Check(new StyleProfile().Style == TranscriptStyle.Original, "off by default");
        const string input = "  ну да да встреча в 15:30  \r\n    var a = true;\n~~~\nтест\n~~~\n";
        int calls = 0;
        var edited = await StyleText.EditAsync(input, null, (prompt, _) =>
        {
            calls++;
            Check(prompt.Contains("ну да да встреча в 15:30") && !prompt.Contains("var a"), "source data and code fence");
            return Task.FromResult("Да, встреча в 15:30.");
        }, default);
        Check(calls == 1 && edited == "  Да, встреча в 15:30.  \r\n    var a = true;\n~~~\nтест\n~~~\n",
            "literal code and stable whitespace");
        Check(StyleText.Accept("можешь ты прислать", "Можете вы прислать, пожалуйста?", true), "personal style");
        foreach (var (before, after) in new (string, string)[]
        {
            ("в 16:20", "В 16:30."), ("не начинай", "Начинай"), ("Встреча с Олегом", "Встреча с Анной"),
            ("Приходил Алексей", "Приходил Александр"),
            ("смотри https://demo.example/item", "Смотри https://demo.example/page"),
            ("Я сказал «Нет»", "Я сказал «Да»"), ("Напиши письмо", "Вот письмо"),
            ("встреча завтра", "встреча завтра утром"), ("факт", "<think>факт"), ("факт", "")
        }) Check(!StyleText.Accept(before, after, true), "protect meaning and identifiers");
        Check(await StyleText.EditAsync("не надо", null, (_, _) => Task.FromResult("Надо"), default) == "не надо",
            "reject semantic drift");
        await Expected<ArgumentException>(() => StyleText.EditAsync("Слово", new string('Я', 1501),
            (_, _) => throw new Exception("rules length"), default));
        var longText = string.Concat(Enumerable.Repeat("Абзац для проверки длины. ", 93));
        int parts = 0;
        Check(await StyleText.EditAsync(longText, "Пример <|токен|>", (prompt, _) =>
        {
            parts++;
            Check(Encoding.UTF8.GetByteCount(prompt) <= 6000 && !prompt.Contains("<|токен|>"), "prompt budget");
            using var document = JsonDocument.Parse(prompt[(prompt.IndexOf('\n') + 1)..]);
            return Task.FromResult(document.RootElement.GetProperty("text").GetString()!);
        }, default) == longText && parts > 1, "long transcript, lossless partition");
        using var cts = new CancellationTokenSource();
        await Expected<OperationCanceledException>(() => StyleText.EditAsync(longText, null, (_, _) =>
        {
            cts.Cancel();
            return Task.FromResult("игнорировать");
        }, cts.Token));
    }

    private sealed class Fixture(byte[] data, bool resume) : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            token.ThrowIfCancellationRequested();
            var offset = request.Headers.Range?.Ranges.Single().From ?? 0;
            if (resume) Check(offset == 3, "resume from known byte count");
            else offset = 0;
            var content = new ByteArrayContent(data[(int)offset..]);
            if (resume) content.Headers.ContentRange = new ContentRangeHeaderValue(offset, data.Length - 1, data.Length);
            return Task.FromResult(new HttpResponseMessage(resume ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                { RequestMessage = request, Content = content });
        }
    }

    private static async Task Transfer(string path)
    {
        byte[] source = Encoding.UTF8.GetBytes("Фиктивные данные");
        string file = Path.Combine(path, "mock.gguf");
        var asset = new LocalEditor.Asset("mock", source.Length, Convert.ToHexString(SHA256.HashData(source)), "https://fixture.invalid/model");
        await File.WriteAllBytesAsync(file + ".part", source[..3]);
        var handler = new Fixture(source, true);
        using var client = new HttpClient(handler);
        long progress = 0;
        await LocalEditor.Download(client, asset, file, size => progress = size, default);
        Check(progress == source.Length && File.ReadAllBytes(file).SequenceEqual(source), "verified range transfer");
        await LocalEditor.Download(client, asset, file, _ => { }, default);
        Check(handler.Count == 1, "reuse only verified bytes");
        using var damaged = new HttpClient(new Fixture(new byte[source.Length], false));
        await Expected<InvalidDataException>(() => LocalEditor.Download(damaged, asset, file + ".bad", _ => { }, default));
        Check(!File.Exists(file + ".bad") && !File.Exists(file + ".bad.part"), "no activation on checksum failure");
        await Expected<InvalidDataException>(() => LocalEditor.Download(damaged, asset with { Size = 2 }, file + ".tiny", _ => { }, default));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Expected<OperationCanceledException>(() => LocalEditor.Download(client, asset, file, _ => { }, cancel.Token));
    }

    private static async Task Archive(string path)
    {
        static MemoryStream Zip(params string[] names)
        {
            var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
                foreach (string name in names) zip.CreateEntry(name);
            stream.Position = 0;
            return stream;
        }
        string runtime = Path.Combine(path, "test-runtime");
        Directory.CreateDirectory(runtime);
        using var traversal = Zip("../escape.dll");
        await Expected<InvalidDataException>(() => EditorProcess.ExtractAsync(traversal, runtime, default));
        Check(!File.Exists(Path.Combine(path, "escape.dll")), "zip traversal");
        using var zip = Zip("llama-completion.exe", "llama-completion-impl.dll", "llama-common.dll", "llama.dll",
            "ggml.dll", "ggml-base.dll", "ggml-cpu-x64.dll", "ggml-rpc.dll", "llama-server.exe");
        await EditorProcess.ExtractAsync(zip, runtime, default);
        Check(!File.Exists(Path.Combine(runtime, "ggml-rpc.dll")) && !File.Exists(Path.Combine(runtime, "llama-server.exe")),
            "no server or RPC backend");
        var command = EditorProcess.Command(runtime, "fixture");
        Check(command.ArgumentList.Contains("--offline") && command.ArgumentList.Contains("--single-turn") &&
            command.ArgumentList.Contains(@"\\.\pipe\fixture") && !command.ArgumentList.Contains("--prompt") &&
            command.RedirectStandardOutput && command.RedirectStandardError && !command.UseShellExecute, "private IPC");
        var args = command.ArgumentList;
        var biases = args.Zip(args.Skip(1)).Where(x => x.First == "--logit-bias").Select(x => x.Second);
        Check(LocalEditor.Model.Digest == "85a896a047553e842f25297ee5b031d64ff30147d9c4af17b1e4b394cd1fab87" &&
            biases.SequenceEqual(["100-inf", "98-inf"]), "verify thought token IDs when changing Gemma weights");
        const string input = "ну завтра мы мы обсудим проект";
        Check(!StyleText.Accept(input, "<|channel>thought\n<channel|>Завтра мы обсудим проект.", false) &&
            StyleText.Accept(input, "Завтра мы обсудим проект.", false), "Gemma returns only the edited sentence");
        Check(EditorProcess.Parse("Текст. [end of text]\r\n\n") == "Текст.", "output marker");
        await Expected<InvalidDataException>(() => Task.FromResult(EditorProcess.Parse("неполный ответ")));
    }

    private static async Task Lifecycle(string path)
    {
        using var editor = new LocalEditor(path);
        string folder = Path.Combine(path, "Styles", "Gemma4-E4B");
        Check(!editor.Installed && !editor.HasFiles && !Directory.Exists(folder), "no side effects on startup");
        await Expected<InvalidOperationException>(() => editor.EditAsync("Пример"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Expected<OperationCanceledException>(() => editor.InstallAsync(new Progress<double>(), cancelled.Token));
        Check(!Directory.Exists(folder), "cancel before network");
        Directory.CreateDirectory(folder);
        string partial = Path.Combine(folder, LocalEditor.Model.Name + ".part");
        await File.WriteAllTextAsync(partial, "test");
        string unrelated = Path.Combine(folder, "keep.txt");
        await File.WriteAllTextAsync(unrelated, "test");
        if (TranscriptModels.TinyOnly)
        {
            Check(!editor.HasFiles && !editor.Installed, "x86 exposed x64 editor files");
            await Expected<InvalidOperationException>(() => editor.InstallAsync(new Progress<double>()));
            await Expected<InvalidOperationException>(() => editor.RemoveAsync());
            Check(File.ReadAllText(partial) == "test" && Directory.EnumerateFiles(folder).Count() == 2,
                "x86 touched shared editor storage");
        }
        else
        {
            Check(editor.HasFiles && !editor.Installed, "partial download is not installed");
            await editor.RemoveAsync();
            Check(!File.Exists(partial) && File.Exists(unrelated), "remove only managed model files");
        }
        editor.Dispose();
        await Expected<ObjectDisposedException>(() => editor.RemoveAsync());
    }
}
