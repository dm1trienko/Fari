using System.Numerics;

namespace Fari;

/// <summary>All sources share the same integer timeline, including late packets.</summary>
internal sealed class RecordingClock(long start)
{
    internal const int Rate = AudioClock.Rate;
    internal static long Stamp(double time) => time is >= 0 and < 1e10
        ? (long)Math.Round(time * Rate, MidpointRounding.AwayFromZero) : -1;
    internal static double Seconds(long frames) => frames / (double)Rate;
    internal delegate void Sink(ReadOnlySpan<short> samples, long at);

    private readonly record struct Segment(long Start, long Offset, long End = long.MaxValue);
    private readonly List<Segment> segments = [new(start, 0)];

    internal long Elapsed(long now)
    {
        var current = segments[^1];
        return current.Offset + Math.Max(0, Math.Min(now, current.End) - current.Start);
    }

    internal void SetPaused(bool paused, long now)
    {
        var current = segments[^1];
        if (paused && current.End == long.MaxValue)
            segments[^1] = current with { End = Math.Max(current.Start, now) };
        else if (!paused && current.End != long.MaxValue)
            segments.Add(new(Math.Max(now, current.End), Elapsed(now)));
    }

    // Audio time, not callback time, decides which parts of an incoming packet
    // are recorded. A single delayed block may straddle a pause and resume.
    internal void Route(ReadOnlySpan<short> pcm, long stamp, Sink write)
    {
        long end = stamp + pcm.Length;
        for (int i = segments.Count - 1; i >= 0; i--)
        {
            var segment = segments[i];
            if (segment.End <= stamp) break;
            long a = Math.Max(stamp, segment.Start), b = Math.Min(end, segment.End);
            if (a < b) write(pcm.Slice((int)(a - stamp), (int)(b - a)), segment.Offset + a - segment.Start);
        }
    }

    // Correct only small differences between hardware and host rates. A larger
    // discontinuity is actual missing time and should leave a gap in the file.
    internal static (long Start, float[] Samples) Align(float[] raw, long stamp, long? previousEnd)
    {
        if (raw.Length <= 16 || previousEnd is not long last || stamp == last) return (stamp, raw);
        long delta = stamp - last;
        int tolerance = Math.Clamp(raw.Length / 400, 1, 96);
        if (delta < -tolerance || delta > tolerance) return (stamp, raw);
        var samples = new float[raw.Length + (int)delta];
        double scale = (double)(raw.Length - 1) / (samples.Length - 1);
        for (int i = 0; i < samples.Length; i++)
        {
            double at = i * scale;
            int k = Math.Min((int)at, raw.Length - 2);
            samples[i] = raw[k] + (float)(at - k) * (raw[k + 1] - raw[k]);
        }
        return (last, samples);
    }

    internal static short Pcm16(float sample) => float.IsFinite(sample)
        ? (short)Math.Clamp(MathF.Round(sample * 32768, MidpointRounding.AwayFromZero), -32768, 32767)
        : (short)0;
}

/// <summary>
/// Sparse half-second RAM pages. Nothing reaches the library until explicitly
/// saved. The bitmap distinguishes a real silent packet from an absent packet.
/// </summary>
internal sealed class RecordingHistory
{
    private const int PageFrames = RecordingClock.Rate / 2;
    private const int BudgetSeconds = 2400; // ~245 MB at the maximum combined duration
    private readonly Dictionary<Guid, SortedDictionary<long, Page>> tracks = [];
    private readonly Dictionary<Guid, long> firstPackets = [];
    private long cutoff;
    private int seconds;

    internal RecordingHistory(int seconds, long now)
    {
        this.seconds = seconds;
        cutoff = now;
    }

    private sealed class Page
    {
        public readonly short[] Samples = new short[PageFrames];
        private readonly ulong[] present = new ulong[PageFrames / 64];
        public int End { get; private set; }

        public void Add(ReadOnlySpan<short> samples, int offset)
        {
            int stop = offset + samples.Length;
            samples.CopyTo(Samples.AsSpan(offset));
            for (int i = offset / 64; i <= (stop - 1) / 64; i++)
            {
                int left = Math.Max(0, offset - i * 64);
                int right = Math.Max(0, (i + 1) * 64 - stop);
                present[i] |= (ulong.MaxValue << left) & (ulong.MaxValue >> right);
            }
            End = Math.Max(End, stop);
        }

        public int First(int from)
        {
            for (int i = from / 64; i * 64 < End; i++)
            {
                ulong bits = present[i] & (ulong.MaxValue << Math.Max(0, from - i * 64));
                if (bits != 0) return i * 64 + BitOperations.TrailingZeroCount(bits);
            }
            return End;
        }
    }

    internal void Configure(int duration, IEnumerable<Guid> keep, long now)
    {
        seconds = duration;
        foreach (var id in tracks.Keys.Except(keep).ToArray())
        {
            foreach (var page in tracks[id].Values) Array.Clear(page.Samples);
            tracks.Remove(id);
            firstPackets.Remove(id);
        }
        Expire(now);
    }

    internal void Clear()
    {
        foreach (var track in tracks.Values)
            foreach (var page in track.Values) Array.Clear(page.Samples);
        tracks.Clear();
        firstPackets.Clear();
    }

    private void Expire(long now)
    {
        // Zero duration permits only the initial hand-off while opening files.
        long lifetime = Math.Min(seconds == 0 ? 8 : seconds, BudgetSeconds / Math.Max(1, tracks.Count));
        long next = now - lifetime * RecordingClock.Rate;
        if (next <= cutoff) return;
        long boundary = next / PageFrames;
        foreach (var track in tracks.Values)
        {
            while (cutoff / PageFrames < boundary && track.Count > 0)
            {
                var old = track.First();
                if (old.Key >= boundary) break;
                Array.Clear(old.Value.Samples);
                track.Remove(old.Key);
            }
            if (track.TryGetValue(boundary, out var first))
            {
                int from = (int)Math.Max(0, cutoff - boundary * PageFrames);
                first.Samples.AsSpan(from, (int)(next % PageFrames) - from).Clear();
            }
        }
        cutoff = next;
    }

    internal void Insert(Guid id, ReadOnlySpan<short> pcm, long stamp)
    {
        long end = stamp + pcm.Length;
        if (end <= cutoff) return;
        if (!tracks.TryGetValue(id, out var track)) tracks[id] = track = [];
        firstPackets.TryAdd(id, Math.Max(stamp, cutoff));
        Expire(end);
        long at = Math.Max(cutoff, stamp);
        while (at < end)
        {
            long key = at / PageFrames;
            if (!track.TryGetValue(key, out var page)) track[key] = page = new();
            int offset = (int)(at % PageFrames);
            int count = Math.Min((int)(end - at), PageFrames - offset);
            page.Add(pcm.Slice((int)(at - stamp), count), offset);
            at += count;
        }
    }

    internal bool MissedStart(Guid id, long at) => seconds == 0 &&
        firstPackets.TryGetValue(id, out var first) && Math.Max(first, at) < cutoff;

    internal long Origin(long now, HashSet<Guid>? include = null)
    {
        Expire(now);
        if (seconds == 0) return now;
        long earliest = now;
        foreach (var (id, track) in tracks)
        {
            if (include != null && !include.Contains(id)) continue;
            foreach (var (index, page) in track)
            {
                long stamp = index * PageFrames;
                if (stamp >= earliest) break;
                int first = page.First((int)Math.Max(0, cutoff - stamp));
                if (first < page.End)
                {
                    earliest = Math.Min(earliest, stamp + first);
                    break;
                }
            }
        }
        return earliest;
    }

    internal void Replay(Guid id, RecordingClock.Sink write)
    {
        if (!tracks.TryGetValue(id, out var track)) return;
        foreach (var (index, page) in track)
        {
            long stamp = index * PageFrames;
            int first = page.First((int)Math.Max(0, cutoff - stamp));
            if (first < page.End) write(page.Samples.AsSpan(first, page.End - first), stamp + first);
        }
    }
}
