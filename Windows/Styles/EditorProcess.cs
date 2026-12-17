using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace Fari;

internal static class EditorProcess
{
    private const string Executable = "llama-completion.exe";
    private static readonly string[] Required =
        [Executable, "llama-completion-impl.dll", "llama-common.dll", "llama.dll", "ggml.dll", "ggml-base.dll"];
    private static readonly string[] Optional = ["libomp.dll", "mtmd.dll", "LICENSE-LLVM-OpenMP"];

    internal static async Task ExtractAsync(Stream verifiedZip, string destination, CancellationToken token)
    {
        using var archive = new ZipArchive(verifiedZip, ZipArchiveMode.Read, true);
        var extracted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var item in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string name = item.FullName;
            if (name.IndexOfAny(['/', '\\', ':']) >= 0 || name != item.Name || name.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException("Проверь архив локального редактора.");
            bool cpu = name.StartsWith("ggml-cpu", StringComparison.Ordinal) && name.EndsWith(".dll", StringComparison.Ordinal)
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');
            if (!cpu && !Required.Contains(name) && !Optional.Contains(name)) continue;
            total = checked(total + item.Length);
            if (total > 256L * 1024 * 1024 || !extracted.Add(name))
                throw new InvalidDataException("Неверный размер или состав архива редактора.");
            await using var target = new FileStream(Path.Combine(destination, name), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
            await using var source = item.Open();
            await source.CopyToAsync(target, token).ConfigureAwait(false);
        }
        if (!Required.All(extracted.Contains) || !extracted.Any(s => s.StartsWith("ggml-cpu", StringComparison.Ordinal)))
            throw new InvalidDataException("В архиве отсутствуют файлы локального редактора.");
    }

    internal static ProcessStartInfo Command(string folder, string pipeName)
    {
        var info = new ProcessStartInfo(Path.Combine(folder, Executable))
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false, true),
            StandardErrorEncoding = Encoding.UTF8
        };
        // llama-completion b12774 reads --file with std::ifstream. Pass only a
        // random local pipe name. Neither the source text nor rules become argv.
        foreach (string value in new[] {
            "--model", Path.Combine("..", LocalEditor.Model.Name), "--offline",
            "--file", @"\\.\pipe\" + pipeName, "--conversation", "--single-turn",
            "--no-display-prompt", "--no-escape", "--simple-io", "--color", "off",
            "--jinja", "--reasoning", "off", "--no-warmup", "--verbosity", "1",
            // b12774 can still start a thought channel with --reasoning off.
            // These are <|channel> and <|think|> in the pinned Gemma 4 GGUF.
            "--logit-bias", "100-inf", "--logit-bias", "98-inf",
            "--ctx-size", "8192", "--n-predict", "1024", "--temp", "0.1" })
            info.ArgumentList.Add(value);
        foreach (var key in info.Environment.Keys.ToArray())
            if (key.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("GGML_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("HF_", StringComparison.OrdinalIgnoreCase)) info.Environment.Remove(key);
        info.Environment["PATH"] = folder + Path.PathSeparator + Environment.SystemDirectory;
        return info;
    }

    private static InvalidOperationException DependencyError(Exception? inner = null)
    {
        string architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "ARM64" : "x64";
        return new InvalidOperationException($"Для запуска Gemma проверь Microsoft Visual C++ Redistributable v14 ({architecture}). "
            + LocalEditor.VisualCppHelp, inner);
    }

    internal static async Task ProbeAsync(string folder, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Редактор работает в Windows.");
        foreach (var name in new[] { "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll" })
            if (!File.Exists(Path.Combine(Environment.SystemDirectory, name))) throw DependencyError();
        token.ThrowIfCancellationRequested();
        var command = Command(folder, "offline-probe");
        command.ArgumentList.Clear();
        command.ArgumentList.Add("--version");
        using var process = new Process { StartInfo = command };
        try
        {
            if (!process.Start()) throw DependencyError();
        }
        catch (Win32Exception ex) { throw DependencyError(ex); }
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string info = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0 || !info.Contains("12774", StringComparison.Ordinal)) throw DependencyError();
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch (Exception e) when (e is Win32Exception or InvalidOperationException) { }
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Запуск локального редактора занял слишком много времени.");
        }
    }

    internal static async Task<string> GenerateAsync(string folder, string prompt, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Редактор работает в Windows.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        string name = "fari-edit-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process { StartInfo = Command(folder, name) };
        try
        {
            token.ThrowIfCancellationRequested();
            if (!process.Start()) throw new InvalidOperationException("Не удалось запустить локальный редактор.");
        }
        catch (Win32Exception error) { throw new InvalidOperationException("Windows не запустила локальный редактор.", error); }

        void Stop()
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
        }
        using var cancel = deadline.Token.Register(Stop);
        try
        {
            process.StandardInput.Close();
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            var output = ReadAsync(process.StandardOutput, deadline.Token);
            var exit = process.WaitForExitAsync(deadline.Token);
            var connection = pipe.WaitForConnectionAsync(deadline.Token);
            if (await Task.WhenAny(connection, exit).ConfigureAwait(false) == exit)
            {
                await exit.ConfigureAwait(false);
                if (process.ExitCode is unchecked((int)0xc0000135) or unchecked((int)0xc0000139)) throw DependencyError();
                throw new InvalidOperationException("Редактор не открыл канал ввода. Проверь файлы модели.");
            }
            await connection.ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != process.Id)
                throw new InvalidOperationException("Не удалось проверить получателя текста.");
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(prompt), deadline.Token).ConfigureAwait(false);
            await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
            pipe.WaitForPipeDrain();
            pipe.Close(); // EOF completes the single request.
            await exit.ConfigureAwait(false);
            await drain.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidOperationException("Gemma не смогла завершить обработку текста.");
            return Parse(await output.ConfigureAwait(false));
        }
        catch (Exception ex) when (deadline.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Gemma не успела обработать текст. Исходник сохранен.", ex);
        }
        finally
        {
            Stop();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    private static async Task<string> ReadAsync(StreamReader reader, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[2048];
        while (true)
        {
            int read = await reader.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) return result.ToString();
            if (result.Length + read > 32768) throw new InvalidDataException("Ответ редактора слишком длинный.");
            result.Append(buffer, 0, read);
        }
    }

    // b12774 prints this marker only when it actually reaches an end-of-turn
    // token. A truncated or interrupted output must not replace the transcript.
    internal static string Parse(string output)
    {
        const string end = " [end of text]";
        output = output.TrimEnd();
        if (!output.EndsWith(end, StringComparison.Ordinal))
            throw new InvalidDataException("Редактор вернул незавершенный ответ.");
        var text = output[..^end.Length].Trim();
        if (text.Length == 0 || text.Contains(end, StringComparison.Ordinal))
            throw new InvalidDataException("Редактор не вернул готовый текст.");
        return text;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientPid);
}
