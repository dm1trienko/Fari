using System.Text;
using System.Text.Json;

namespace Fari;

// On language switches a full re-decode can omit an entire sentence at
// either end. Never promote a partial to final text. Recheck the missing audio
// once in isolation and accept only a matching, independently final result.
internal sealed class TinyBoundary
{
    private const int Rate = 16000, Capacity = 16 * Rate;
    private readonly float[] history = new float[Capacity];
    private long position;
    private double lastEnd;
    private string lastText = "";
    private readonly record struct Sentence(string Text, double Start, double End);
    private readonly record struct Ending(Sentence Anchor, Sentence Tail, int Words, bool Growing);
    private Sentence? open;
    private Ending? ending;
    private string? previous;
    private readonly string initialLanguage;
    private string language;
    private int windowFrames, quietWindows = -1;
    private double energy;
    private bool decoded;

    internal TinyBoundary(string language) => this.language = initialLanguage = language;

    // The streaming tail alone can disappear on a full pass. Do not discard
    // the decoder's acoustic context until it has decoded words in full.
    internal bool CanEndTurn => lastEnd > 0 || decoded;

    private void ResetPause()
    {
        windowFrames = 0;
        quietWindows = -1;
        energy = 0;
    }

    // At 16 kHz, 32 quiet windows match tinyASR's 320 ms pause. Measure
    // continuous 10 ms windows across packets. Ignore initial silence and
    // wait for new sound before starting another decoder. Return its index.
    internal int FindTurn(ReadOnlySpan<float> samples)
    {
        const int window = Rate / 100, pause = 32;
        const double floor = 8d / 32768; // roughly -72 dBFS
        for (int i = 0; i < samples.Length; i++)
        {
            double sample = samples[i];
            if (quietWindows == pause && Math.Abs(sample) > floor)
            {
                ResetPause();
                return i;
            }
            energy += sample * sample;
            if (++windowFrames < window) continue;
            if (energy > floor * floor * window) quietWindows = 0;
            else if (quietWindows is >= 0 and < pause) quietWindows++;
            energy = 0;
            windowFrames = 0;
        }
        return -1;
    }

    internal void Reset(Span<float> lead)
    {
        CopyHistory(position - lead.Length, lead);
        Clear();
        ResetPause();
        decoded = false;
        position = 0;
        language = initialLanguage;
        lastEnd = 0;
        lastText = "";
        open = null;
        ending = null;
        previous = null;
    }

    private void CopyHistory(long start, Span<float> destination)
    {
        int offset = (int)(start % Capacity), n = Math.Min(destination.Length, Capacity - offset);
        history.AsSpan(offset, n).CopyTo(destination);
        history.AsSpan(0, destination.Length - n).CopyTo(destination[n..]);
    }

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
        ending = null;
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

    internal void Partial(JsonElement words, JsonElement tail = default)
    {
        decoded = words.GetArrayLength() > 0;
        // Only complete full-context sentences can indicate a missing prefix.
        // A growing stream tail is evidence for a separate final audio check.
        var prior = ending;
        ending = null;
        previous = null;
        open = default;
        if (words.GetArrayLength() is < 1 or > 70) return;
        string? end = words[words.GetArrayLength() - 1].GetProperty("text").GetString();
        if (string.IsNullOrEmpty(end) || !".!?".Contains(end[^1])) return;
        var sentence = new Sentence(Text(words), Start(words), End(words));
        if (words.GetArrayLength() >= 3) open = sentence;
        if (tail.ValueKind != JsonValueKind.Array || tail.GetArrayLength() is < 2 or > 24) return;
        var suffix = new Sentence(Text(tail), Start(tail), End(tail));
        if (suffix.Start - sentence.End < .1 || suffix.Text.Length == 0) return;
        bool growing = prior is { } old && old.Anchor == sentence && old.Tail.Start == suffix.Start &&
            suffix.End > old.Tail.End && suffix.Text.Length > old.Tail.Text.Length &&
            suffix.Text.StartsWith(old.Tail.Text, StringComparison.OrdinalIgnoreCase);
        ending = new(sentence, suffix, tail.GetArrayLength(), growing);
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
        ending = null;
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
        var checkedWords = Decode(Math.Max(after, start - .32), Math.Min(until, end + .32), before, verify);
        if (checkedWords is not { } final || Text(final) != expected) return null;
        double first = Start(final), last = End(final);
        if (first - after < .1 || until - last < .1 || Math.Abs(first - start) > .2 || Math.Abs(last - end) > .2)
            return null;
        return final;
    }

    // At EOF v3 can switch languages, keep the previous full sentence verbatim,
    // and drop the later acoustic frames it was still decoding. Only investigate
    // this specific loss. A revision, another commit or a nonempty new preview
    // supersedes the old hypothesis and must not be extended.
    internal JsonElement? ConfirmEnding(JsonElement events, Func<float[], string, JsonElement?> verify)
    {
        if (ending is not { Growing: true, Words: >= 3 } candidate) return null;
        ending = null;
        var (anchor, tail, count, _) = candidate;
        double duration = position / (double)Rate;
        double begin = Math.Max(anchor.End, tail.Start - TinySession.LeadSeconds);
        // v3 refreshes its full result every 2.5 s. Limit the retry to one
        // interval plus padding, and reject a stale tail (four 320 ms pauses).
        if (anchor.Start < lastEnd || tail.End - tail.Start < .6 || duration - begin > 3 ||
            tail.End > duration || duration - tail.End > 4 * .32) return null;
        bool switched = false, frozen = false;
        foreach (var item in events.EnumerateArray())
        {
            switch (item.GetProperty("type").GetString())
            {
                case "language":
                    string? next = item.GetProperty("lang").GetString();
                    if (switched || next is not ("ru" or "en") || next == language) return null;
                    switched = true;
                    break;
                case "commit":
                    var words = item.GetProperty("words");
                    if (!switched || frozen || words.GetArrayLength() == 0 || Text(words) != anchor.Text ||
                        Start(words) != anchor.Start || End(words) != anchor.End) return null;
                    frozen = true;
                    break;
                case "partial":
                    if (item.GetProperty("open").GetArrayLength() != 0 ||
                        item.GetProperty("tail").GetArrayLength() != 0) return null;
                    break;
                default: return null;
            }
        }
        if (!frozen) return null;
        // Re-decode only the uncovered sound in both languages with the usual
        // lead-in. The stream can stop in the middle of its final token.
        var checkedWords = Decode(begin, duration, language, verify);
        if (checkedWords is not { } final || final.GetArrayLength() < count || final.GetArrayLength() > count + 3 ||
            Start(final) - anchor.End < .1 || Math.Abs(Start(final) - tail.Start) > .2 ||
            End(final) < tail.End - .1 || End(final) > duration + .001) return null;
        string text = Text(final);
        return text.StartsWith(tail.Text, StringComparison.OrdinalIgnoreCase) &&
            !anchor.Text.EndsWith(text, StringComparison.OrdinalIgnoreCase) ? final : null;
    }

    private JsonElement? Decode(double begin, double end, string expectedLanguage, Func<float[], string, JsonElement?> verify)
    {
        long a = (long)Math.Round(begin * Rate);
        long b = (long)Math.Round(end * Rate);
        if (a < Math.Max(0, position - Capacity) || b > position || b <= a) return null;
        var pcm = new float[b - a];
        CopyHistory(a, pcm);
        JsonElement? recognized;
        try { recognized = verify(pcm, expectedLanguage); }
        finally { Array.Clear(pcm); }
        if (recognized is not { } final || final.GetArrayLength() == 0) return null;

        double origin = a / (double)Rate;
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
