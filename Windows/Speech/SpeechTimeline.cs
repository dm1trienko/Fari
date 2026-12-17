using System.Text;
using System.Text.Json;

namespace Fari;

// Both engines report words on their acoustic clock. Preserve simultaneous
// utterances by constructing one timeline per source, never merging speakers.
internal sealed class SpeechTimeline(Guid sourceId, double duration, double offset)
{
    private readonly List<RecorderPhrase> phrases = [];
    private readonly StringBuilder sentence = new();
    private double start, end;
    private bool punctuation;

    public void Append(JsonElement words, double origin = 0)
    {
        foreach (var word in words.EnumerateArray())
        {
            string text = (word.GetProperty("text").GetString() ?? "").Trim();
            if (text.Length == 0) continue;
            double first = word.GetProperty("start").GetDouble(), last = word.GetProperty("end").GetDouble();
            if (!double.IsFinite(first) || !double.IsFinite(last) || last < first)
                throw new InvalidDataException("Неверные временные границы речи.");
            first = Math.Min(origin + Math.Max(0, first - offset), duration);
            last = Math.Clamp(origin + last - offset, first, duration);
            if (sentence.Length > 0)
            {
                double elapsed = last - start;
                if ((first - end >= 0.7 || elapsed >= 18 || punctuation && elapsed >= 7) && last > end && end > start)
                    Flush();
            }
            if (sentence.Length == 0) start = Math.Max(first, end);
            else if (!Joined(word)) sentence.Append(' ');
            sentence.Append(text);
            end = Math.Max(end, last);
            string tail = text.TrimEnd('"', '\'', '»', '”', '’', ')', ']', '}');
            punctuation = tail.Length > 0 && ".!?…。！？".Contains(tail[^1]);
        }
    }

    private static bool Joined(JsonElement word) =>
        word.TryGetProperty("join", out var join) && join.ValueKind == JsonValueKind.True;

    public static void AppendText(StringBuilder text, JsonElement words)
    {
        foreach (var word in words.EnumerateArray())
        {
            string piece = word.GetProperty("text").GetString()?.Trim() ?? "";
            if (piece.Length == 0) continue;
            if (text.Length > 0 && !Joined(word)) text.Append(' ');
            text.Append(piece);
        }
    }

    private void Flush()
    {
        if (sentence.Length == 0) return;
        if (end > start) phrases.Add(new() { SourceId = sourceId, Start = start, End = end, Text = sentence.ToString() });
        else if (phrases.Count > 0) phrases[^1].Text += " " + sentence;
        else throw new InvalidDataException("Речь распознана без временных границ.");
        sentence.Clear();
    }

    public IReadOnlyList<RecorderPhrase> Finish()
    {
        Flush();
        return phrases;
    }
}
