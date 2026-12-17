using System.Text;
using System.Text.Json;

namespace Fari;

// On rapid code switching a full re-decode can omit the entire previous
// sentence. Never promote a partial to final text. Recheck the missing audio
// once in isolation and accept only a matching, independently final result.
internal sealed class TinyBoundary(string language)
{
    private const int Rate = 16000, Capacity = 16 * Rate;
    private readonly float[] history = new float[Capacity];
    private long position;
    private double lastEnd;
    private string lastText = "";
    private readonly record struct Sentence(string Text, double Start, double End);
    private Sentence? open;
    private string? previous;

    internal void Remember(ReadOnlySpan<float> pcm)
    {
        if (pcm.Length > Capacity)
        {
            position += pcm.Length - Capacity;
            pcm = pcm[^Capacity..];
        }
        int start = (int)(position % Capacity), count = Math.Min(pcm.Length, Capacity - start);
        pcm[..count].CopyTo(history.AsSpan(start));
        pcm[count..].CopyTo(history);
        position += pcm.Length;
    }

    internal void Changed(string next)
    {
        if (next != language && previous == null) previous = language;
        else
        {
            // Repeated or bouncing labels without a fresh acoustic pass.
            previous = null;
            open = null;
        }
        language = next;
    }

    internal void Clear() => Array.Clear(history);

    internal void Partial(JsonElement words)
    {
        // Only the most recent full-context words can indicate a gap.
        // Ignore the streaming tail, incomplete utterances and short tokens.
        previous = null;
        open = default;
        if (words.GetArrayLength() is < 3 or > 70) return;
        string? end = words[words.GetArrayLength() - 1].GetProperty("text").GetString();
        if (!string.IsNullOrEmpty(end) && ".!?".Contains(end[^1]))
            open = new(Text(words), Start(words), End(words));
    }

    private static string Text(JsonElement words)
    {
        var result = new StringBuilder();
        SpeechTimeline.AppendText(result, words);
        return result.ToString();
    }

    private static double Start(JsonElement words) => words[0].GetProperty("start").GetDouble();
    private static double End(JsonElement words) => words[words.GetArrayLength() - 1].GetProperty("end").GetDouble();

    internal JsonElement? Commit(JsonElement words, Func<float[], string, JsonElement?> verify)
    {
        var old = open;
        open = default;
        var before = previous;
        previous = null;
        if (words.GetArrayLength() == 0) return null;
        var after = lastEnd;
        var preceding = lastText;
        lastEnd = Math.Max(lastEnd, End(words));
        lastText = Text(words);
        if (before == null || old == null) return null;
        var (expected, start, end) = old.Value;
        double until = Start(words);
        if (start - after < .1 || until - end < .1 || end - start is < .6 or > 10) return null;
        if (preceding.EndsWith(expected, StringComparison.Ordinal) || lastText.StartsWith(expected, StringComparison.Ordinal))
            return null;

        // Include up to one native pause window, excluding adjacent words.
        long a = (long)Math.Round(Math.Max(after, start - .32) * Rate);
        long b = (long)Math.Round(Math.Min(until, end + .32) * Rate);
        if (a < Math.Max(0, position - Capacity) || b > position || b <= a) return null;
        var pcm = new float[b - a];
        int offset = (int)(a % Capacity), n = Math.Min(pcm.Length, Capacity - offset);
        history.AsSpan(offset, n).CopyTo(pcm);
        history.AsSpan(0, pcm.Length - n).CopyTo(pcm.AsSpan(n));
        JsonElement? recognized;
        try { recognized = verify(pcm, before); }
        finally { Array.Clear(pcm); }
        if (recognized is not { } final || final.GetArrayLength() == 0 || Text(final) != expected) return null;

        double origin = a / (double)Rate;
        double first = origin + Start(final), last = origin + End(final);
        if (first - after < .1 || until - last < .1 || Math.Abs(first - start) > .2 || Math.Abs(last - end) > .2)
            return null;
        double cursor = origin;
        foreach (var word in final.EnumerateArray())
        {
            double left = origin + word.GetProperty("start").GetDouble();
            double right = origin + word.GetProperty("end").GetDouble();
            if (!double.IsFinite(left) || !double.IsFinite(right) || left + .001 < cursor ||
                right < left || right > b / (double)Rate + .001) return null;
            cursor = right;
        }
        return JsonSerializer.SerializeToElement(final.EnumerateArray().Select(word => new
        {
            text = word.GetProperty("text").GetString(),
            start = origin + word.GetProperty("start").GetDouble(),
            end = origin + word.GetProperty("end").GetDouble(),
            join = word.TryGetProperty("join", out var join) && join.GetBoolean()
        }));
    }
}
