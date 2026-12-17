using static Fari.RecordingClock;
using static Fari.RecordingPhase;

namespace Fari;

/// <summary>
/// Lifecycle commands are serialized, independently of capture, playback and
/// disk work. Once a recording is admitted, stopping always finalizes its files.
/// The caller owns the audio platform and the recording library.
/// </summary>
public sealed partial class RecordingEngine : IRecordingEngine
{
    private static readonly StringComparer Uids = StringComparer.OrdinalIgnoreCase;
    private readonly IAudioPlatform audio;
    private readonly RecordingLibrary library;
    private readonly Func<long> now;
    private readonly SemaphoreSlim control = new(1, 1);
    private readonly Lock publication = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task ticker;
    private readonly bool automatic;
    private volatile RecordingStatus status = RecordingStatus.Idle;
    private bool disposed;
    private Run? live;

    private sealed class Run(RecorderProfile profile, long start, Func<long> now, bool automatic)
    {
        public RecorderProfile Profile = profile;
        public RecordingClock Clock = new(start);
        public RecordingTake? Tape;
        public readonly RecordingMix Mix = new(now, automatic);
        public AudioDevices Devices = AudioDevices.Empty;
        public readonly Dictionary<Guid, RecordingInput> Inputs = [];
        public readonly Dictionary<string, RecordingOutput> Outputs = new(Uids);
        public readonly List<RecorderBookmark> Marks = [];
        public readonly Dictionary<Guid, string> Alerts = [];
        public readonly Dictionary<string, string> OutputAlerts = new(Uids);
        public readonly Dictionary<Guid, int> Gaps = [];
        public TakeStatus Disk = TakeStatus.Empty;
        public long LastPoll, LastRetry;
    }

    public RecordingEngine(IAudioPlatform audio, RecordingLibrary library)
        : this(audio, library, () => AudioClock.Now, true) { }

    // Tests advance the monotonic clock without sleeping or opening WASAPI.
    internal RecordingEngine(IAudioPlatform audio, RecordingLibrary library, Func<double> clock, bool automatic)
    {
        this.automatic = automatic;
        this.audio = audio;
        this.library = library;
        now = () => Stamp(clock());
        ticker = automatic ? Task.Run(TickLoop) : Task.CompletedTask;
    }

    public RecordingStatus Status => status;

    public Task ArmAsync(RecorderProfile profile, CancellationToken ct = default) =>
        StartModeAsync(profile.DeepCopy(), Buffering, ct);

    public Task MonitorAsync(RecorderProfile profile, CancellationToken ct = default) =>
        StartModeAsync(profile.DeepCopy(), Monitoring, ct);

    public Task StartAsync(RecorderProfile profile, CancellationToken ct = default) =>
        StartModeAsync(profile.DeepCopy(), Recording, ct);

    private async Task EnterAsync(CancellationToken ct)
    {
        await control.WaitAsync(ct).ConfigureAwait(false);
        if (!disposed) return;
        control.Release();
        throw new ObjectDisposedException(nameof(RecordingEngine));
    }

    private void Phase(RecordingPhase phase)
    {
        lock (publication) status = status with { Phase = phase };
    }

    private async Task StartModeAsync(RecorderProfile requested, RecordingPhase mode, CancellationToken ct)
    {
        long mark = now();
        var date = DateTimeOffset.Now;
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            var previous = status;
            if (live != null && (live.Profile.VirtualMic ||
                !(mode == Recording && previous.Phase is Buffering or Monitoring)))
                throw new InvalidOperationException("Сначала заверши текущую сессию.");

            var profile = Validate(requested, mode);
            var devices = await DevicesAsync(profile, mode, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var active = live ?? new Run(profile, mark, now, automatic);
            var oldProfile = active.Profile;
            Phase(Starting);
            live = active;
            try
            {
                if (mode != Monitoring)
                    active.Tape ??= new(library, mode == Buffering ? profile.BufferSeconds : 0, mark);
                bool saving = mode is Recording or Buffering;
                await ConnectAsync(active, profile, devices, mode, mark, ct,
                    retryOnStart: saving).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (saving) RequireRecordingInputs(active,profile.Mode);
                if (mode == Recording)
                {
                    long start = await active.Tape!.BeginAsync(profile, mark, date).ConfigureAwait(false);
                    active.Clock = new(start);
                    // A saved buffer already contains its active alerts.
                    if (previous.Phase == Monitoring)
                    {
                        active.Alerts.Clear();
                        active.OutputAlerts.Clear();
                    }
                }
            }
            catch
            {
                if (previous.Phase == Idle)
                {
                    try { await DisconnectAsync(active).ConfigureAwait(false); }
                    finally { live = null; status = RecordingStatus.Idle; }
                }
                else
                {
                    // A failed admission (for example a full disk) must not
                    // discard an existing RAM buffer or leave monitoring armed.
                    if (previous.Phase == Monitoring && active.Tape is { } temporary)
                    {
                        active.Tape = null;
                        await temporary.DisposeAsync().ConfigureAwait(false);
                    }
                    try
                    {
                        await ConnectAsync(active, oldProfile, devices, previous.Phase, now(),
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    finally { status = previous; }
                }
                throw;
            }

            Phase(mode);
            await ObserveAsync(active, now(), poll: true).ConfigureAwait(false);
        }
        finally { control.Release(); }
    }

    // Validate the actual opened streams after fallback, before creating a
    // session. Silence alone is legitimate, especially while a call connects.
    private static void RequireRecordingInputs(Run run, RecorderMode mode)
    {
        bool microphone = false, remote = false;
        foreach (var input in run.Inputs.Values)
        {
            if (!input.Source.Record || input.Source.Muted || input.Failure != null) continue;
            if (input.Source.Kind == RecorderSourceKind.Microphone) microphone = true;
            else remote = true;
        }
        if (mode==RecorderMode.Conversation ? microphone && remote : microphone || remote) return;
        string side = !microphone && !remote ? "микрофон и звук собеседника" :
            microphone ? "звук собеседника" : "микрофон";
        var reasons = run.Inputs.Values.Where(i => i.Source.Record && i.Failure != null)
            .Select(i => i.Source.Name + " · " + i.Failure).Distinct().Take(2);
        if (mode!=RecorderMode.Conversation)
            throw new InvalidOperationException("Не удалось подключить ни один источник записи. " + string.Join(" ",reasons));
        throw new InvalidOperationException($"Не удалось подключить {side}. " +
            string.Join(" ", reasons) + " Для записи одной стороны выбери «Своя схема».");
    }

    public async Task ApplyAsync(RecorderProfile profile, CancellationToken ct = default)
    {
        var requested = profile.DeepCopy();
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            if (live is not { } active) return;
            var mode = status.Phase;
            var next = Validate(requested, mode, changing: true);
            if (active.Profile.VirtualMic || next.VirtualMic)
            {
                if (active.Profile.VirtualMic != next.VirtualMic || !ReusesConnections(active.Profile, next))
                    throw new InvalidOperationException("Останови передачу звука перед сменой устройств.");
                await ReconnectAsync(active, now(), null, ct, next).ConfigureAwait(false);
                await ObserveAsync(active, now(), poll: false).ConfigureAwait(false);
                return;
            }
            // Gain, effect and mute changes must not wait on a complete
            // WASAPI/COM device enumeration on every slider movement.
            var devices = ReusesConnections(active.Profile, next) ? active.Devices :
                await DevicesAsync(next, mode, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            long mark = now();
            if (active.Tape != null) await active.Tape.ConfigureAsync(next, mark).ConfigureAwait(false);
            // Once the manifest changes, apply the entire graph even if the UI
            // has already queued another edit or requested cancellation.
            await ConnectAsync(active, next, devices, mode, mark, CancellationToken.None).ConfigureAwait(false);
            await ObserveAsync(active, now(), poll: true).ConfigureAwait(false);
        }
        finally { control.Release(); }
    }

    public async Task RetryAsync(Guid sourceId, CancellationToken ct = default)
    {
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            if (live is not { } active || active.Profile.Sources.All(s => s.Id != sourceId)) return;
            await ReconnectAsync(active, now(), sourceId, ct).ConfigureAwait(false);
            await ObserveAsync(active, now(), poll: false).ConfigureAwait(false);
        }
        finally { control.Release(); }
    }

    public async Task PauseAsync(bool paused, CancellationToken ct = default)
    {
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            if (live is not { } active || status.Phase != (paused ? Recording : Paused)) return;
            long mark = now();
            var next = paused ? Paused : Recording;
            Task flush;
            lock (publication)
            {
                active.Clock.SetPaused(paused, mark);
                flush = active.Tape!.PauseAsync(paused, mark);
                status = status with { Phase = next, Elapsed = Seconds(active.Clock.Elapsed(mark)) };
            }
            if (paused) active.Mix.Configure([], active.Outputs);
            foreach (var input in active.Inputs.Values)
                input.Configure(input.Source, active.Tape, paused, mark);
            if (paused) await CloseOutputsAsync(active, active.Outputs.Keys.ToArray()).ConfigureAwait(false);
            else await OpenOutputsAsync(active, CancellationToken.None).ConfigureAwait(false);
            await flush.ConfigureAwait(false);
            await ObserveAsync(active, now(), poll: true).ConfigureAwait(false);
        }
        finally { control.Release(); }
    }

    public void Mark(string title)
    {
        lock (publication)
        {
            if (status.Phase is not (Recording or Paused) || live is not { } active) return;
            var mark = new RecorderBookmark
            {
                Time = Seconds(active.Clock.Elapsed(now())),
                Title = string.IsNullOrWhiteSpace(title) ? "Закладка " + (active.Marks.Count + 1) : title.Trim()
            };
            active.Marks.Add(mark);
            active.Tape!.Mark(mark);
            status = status with { Bookmarks = active.Marks.Select(x => x with { }).ToArray() };
        }
    }

    public async Task<RecorderSession?> SaveBufferAsync(CancellationToken ct = default)
    {
        long mark = now();
        var date = DateTimeOffset.Now;
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            if (live is not { } active || status.Phase != Buffering)
                throw new InvalidOperationException("Сначала включи буфер.");
            var disk = await active.Tape!.PollAsync(mark).ConfigureAwait(false);
            if (disk.Buffered == 0) throw new InvalidOperationException("В буфере пока нет звука.");
            ct.ThrowIfCancellationRequested();
            long start = await active.Tape.BeginAsync(active.Profile, mark, date).ConfigureAwait(false);
            active.Clock = new(start);
            return await FinishAsync(mark).ConfigureAwait(false);
        }
        finally { control.Release(); }
    }

    public async Task<RecorderSession?> StopAsync(CancellationToken ct = default)
    {
        long mark = now();
        await EnterAsync(ct).ConfigureAwait(false);
        try { return await FinishAsync(mark).ConfigureAwait(false); }
        finally { control.Release(); }
    }

    private async Task<RecorderSession?> FinishAsync(long mark)
    {
        if (live is not { } active) return null;
        Phase(Stopping);
        string? warning = null;
        try
        {
            var failures = active.Inputs.Where(kv => kv.Value.Failure != null)
                .ToDictionary(kv => kv.Key, kv => kv.Value.Failure!);
            await DisconnectDevicesAsync(active).ConfigureAwait(false);
            var saved = active.Tape == null ? null :
                await active.Tape.FinishAsync(mark, failures).ConfigureAwait(false);
            if (saved?.Interrupted == true) warning = "Запись сохранена частично. Проверь дорожки и журнал.";
            else if (saved != null)
            {
                var quiet = saved.Tracks.Where(t => t.Source.Record && !t.Source.Muted &&
                    !t.Waveform.Any(p => p > .0005f)).Select(t => t.Source.Name).ToArray();
                if (quiet.Length != 0) warning = "Нет слышимого звука · " + string.Join(", ", quiet);
                else if (active.Tape?.HadInputLoss == true)
                    warning = "Во время записи были перебои со звуком. Проверь журнал.";
            }
            return saved;
        }
        catch (Exception ex)
        {
            warning = "Не удалось завершить запись. " + ex.Message;
            throw;
        }
        finally
        {
            try { if (active.Tape != null) await active.Tape.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                live = null;
                status = RecordingStatus.Idle with { Warning = warning };
            }
        }
    }

    private async Task TickLoop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(90));
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
                if (status.Phase != Idle) await TickAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    internal async Task TickAsync(CancellationToken ct = default)
    {
        if (!await control.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            if (disposed || live is not { } active) return;
            long mark = now();
            active.Mix.Pump();
            await ObserveAsync(active, mark, poll: mark - active.LastPoll >= Rate / 4).ConfigureAwait(false);
            if (status.Phase != Paused && mark - active.LastRetry >= Rate && ShouldRetry(active, mark))
            {
                active.LastRetry = mark;
                await ReconnectAsync(active, mark, null, ct).ConfigureAwait(false);
                await ObserveAsync(active, now(), poll: false).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            lock (publication) status = status with { Warning = ex.Message };
        }
        finally { control.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await control.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            await ticker.ConfigureAwait(false);
            await FinishAsync(now()).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Dispose();
            control.Release();
        }
    }
}
