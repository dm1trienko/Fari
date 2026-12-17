using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Fari;

public enum FileExportFormat { Txt, Markdown, Json, Srt, Vtt }

public static class FileFormats
{
    internal static string PlainText(IReadOnlyList<RecorderPhrase> phrases)
    {
        var result = new StringBuilder();
        RecorderPhrase? last = null;
        int paragraph = 0;
        foreach (var phrase in phrases)
        {
            bool speaker = phrase.Speaker != last?.Speaker;
            if (last != null)
            {
                if (speaker || phrase.Start - last.End >= 1.65 || paragraph > 650)
                {
                    result.Append("\n\n");
                    paragraph = 0;
                }
                else result.Append(' ');
            }
            if (speaker && phrase.Speaker != null) result.Append("Голос ").Append(phrase.Speaker).Append(". ");
            result.Append(phrase.Text.Trim());
            paragraph += phrase.Text.Length;
            last = phrase;
        }
        return result.ToString();
    }

    internal static string Extension(this FileExportFormat format) => format == FileExportFormat.Markdown
        ? "md" : format.ToString().ToLowerInvariant();

    internal static string Stamp(double seconds, bool web)
    {
        long ms = (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
        return string.Create(CultureInfo.InvariantCulture,
            $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00}{(web ? "." : ",")}{ms % 1000:000}");
    }

    internal static string Caption(RecorderPhrase p) => (p.Speaker is int speaker ? $"Голос {speaker}. " : "") + p.Text;

    public static string Render(FileTranscript row, FileExportFormat format, bool revised = false, bool timed = false)
    {
        if (!row.Ready) throw new InvalidOperationException("Расшифровка еще не готова.");
        revised &= row.Revision != null;
        string text = revised ? row.Revision! : row.Text;
        if (format is FileExportFormat.Srt or FileExportFormat.Vtt)
        {
            if (row.Phrases.Length == 0 || revised) throw new InvalidOperationException("Таймкоды доступны для исходного текста.");
            bool web = format == FileExportFormat.Vtt;
            var result = new StringBuilder(web ? "WEBVTT\n\n" : "");
            int index = 0;
            foreach (var p in row.Phrases)
            {
                if (!web) result.Append(++index).Append('\n');
                var caption = Caption(p).ReplaceLineEndings(" ").Replace("-->", "→");
                if (web) caption = caption.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
                result.Append(Stamp(p.Start, web)).Append(" --> ")
                    .Append(Stamp(Math.Max(p.Start + 0.001, p.End), web)).Append('\n')
                    .Append(caption).Append("\n\n");
            }
            return result.ToString();
        }
        if (format == FileExportFormat.Json)
            return JsonSerializer.Serialize(new {
                name = row.Name, date = row.Created, model = row.Model, text, revised,
                phrases = (revised ? [] : row.Phrases).Select(x => new { start = x.Start, end = x.End, speaker = x.Speaker, text = x.Text })
            }, new JsonSerializerOptions { WriteIndented = true });
        if (timed && row.Phrases.Length > 0 && !revised)
            text = string.Join("\n\n", row.Phrases.Select(p => $"[{RecorderSession.Clock(p.Start)}] {Caption(p)}"));
        return format == FileExportFormat.Markdown
            ? $"# {row.Name.ReplaceLineEndings(" ")}\n\n{row.Created.ToLocalTime():dd.MM.yyyy HH:mm} · {row.Model}\n\n{text}\n"
            : text;
    }

    public static async Task SaveAsync(this FileWorkspace workspace, string path, FileTranscript row,
        FileExportFormat format, bool revised = false, bool timed = false, CancellationToken token = default)
    {
        workspace.ValidateExport(path);
        if (!Path.GetExtension(path).Equals("." + format.Extension(), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Расширение файла должно соответствовать выбранному формату.");
        await Write(path, async stream =>
        {
            var bytes = await Task.Run(() => Encoding.UTF8.GetBytes(Render(row, format, revised, timed)), token);
            await stream.WriteAsync(bytes, token);
        }, token);
    }

    internal static async Task Write(string path, Func<Stream, Task> write, CancellationToken token = default)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string temporary = Path.Combine(folder, $".{Guid.NewGuid():N}.part");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous);
        try
        {
            await using (stream)
            {
                await write(stream);
                await stream.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { FileArchive.Clean(temporary); }
    }
}
