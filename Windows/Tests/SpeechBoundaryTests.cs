using System.Text;
using System.Text.Json;

namespace Fari.Tests;

internal static class SpeechBoundaryTests
{
    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException("Language boundary test failed. " + reason);
    }

    private static JsonElement Words(string sentence, double start)
    {
        var items = sentence.Split(' ');
        return JsonSerializer.SerializeToElement(items.Select((text, i) =>
            new { text, start = start + i * .4, end = start + (i + 1) * .4 }));
    }

    private static string Text(JsonElement? words)
    {
        var text = new StringBuilder();
        if (words is { } segment) SpeechTimeline.AppendText(text, segment);
        return text.ToString();
    }

    internal static void Run()
    {
        foreach (bool russian in new[] { true, false })
        {
            string from = russian ? "ru" : "en", to = russian ? "en" : "ru";
            string first = russian ? "Нет, я против." : "No, I disagree.";
            string second = russian ? "Do not send." : "Не надо отправлять.";
            var candidate = Words(first, 1);
            var following = Words(second, 2.6);
            var final = Words(first, .32);
            TinyBoundary Make()
            {
                var boundary = new TinyBoundary(from);
                boundary.Remember(new float[64000]);
                boundary.Partial(candidate);
                return boundary;
            }
            JsonElement? Unexpected(float[] _, string __) => throw new InvalidOperationException("Spurious second pass.");
            var gap = Make();
            gap.Changed(to);
            int calls = 0;
            var recovered = gap.Commit(following, (pcm, language) =>
            {
                calls++;
                Check(pcm.Length == 29440 && language == from, "Wrong PCM range or language.");
                return final;
            });
            Check(Text(recovered) == first && calls == 1 &&
                  Math.Abs(recovered!.Value[0].GetProperty("start").GetDouble() - 1) < .001,
                "Missing sentence or shifted time.");
            Check(gap.Commit(following, Unexpected) == null, "Duplicate sentence.");

            var prior = Make();
            prior.Commit(candidate, Unexpected);
            prior.Partial(candidate);
            prior.Changed(to);
            Check(prior.Commit(following, Unexpected) == null, "Previously committed words repeated.");
            var corrected = Make();
            corrected.Changed(to);
            Check(corrected.Commit(Words(second, 1), Unexpected) == null, "Overlapping correction was undone.");
            var touching = Make();
            touching.Changed(to);
            Check(touching.Commit(Words(second, 2.2), Unexpected) == null, "Coincident boundary was duplicated.");
            var unchanged = Make();
            unchanged.Changed(from);
            Check(unchanged.Commit(following, Unexpected) == null, "No actual language switch.");
            var transient = Make();
            transient.Changed(to);
            transient.Changed(from);
            Check(transient.Commit(following, Unexpected) == null, "Transient language switch.");
            var replaced = Make();
            replaced.Partial(Words("Это новая фраза.", 1));
            replaced.Changed(to);
            Check(replaced.Commit(following, (_, _) => final) == null, "Old partial resurrected after correction.");
            var pending = Make();
            pending.Partial(Words(first.TrimEnd('.'), 1));
            pending.Changed(to);
            Check(pending.Commit(following, Unexpected) == null, "Incomplete partial promoted.");
            var mismatch = Make();
            mismatch.Changed(to);
            Check(mismatch.Commit(following, (_, _) => Words(second, .32)) == null, "Different final words inserted.");
            var failed = Make();
            failed.Changed(to);
            Check(failed.Commit(following, (_, _) => null) == null, "Unconfirmed audio inserted.");
            var retimed = Make();
            retimed.Changed(to);
            Check(retimed.Commit(following, (_, _) => Words(first, .07)) == null, "Misaligned confirmation inserted.");
            var falsified = Make();
            falsified.Changed(to);
            var parts = first.Split(' ');
            var unordered = JsonSerializer.SerializeToElement(new[]
            {
                new { text = parts[0], start = .32, end = .72 },
                new { text = parts[1], start = .7, end = .69 },
                new { text = parts[2], start = 1.12, end = 1.52 }
            });
            Check(falsified.Commit(following, (_, _) => unordered) == null, "Invalid final word timestamps.");
            var expired = Make();
            expired.Remember(new float[320000]);
            expired.Changed(to);
            Check(expired.Commit(following, Unexpected) == null, "Old PCM reused.");

            var rolling = new TinyBoundary(from);
            var produced = Enumerable.Range(0, 20 * 16000).Select(x => x / 320000f).ToArray();
            for (int i = 0; i < produced.Length; i += 320)
                rolling.Remember(produced.AsSpan(i, 320));
            rolling.Partial(Words(first, 15.5));
            rolling.Changed(to);
            var wrapped = rolling.Commit(Words(second, 17.1), (pcm, _) =>
            {
                Check(pcm.AsSpan().SequenceEqual(produced.AsSpan(242880, 29440)), "Wrapped audio order or position.");
                return final;
            });
            Check(Text(wrapped) == first, "Wrapped buffer failed.");
        }
        Console.WriteLine("PASS bilingual switch, competing finals, timestamp overlap, false starts and duplicate suppression.");
    }
}
