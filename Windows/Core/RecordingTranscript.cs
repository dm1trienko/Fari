using System.Globalization;
using System.Text;

namespace Fari;

/// <summary>History exports only. The recording manifest, sidecars and tools keep their original transcripts.</summary>
public static class RecordingTranscript
{
    private readonly record struct Voice(Guid SourceId, int? Speaker);

    internal static bool HasText(RecorderSession recording) =>
        recording.Phrases.Any(p => !string.IsNullOrWhiteSpace(p.Text));

    private static bool Included(RecorderPhrase phrase, double from, double to, IReadOnlySet<Guid> sources) =>
        sources.Contains(phrase.SourceId) && !string.IsNullOrWhiteSpace(phrase.Text) && phrase.Start < to &&
        (phrase.Start == phrase.End ? phrase.Start >= from : phrase.End > from);

    internal static bool HasText(RecorderSession recording, double from, double to, IReadOnlySet<Guid> sources) =>
        from < to && recording.Phrases.Any(p => Included(p, from, to, sources));

    /// <summary>A text-only snapshot. Keep absolute times for links and JSON.
    /// Captions instead use millisecond boundaries relative to the audio clip.</summary>
    public static RecorderSession Excerpt(RecorderSession recording, double from, double to,
        IReadOnlySet<Guid> sources, bool subtitles = false)
    {
        if (!double.IsFinite(from) || !double.IsFinite(to) || from < 0 || from >= to || to > recording.Duration)
            throw new ArgumentOutOfRangeException(nameof(from), "Проверь границы фрагмента.");
        static long Milliseconds(double seconds) => (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
        long length = Math.Max(1L, Milliseconds(to - from));
        RecorderPhrase Clip(RecorderPhrase phrase)
        {
            if (!subtitles) return phrase with { };
            // A very short final cue may round onto the endpoint. Keep a
            // millisecond inside the clip rather than extending it past the end.
            long start = Math.Clamp(Milliseconds(phrase.Start - from), 0, length - 1);
            long end = Math.Clamp(Milliseconds(phrase.End - from), start + 1, length);
            return phrase with { Start = start / 1000d, End = end / 1000d };
        }
        var phrases = recording.Phrases.Where(p => Included(p, from, to, sources))
            .OrderBy(p => p.Start).Select(Clip).ToList();
        var used = phrases.Select(p => p.SourceId).ToHashSet();
        return new RecorderSession
        {
            Id = recording.Id, Title = "Фрагмент записи", Model = recording.Model, Date = recording.Date,
            Duration = subtitles ? to - from : recording.Duration, Phrases = phrases,
            Tracks = recording.Tracks.Where(t => used.Contains(t.Id)).Select(t => new RecorderTrack
            {
                Source = new RecorderSource { Id = t.Id, Name = t.Source.Name, Kind = t.Source.Kind }
            }).ToList()
        };
    }

    // OrderBy is stable. Simultaneous phrases, including identical words on
    // different tracks, must keep their original order and multiplicity.
    internal static RecorderPhrase[] Ordered(RecorderSession recording) =>
        recording.Phrases.Where(p => !string.IsNullOrWhiteSpace(p.Text)).OrderBy(p => p.Start).ToArray();

    private static string Title(RecorderSession recording) =>
        string.IsNullOrWhiteSpace(recording.Title) ? "Запись" : recording.Title.Trim().ReplaceLineEndings(" ");

    private static string SourceName(IReadOnlyDictionary<Guid, string> names, Guid id)
    {
        var name = names.GetValueOrDefault(id)?.Trim().ReplaceLineEndings(" ");
        return string.IsNullOrEmpty(name) ? "Звук" : name;
    }

    internal static RecorderPhrase[] Captions(RecorderSession recording)
    {
        var phrases = Ordered(recording);
        bool multiple = phrases.Any(p => p.SourceId != phrases[0].SourceId || p.Speaker != phrases[0].Speaker);
        var names = recording.Tracks.ToDictionary(t => t.Id, t => t.Source.Name);
        string Prefix(RecorderPhrase p)
        {
            if (!multiple) return "";
            string speaker = p.Speaker is int n ? " · Голос " + n.ToString(CultureInfo.InvariantCulture) : "";
            return SourceName(names, p.SourceId) + speaker + ". ";
        }
        return phrases.Select(p => p with { Text = Prefix(p) + p.Text.Trim(), Speaker = null }).ToArray();
    }

    public static string Text(RecorderSession recording, bool timed = false) => Format(recording, timed, false);
    public static string Markdown(RecorderSession recording) => Format(recording, true, true);

    public static string Json(RecorderSession recording)
    {
        var phrases = Ordered(recording);
        var used = phrases.Select(p => p.SourceId).ToHashSet();
        // Explicit projection keeps paths, device IDs, notes and any future
        // fields in the archive out of shared documents.
        return Encoding.UTF8.GetString(RecorderCodec.Serialize(new
        {
            version = 1, recordingID = recording.Id,
            title = Title(recording), recording.Date, recording.Model, recording.Duration,
            tracks = recording.Tracks.Where(t => used.Contains(t.Id)).Select(t => new { t.Id, t.Source.Name }),
            phrases = phrases.Select(p => new { p.Id, sourceID = p.SourceId, p.Start, p.End, p.Text, p.Speaker })
        }));
    }

    private static string Label(int index)
    {
        Span<char> buffer = stackalloc char[8];
        int pos = buffer.Length;
        do
        {
            buffer[--pos] = (char)('A' + index % 26);
            index = index / 26 - 1;
        } while (index >= 0);
        return new string(buffer[pos..]);
    }

    private static string Format(RecorderSession recording, bool timed, bool markdown)
    {
        var phrases = Ordered(recording);
        if (phrases.Length == 0) return "";
        var voices = new Dictionary<Voice, string>();
        var order = new List<Voice>();
        foreach (var phrase in phrases)
        {
            var voice = new Voice(phrase.SourceId, phrase.Speaker);
            if (voices.ContainsKey(voice)) continue;
            voices.Add(voice, Label(order.Count));
            order.Add(voice);
        }

        var result = new StringBuilder();
        if (markdown)
        {
            result.Append("# ");
            AppendMarkdown(result, Title(recording));
            result.Append("\n\n");
        }
        bool multiple = order.Count > 1;
        if (multiple)
        {
            var names = recording.Tracks.ToDictionary(t => t.Id, t => t.Source.Name);
            for (int i = 0; i < order.Count; i++)
            {
                var voice = order[i];
                var label = voices[voice];
                var name = SourceName(names, voice.SourceId);
                if (i > 0) result.Append(markdown ? "  \n" : "\n");
                if (markdown)
                {
                    result.Append("**").Append(label).Append("** = ");
                    AppendMarkdown(result, name);
                }
                else result.Append(label).Append(" = ").Append(name);
                if (voice.Speaker is int speaker)
                    result.Append(" · Голос ").Append(speaker.ToString(CultureInfo.InvariantCulture));
            }
            result.Append("\n\n");
        }

        Voice? previous = null;
        double start = 0, end = 0;
        int length = 0;
        foreach (var phrase in phrases)
        {
            var voice = new Voice(phrase.SourceId, phrase.Speaker);
            bool changed = previous != voice;
            var text = phrase.Text.Trim().ReplaceLineEndings("\n");
            // Count visible text elements, not UTF-16 units or Markdown syntax.
            int count = new StringInfo(text).LengthInTextElements;
            if (changed || phrase.Start - end >= 5 || phrase.Start - start >= 60 || length + 1 + count > 600)
            {
                if (previous != null) result.Append("\n\n");
                if (timed)
                {
                    result.Append('[').Append(RecorderSession.Clock(phrase.Start)).Append(']');
                    if (markdown) result.Append('(').Append(recording.Link(phrase.Start)).Append(')');
                    result.Append(' ');
                }
                if (multiple && changed)
                {
                    if (markdown) result.Append("**").Append(voices[voice]).Append(":** ");
                    else result.Append(voices[voice]).Append(": ");
                }
                start = phrase.Start;
                end = phrase.End;
                length = count;
            }
            else
            {
                result.Append(' ');
                length += 1 + count;
                end = Math.Max(end, phrase.End);
            }
            if (markdown) AppendMarkdown(result, text);
            else result.Append(text);
            previous = voice;
        }
        return result.ToString();
    }

    private static void AppendMarkdown(StringBuilder output, string text)
    {
        bool lineStart = false;
        foreach (char c in text)
        {
            if (lineStart && c is ' ' or '\t') continue;
            if (c == '&') output.Append("&amp;");
            else
            {
                if ("\\`*_{}[]<>#|~!".Contains(c) || lineStart && c is '-' or '+') output.Append('\\');
                output.Append(c);
            }
            lineStart = c == '\n';
        }
    }
}
