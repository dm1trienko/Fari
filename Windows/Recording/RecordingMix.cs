using static Fari.RecordingClock;

namespace Fari;

internal readonly record struct RecordingMeter(float Peak, long? Packet, long? Sound, int Gaps);

/// <summary>
/// A callback is bound to this specific device instance. Closing the gate before
/// releasing WASAPI makes late packets and errors from an old driver harmless.
/// </summary>
internal sealed class RecordingInput(Func<long> now, RecorderSource source, long started, bool backup = false)
    : IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly Queue<(long Start, float[] Samples)> queue = [];
    private RecorderDsp dsp = new();
    private IAsyncDisposable? stream;
    private RecordingTake? tape;
    private long admitted = started, monitorFrom = started;
    private long? previous, lastPacket, lastSound;
    private int gaps, queued;
    private float peak;
    private bool closed, paused;
    private volatile string? failure;

    public RecorderSource Source { get; private set; } = source;
    public long Started { get; private set; } = started;
    public bool Backup { get; } = backup;
    public string? Failure => failure;
    public long FailedAt { get; private set; }

    internal async Task OpenAsync(IAudioPlatform platform, CancellationToken ct)
    {
        try
        {
            stream = await platform.StartInputAsync(Source.DeepCopy(), Receive, Fail, ct).ConfigureAwait(false);
            // Device discovery and activation can take longer than the stall
            // timeout. Start the watchdog when this stream is ready, without
            // discarding packets delivered before the await completed.
            lock (gate) Started = now();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070005))
        {
            Fail("Доступ к устройству запрещен. Проверь разрешения Windows.");
        }
        catch (Exception ex) { Fail(ex.Message); }
    }

    internal void Fail(string message)
    {
        lock (gate)
        {
            if (closed || failure != null) return;
            FailLocked(message);
        }
    }

    private void FailLocked(string message)
    {
        FailedAt = now();
        failure = string.IsNullOrWhiteSpace(message) ? "Источник отключился." : message;
        ResetMonitor();
    }

    internal bool FailIfStalled(long mark)
    {
        lock (gate)
        {
            // The first packet can arrive between a UI meter snapshot and
            // this decision. Never disable a stream based on stale data.
            if (closed || paused || failure != null || mark - Math.Max(Started, lastPacket ?? Started) < 3L * Rate)
                return false;
            FailLocked("Нет данных с микрофона.");
            return true;
        }
    }

    internal void Configure(RecorderSource settings, RecordingTake? take, bool isPaused, long at)
    {
        lock (gate)
        {
            if (tape != (settings.Record ? take : null) || Source.Record != settings.Record) admitted = at;
            if (paused != isPaused)
            {
                Started = at;
                previous = lastPacket = lastSound = null;
                peak = 0;
            }
            if (paused != isPaused || !settings.OutputUids.SequenceEqual(Source.OutputUids))
            {
                monitorFrom = at;
                ResetMonitor();
            }
            Source = settings;
            tape = settings.Record ? take : null;
            paused = isPaused;
        }
    }

    private void ResetMonitor()
    {
        queue.Clear();
        queued = 0;
        dsp = new();
    }

    private void Receive(AudioPacket packet)
    {
        long stamp = Stamp(packet.Time);
        long current = now();
        if (stamp < 0 || packet.Samples is not { Length: > 0 and <= 8 * Rate } raw ||
            stamp + raw.Length > current + Rate / 2) return;
        lock (gate)
        {
            if (closed || failure != null) return;
            var (at, samples) = Align(raw, stamp, previous);
            long end = at + samples.Length;
            if (end <= admitted) return;
            if (at < admitted)
            {
                samples = samples[(int)(admitted - at)..];
                at = admitted;
            }

            // The disk timeline clips packets around exact pause boundaries.
            // While paused, only a late packet from before the cut is useful.
            if (paused && at >= Started) return;
            tape?.Submit(Source.Id, samples, at);
            // The common playback delay must never replay audio captured
            // during a pause, or before this output was connected.
            if (paused || end <= monitorFrom) return;
            if (at < monitorFrom)
            {
                samples = samples[(int)(monitorFrom - at)..];
                at = monitorFrom;
            }

            if (previous != null && at - previous > Rate * .18) gaps++;
            previous = Math.Max(end, previous ?? end);
            lastPacket = current;
            float maximum = 0;
            foreach (float sample in samples)
                if (float.IsFinite(sample)) maximum = Math.Max(maximum, Math.Abs(sample));
            peak = Math.Max(peak, maximum);
            if (maximum > .0006f) lastSound = current;
            if (Source.OutputUids.Count == 0) return;

            // Limit live latency independently of the original recording.
            const int capacity = Rate / 2;
            if (samples.Length > capacity)
            {
                samples = samples[^capacity..];
                at = end - capacity;
            }
            while (queue.Count > 0 && (queued + samples.Length > capacity || queue.Count >= 512))
                queued -= queue.Dequeue().Samples.Length;
            queue.Enqueue((at, samples));
            queued += samples.Length;
        }
    }

    internal RecordingMeter ReadMeter()
    {
        lock (gate)
        {
            var meter = new RecordingMeter(peak, lastPacket, lastSound, gaps);
            peak = 0;
            return meter;
        }
    }

    // Only the mixer calls this. Filter time and file IO never block capture.
    internal void Render(long start, Span<float> target)
    {
        target.Clear();
        RecorderSource current;
        RecorderDsp processor;
        lock (gate)
        {
            if (closed || paused || failure != null) return;
            current = Source;
            processor = dsp;
            while (queue.TryPeek(out var packet))
            {
                long end = packet.Start + packet.Samples.Length;
                long left = Math.Max(start, packet.Start), right = Math.Min(start + target.Length, end);
                if (left < right)
                    packet.Samples.AsSpan((int)(left - packet.Start), (int)(right - left))
                        .CopyTo(target[(int)(left - start)..]);
                if (end > start + target.Length) break;
                queued -= queue.Dequeue().Samples.Length;
            }
        }
        processor.Process(target, current.Gain, current.Effects);
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            ResetMonitor();
            tape = null;
        }
        if (stream != null) await stream.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class RecordingOutput(string uid, Func<long> now) : IAsyncDisposable
{
    private IAudioOutput? stream;
    private volatile string? failure;
    public string Uid { get; } = uid;
    public string? Failure => failure;
    public long FailedAt { get; private set; }
    public readonly float[] Buffer = new float[RecordingMix.Block];

    internal async Task OpenAsync(IAudioPlatform platform, CancellationToken ct)
    {
        try { stream = await platform.StartOutputAsync(Uid, Fail, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Fail(ex.Message); }
    }

    private void Fail(string message)
    {
        FailedAt = now();
        failure = string.IsNullOrWhiteSpace(message) ? "Выход отключился." : message;
    }

    internal void Push()
    {
        if (failure != null || stream == null) return;
        for (int i = 0; i < Buffer.Length; i++) Buffer[i] = RecorderDsp.Limit(Buffer[i]);
        try { stream.Write(Buffer); }
        catch (Exception ex) { Fail(ex.Message); }
    }

    public async ValueTask DisposeAsync()
    {
        if (stream != null) await stream.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Use the same host clock for all inputs. One 20 ms sum per output, one DSP
/// per source even if the source is routed to multiple playback devices.
/// </summary>
internal sealed class RecordingMix(Func<long> now, bool automatic) : IAsyncDisposable
{
    internal const int Block = Rate / 50;
    private const int Latency = Block * 3;
    private readonly Lock render = new();
    private readonly float[] scratch = new float[Block];
    private readonly CancellationTokenSource lifetime = new();
    private (RecordingInput Input, RecordingOutput[] Destinations)[] routes = [];
    private RecordingOutput[] outputs = [];
    private Task? worker;
    private long cursor;

    internal void Configure(IEnumerable<RecordingInput> inputs, IReadOnlyDictionary<string, RecordingOutput> ports)
    {
        var next = inputs.Select(input => (Input: input, Destinations: input.Source.OutputUids
            .Where(ports.ContainsKey).Select(id => ports[id]).Distinct().ToArray()))
            .Where(pair => pair.Destinations.Length > 0).ToArray();
        lock (render)
        {
            if (routes.Length == 0) cursor = now() - Latency;
            routes = next;
            outputs = next.SelectMany(pair => pair.Destinations).Distinct().ToArray();
            if (automatic && routes.Length > 0) worker ??= Task.Run(RenderLoop);
        }
    }

    private async Task RenderLoop()
    {
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(8));
        try
        {
            while (await tick.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false)) Pump();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    internal void Pump()
    {
        lock (render)
        {
            if (outputs.Length == 0) return;
            long target = now() - Latency;
            if (target - cursor > Block * 5) cursor = target - Block;
            while (cursor + Block <= target)
            {
                foreach (var output in outputs) Array.Clear(output.Buffer);
                foreach (var (input, destinations) in routes)
                {
                    input.Render(cursor, scratch);
                    foreach (var output in destinations)
                        for (int i = 0; i < Block; i++) output.Buffer[i] += scratch[i];
                }
                foreach (var output in outputs) output.Push();
                cursor += Block;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        if (worker != null) await worker.ConfigureAwait(false);
        lifetime.Dispose();
    }
}
