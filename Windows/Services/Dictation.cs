using System.Threading.Channels;

namespace Fari;

public sealed record DictationResult(string? Path, string Text, string? Error);

// One instance per press. The input callback never waits for disk, UI or ASR.
// Only the disk worker forwards packets for preview. When preview falls behind
// the disk worker still has the full recording for a final local pass.
public sealed class Dictation(IAudioPlatform platform, SpeechService speech, string appDataPath) : IAsyncDisposable
{
    private const int QueuedFrames = 12 * AudioClock.Rate;
    private static Channel<AudioPacket> Queue() => Channel.CreateBounded<AudioPacket>(
        new BoundedChannelOptions(512)
        {
            SingleReader = true, SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false
        });

    private readonly object gate = new();
    private readonly Channel<AudioPacket> capture = Queue(), live = Queue();
    private readonly CancellationTokenSource opening = new();
    private readonly Guid id = Guid.NewGuid();
    private Task? start;
    private Task<DictationResult>? stop;
    private Task writer = Task.CompletedTask;
    private Task<string?> recognizer = Task.FromResult<string?>(null);
    private IAsyncDisposable?[] devices = [];
    private string? captureError, path;
    private PrivateSpeechBuffer? temporary;
    private string model = "tiny", preview = "";
    private int accepting, pending, previewPending;
    private volatile bool skipLive;
    private bool disposed;
    private long frames;
    private float peak;
    private double peakAt;

    public double Gain { get; init; } = 1;
    public bool TextOnly { get; init; }
    public event Action<string>? Faulted;
    public string Preview => Volatile.Read(ref preview);
    public double Elapsed => Interlocked.Read(ref frames) / (double)AudioClock.Rate;
    public float Peak => AudioClock.Now - Volatile.Read(ref peakAt) > .25 ? 0 : Volatile.Read(ref peak);

    public Task StartAsync(RecorderSource input, string model, CancellationToken ct = default) =>
        StartAsync([input], model, ct);

    public Task StartAsync(IReadOnlyList<RecorderSource> inputs, string model, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ct.ThrowIfCancellationRequested();
        TranscriptModels.Validate(model);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (start != null || stop != null) throw new InvalidOperationException("Для новой диктовки нужен новый сеанс.");
            this.model = model;
            var sources = inputs.Select(source => source.DeepCopy()).ToArray();
            return start = Task.Run(() => OpenAsync(sources, ct));
        }
    }

    private async Task OpenAsync(RecorderSource[] sources, CancellationToken external)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(external, opening.Token);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            if (!double.IsFinite(Gain) || Gain is < 0 or > 2)
                throw new ArgumentOutOfRangeException(nameof(Gain), "Чувствительность должна быть от 0 до 2.");
            if (sources.Length == 0 || sources.Any(s => s.Muted || !Enum.IsDefined(s.Kind)))
                throw new InvalidOperationException("Выбери включенный источник звука.");
            if (sources.Length > 1 && sources.Any(s => s.Kind != RecorderSourceKind.Application))
                throw new InvalidOperationException("Выбери один вход или несколько отдельных приложений.");
            if (sources.Any(s => s.Kind == RecorderSourceKind.Application && string.IsNullOrWhiteSpace(s.Uid)) ||
                sources.Select(s => s.Uid).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Length)
                throw new InvalidOperationException("Проверь список выбранных приложений.");
            string folder = Path.GetFullPath(Path.Combine(appDataPath, TextOnly ? "PrivateAudio" : "Dictations"));
            Directory.CreateDirectory(folder);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Папка диктовок не должна быть ссылкой.");
            bool timed = sources[0].Kind != RecorderSourceKind.Microphone;
            writer = Task.Run(() => WriteAsync(folder, timed, sources.Length > 1));
            recognizer = Task.Run(PreviewAsync);
            linked.Token.ThrowIfCancellationRequested();
            Volatile.Write(ref accepting, 1);
            devices = new IAsyncDisposable?[sources.Length];
            // Each application must receive its own exact process tap. Never
            // substitute a system or microphone stream after a failed open.
            async Task OpenOne(RecorderSource source, int index)
            {
                try
                {
                    linked.Token.ThrowIfCancellationRequested();
                    devices[index] = await platform.StartInputAsync(source, Receive, reason =>
                        Fail(sources.Length == 1 ? reason : $"{source.Name}. {reason}"), linked.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!linked.IsCancellationRequested)
                {
                    Interlocked.CompareExchange(ref captureError, ex.Message, null);
                    linked.Cancel();
                    throw;
                }
            }
            await Task.WhenAll(sources.Select(OpenOne)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (opening.IsCancellationRequested)
        {
            // The key was released while the device was opening. StopAsync
            // still owns and drains any packets received during startup.
        }
        catch (Exception ex)
        {
            Volatile.Write(ref accepting, 0);
            Interlocked.CompareExchange(ref captureError, ex.Message, null);
            _ = StopAsync();
            throw;
        }
    }

    private void Receive(AudioPacket packet)
    {
        if (Volatile.Read(ref accepting) == 0) return;
        if (packet.Samples is not { Length: > 0 } samples) return;
        if (samples.Length > QueuedFrames || RecordingClock.Stamp(packet.Time) < 0)
        {
            Fail("Микрофон вернул некорректный блок звука.");
            return;
        }
        int queued = Interlocked.Add(ref pending, samples.Length);
        // WASAPI transfers ownership of its array. No allocation, disk write,
        // waiting or recognition is required on the real-time thread.
        if (queued <= QueuedFrames && capture.Writer.TryWrite(packet)) return;
        Interlocked.Add(ref pending, -samples.Length);
        if (Volatile.Read(ref accepting) != 0)
            Fail("Запись не успевает за источником. Диктовка остановлена, часть звука могла потеряться.");
    }

    private void Fail(string reason)
    {
        string message = string.IsNullOrWhiteSpace(reason) ? "Источник звука отключился." : reason;
        if (Interlocked.Exchange(ref accepting, 0) == 0) return;
        if (Interlocked.CompareExchange(ref captureError, message, null) != null) return;
        // Never dispose the driver from its own callback. A second stop from
        // the UI observes the same task and cannot close the WAV twice.
        _ = Task.Run(() =>
        {
            _ = StopAsync();
            try { Faulted?.Invoke(message); }
            catch (Exception) { /* UI lifetime is independent of audio cleanup. */ }
        });
    }

    private void CaptureProblem(string message)
    {
        Fail(message);
        // A final checkpoint can fail after input has already been closed.
        Interlocked.CompareExchange(ref captureError, message, null);
    }

    // Reorder only a short window of independent process callbacks. Pages
    // are keyed to the shared WASAPI clock. They expire on wall time, so one
    // silent or slow process cannot hold back every other application.
    private const int PageFrames = AudioClock.Rate / 20;
    private sealed class MixPage
    {
        internal readonly double Ready = AudioClock.Now + .18;
        internal readonly float[] Samples = new float[PageFrames];
        internal int First = PageFrames, End;

        internal void Add(int offset, ReadOnlySpan<float> input)
        {
            First = Math.Min(First, offset);
            End = Math.Max(End, offset + input.Length);
            for (int i = 0; i < input.Length; i++)
                if (float.IsFinite(input[i])) Samples[offset + i] += Math.Clamp(input[i], -1, 1);
        }

        internal AudioPacket Packet(long at) => new(RecordingClock.Seconds(at + First), Samples[First..End]);
    }

    private async IAsyncEnumerable<AudioPacket> Packets(bool timed, bool mix)
    {
        var pages = new SortedDictionary<long, MixPage>();
        long committed = -1;
        double? clockOffset = null;
        Task<bool>? waiting = null;
        Task? timer = null;
        bool done = false;
        while (true)
        {
            for (int i = 0; i < 128 && capture.Reader.TryRead(out var packet); i++)
            {
                Interlocked.Add(ref pending, -packet.Samples.Length);
                if (timed)
                {
                    // Bound sparse-file offsets even if a driver clock jumps.
                    double offset = packet.Time - AudioClock.Now;
                    clockOffset ??= offset;
                    if (Math.Abs(offset - clockOffset.Value) > 30)
                    {
                        CaptureProblem("Изменились временные метки источника звука.");
                        continue;
                    }
                }
                if (!mix) { yield return packet; continue; }
                long at = RecordingClock.Stamp(packet.Time);
                if (at < committed)
                {
                    CaptureProblem("Звук приложения пришел слишком поздно. В диктовке есть пропуск.");
                    continue;
                }
                for (int pos = 0; pos < packet.Samples.Length;)
                {
                    int index = (int)(at % PageFrames);
                    long key = at - index;
                    if (!pages.TryGetValue(key, out var page))
                    {
                        if (pages.Count >= QueuedFrames / PageFrames)
                        {
                            CaptureProblem("Переполнена очередь звука приложений. Диктовка остановлена.");
                            break;
                        }
                        pages[key] = page = new();
                    }
                    int n = Math.Min(PageFrames - index, packet.Samples.Length - pos);
                    page.Add(index, packet.Samples.AsSpan(pos, n));
                    pos += n;
                    at += n;
                }
            }
            while (pages.Count != 0)
            {
                var (at, page) = pages.First();
                if (!done && page.Ready > AudioClock.Now) break;
                pages.Remove(at);
                committed = at + page.End;
                yield return page.Packet(at);
            }
            if (done) yield break;
            waiting ??= capture.Reader.WaitToReadAsync().AsTask();
            if (pages.Count != 0 && !waiting.IsCompleted)
            {
                timer ??= Task.Delay(30);
                if (await Task.WhenAny(waiting, timer).ConfigureAwait(false) == timer)
                {
                    timer = null;
                    continue;
                }
            }
            done = !await waiting.ConfigureAwait(false);
            waiting = null;
        }
    }

    private void OfferPreview(AudioPacket packet)
    {
        if (skipLive || captureError != null) return;
        if (Interlocked.Add(ref previewPending, packet.Samples.Length) > QueuedFrames || !live.Writer.TryWrite(packet))
        {
            Interlocked.Add(ref previewPending, -packet.Samples.Length);
            skipLive = true;
        }
    }

    private float[] Adjust(float[] input, bool mix)
    {
        if (!mix && Gain == 1) return input;
        // Apply gain once to the complete mix. A soft knee avoids clipping
        // without changing the level or settings of the system device.
        var result = mix ? input : new float[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            float x = float.IsFinite(input[i]) ? input[i] * (float)Gain : 0;
            float level = Math.Abs(x);
            result[i] = level > .90f ? MathF.CopySign(.90f + .08f * MathF.Tanh((level - .90f) / .08f), x) : x;
        }
        return result;
    }

    private async Task WriteAsync(string folder, bool timed, bool mix)
    {
        RecordingWav? file = null;
        short[] pcm = [];
        double? previousEnd = null;
        long? origin = null;
        try
        {
            await foreach (var packet in Packets(timed, mix).ConfigureAwait(false))
            {
                var samples = Adjust(packet.Samples, mix);
                if (file == null && temporary == null)
                {
                    if (TextOnly) temporary = new PrivateSpeechBuffer(folder);
                    else
                    {
                        string destination = Path.Combine(folder, $"{id:D}.wav");
                        file = new RecordingWav(destination); // CreateNew, exclusive, no empty file on a short press.
                        path = destination;
                    }
                }
                if (pcm.Length < samples.Length) pcm = new short[samples.Length];
                float maximum = 0;
                for (int i = 0; i < samples.Length; i++)
                {
                    pcm[i] = RecordingClock.Pcm16(samples[i]);
                    maximum = Math.Max(maximum, Math.Abs((int)pcm[i]) / 32768f);
                }
                long stamp = RecordingClock.Stamp(packet.Time);
                origin ??= stamp;
                // A quiet application may publish no packets. Sparse WAV ranges
                // keep its next word on the right clock, without waiting for it.
                long previous = file?.Frames ?? temporary!.Frames;
                long position = timed ? Math.Max(previous, stamp - origin.Value) : previous;
                long gap = position - previous;
                if (gap > 0)
                {
                    // Bound live silence work. Long gaps must not allocate a
                    // buffer proportional to the duration of a quiet process.
                    int quiet = (int)Math.Min(gap, 3 * AudioClock.Rate);
                    OfferPreview(new(packet.Time - quiet / (double)AudioClock.Rate, new float[quiet]));
                }
                if (file != null) file.Write(pcm.AsSpan(0, samples.Length), position);
                else temporary!.Write(pcm.AsSpan(0, samples.Length), position);
                Interlocked.Exchange(ref frames, file?.Frames ?? temporary!.Frames);
                Volatile.Write(ref peak, maximum);
                Volatile.Write(ref peakAt, AudioClock.Now);
                if (file != null && (file.SyncedFrames == 0 || file.Frames - file.SyncedFrames >= AudioClock.Rate))
                    file.Checkpoint();
                if (!timed && previousEnd != null && packet.Time - previousEnd > .25)
                    CaptureProblem("Микрофон прервал передачу звука. В диктовке есть пропуск.");
                previousEnd = packet.Time + samples.Length / (double)AudioClock.Rate;
                OfferPreview(new(packet.Time, samples));
            }
        }
        catch (Exception ex) { CaptureProblem("Не удалось записать диктовку. " + ex.Message); }
        finally
        {
            try { file?.Dispose(); }
            catch (Exception ex) { CaptureProblem("Не удалось записать диктовку. " + ex.Message); }
            live.Writer.TryComplete();
        }
    }

    private async Task<string?> PreviewAsync()
    {
        SpeechStream? stream = null;
        try
        {
            await foreach (var packet in live.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Interlocked.Add(ref previewPending, -packet.Samples.Length);
                if (skipLive || captureError != null) return null;
                stream ??= speech.OpenStream();
                Volatile.Write(ref preview, stream.Push(packet.Samples));
            }
            return skipLive || captureError != null || model != "tiny" ? null : stream?.Finish();
        }
        catch (Exception)
        {
            // Preview is best effort. Retry the requested model on the full audio.
            skipLive = true;
            return null;
        }
        finally { stream?.Dispose(); }
    }

    public Task<DictationResult> StopAsync(CancellationToken ct = default)
    {
        lock (gate) return stop ??= Task.Run(() => FinishAsync(ct));
    }

    private async Task<DictationResult> FinishAsync(CancellationToken token)
    {
        try { return await FinalizeCaptureAsync(token).ConfigureAwait(false); }
        finally
        {
            temporary?.Dispose();
            temporary = null;
        }
    }

    private async Task<DictationResult> FinalizeCaptureAsync(CancellationToken token)
    {
        try { opening.Cancel(); }
        catch (AggregateException ex) { Interlocked.CompareExchange(ref captureError, ex.GetBaseException().Message, null); }
        if (start != null) await start.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        async Task CloseAsync(IAsyncDisposable? input)
        {
            if (input == null) return;
            try { await input.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { Interlocked.CompareExchange(ref captureError, ex.Message, null); }
        }
        await Task.WhenAll(devices.Select(CloseAsync)).ConfigureAwait(false);
        Volatile.Write(ref accepting, 0);
        if (model != "tiny" || token.IsCancellationRequested) skipLive = true;
        capture.Writer.TryComplete();
        await writer.ConfigureAwait(false);
        while (capture.Reader.TryRead(out _)) { } // Release buffers after a failed disk write.
        Volatile.Write(ref peak, 0);
        using var cancel = token.Register(() => skipLive = true);
        string? text;
        try { text = await recognizer.ConfigureAwait(false); }
        catch (Exception) { text = null; } // A failed preview teardown cannot suppress the saved path.
        while (live.Reader.TryRead(out _)) { }
        if ((path == null && temporary == null) || captureError != null) return new(path, "", captureError);
        try
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text))
            {
                var phrases = temporary != null
                    ? await speech.RecognizePrivateAsync(temporary, id, model, token).ConfigureAwait(false)
                    : await speech.RecognizeAsync(path!, id, model, ct: token).ConfigureAwait(false);
                text = string.Join(' ', phrases.Select(p => p.Text));
            }
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text)) return new(path, "", "Речь не распознана.");
            Volatile.Write(ref preview, text);
            return new(path, text.Trim(), null);
        }
        catch (OperationCanceledException) { return new(path, "", "Распознавание отменено."); }
        catch (Exception ex) { return new(path, "", ex.Message); }
    }

    public async ValueTask DisposeAsync()
    {
        bool first;
        lock (gate) { first = !disposed; disposed = true; }
        try { await StopAsync().ConfigureAwait(false); }
        finally { if (first) opening.Dispose(); }
    }
}
