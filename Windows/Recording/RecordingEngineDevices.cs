using static Fari.RecordingClock;
using static Fari.RecordingPhase;

namespace Fari;

public sealed partial class RecordingEngine
{
    private const string VirtualMicProblem = "Для передачи голоса выбери один физический микрофон и один виртуальный кабель.";

    // Validate the unmodified profile. Normalizing duplicate routes or applying
    // the usual monitor-only Record override would hide unsafe settings here.
    private static bool VirtualMicProfile(RecorderProfile profile) =>
        profile is { VirtualMic: true, FallbackMic: false, AutoTranscribe: false,
            Sources: [{ Kind: RecorderSourceKind.Microphone, Record: false, Transcribe: false,
                Muted: false, Redirect: false, Uid: var input, OutputUids: [var output] }] } &&
        !string.IsNullOrWhiteSpace(input) && !string.IsNullOrWhiteSpace(output) && !Uids.Equals(input, output);

    internal static bool ValidVirtualMic(RecorderProfile profile, AudioDevices devices)
    {
        if (!VirtualMicProfile(profile)) return false;
        var source = profile.Sources[0];
        return Unique(devices.Inputs, source.Uid!, false) && Unique(devices.Outputs, source.OutputUids[0], true);

        static bool Unique(IEnumerable<AudioEndpoint> endpoints, string uid, bool isVirtual) =>
            endpoints.Where(e => Uids.Equals(uid, e.Uid)).Take(2).ToArray() is [var endpoint] &&
            endpoint.IsVirtual == isVirtual;
    }

    private static RecorderProfile Validate(RecorderProfile requested, RecordingPhase mode, bool changing = false)
    {
        if (requested.VirtualMic && (mode != Monitoring || !VirtualMicProfile(requested)))
            throw new InvalidOperationException(VirtualMicProblem);
        if (requested.Sources.Count > 64 || requested.Sources.Any(s => s.Id == Guid.Empty) ||
            requested.Sources.Select(s => s.Id).Distinct().Count() != requested.Sources.Count)
            throw new InvalidOperationException("Проверь список источников. Можно подключить до 64 разных дорожек.");
        if (mode == Buffering && requested.BufferSeconds is < 1 or > 300)
            throw new InvalidOperationException("Выбери длительность буфера до пяти минут.");
        foreach (var source in requested.Sources)
        {
            if (!Enum.IsDefined(source.Kind) || !double.IsFinite(source.Gain) ||
                !double.IsFinite(source.Effects.Bass) || !double.IsFinite(source.Effects.Treble))
                throw new InvalidOperationException("Проверь настройки входа и эффектов.");
            source.Gain = Math.Clamp(source.Gain, 0, 2);
            source.OutputUids = source.OutputUids.Distinct(Uids).ToList();
            source.Effects.Order = source.Effects.Order?.Where(Enum.IsDefined).Distinct().ToList();
        }
        var active = requested.Sources.Where(s => !s.Muted).ToArray();
        if (active.SelectMany(s => s.OutputUids).Distinct(Uids).Count() > 64)
            throw new InvalidOperationException("Можно подключить до 64 устройств вывода.");
        if (active.Where(s => s.Kind == RecorderSourceKind.Application && (s.Record || s.OutputUids.Count > 0))
            .GroupBy(s => s.Uid, Uids).Any(g => g.Count() > 1))
            throw new InvalidOperationException("Это приложение уже подключено.");
        if (!changing && mode == Monitoring && !active.Any(s => s.OutputUids.Count > 0))
            throw new InvalidOperationException("Сначала выбери устройство вывода.");
        if (!changing && mode != Monitoring)
        {
            if (!active.Any(s => s.Record))
                throw new InvalidOperationException("Включи запись хотя бы для одного источника.");
            if (requested.Mode == RecorderMode.Conversation)
            {
                if (!active.Any(s => s.Record && s.Kind == RecorderSourceKind.Microphone))
                    throw new InvalidOperationException("Для разговора нужен включенный микрофон.");
                if (!active.Any(s => s.Record && s.Kind != RecorderSourceKind.Microphone))
                    throw new InvalidOperationException("Выбери приложение собеседника или звук компьютера.");
            }
        }
        return WindowsAudioPlatform.Normalize(requested);
    }

    private static IEnumerable<RecorderSource> Effective(RecorderProfile profile, RecordingPhase mode) =>
        mode == Monitoring ? profile.Sources.Select(s => s with { Record = false }) : profile.Sources;

    private async Task<AudioDevices> DevicesAsync(RecorderProfile profile, RecordingPhase mode, CancellationToken ct)
    {
        var devices = await audio.DevicesAsync(ct).ConfigureAwait(false);
        ValidateDevices(profile, mode, devices);
        return devices;
    }

    private static void ValidateDevices(RecorderProfile profile, RecordingPhase mode, AudioDevices devices,
        Guid? deferred = null)
    {
        if (profile.VirtualMic && (mode != Monitoring || !ValidVirtualMic(profile, devices)))
            throw new InvalidOperationException("Список устройств изменился. " + VirtualMicProblem);
        var routes = Effective(profile, mode).Where(s => s.Id != deferred);
        if (WindowsAudioPlatform.RouteProblem(routes, devices) is { } problem)
            throw new InvalidOperationException(problem);
    }

    // Windows may move the default input onto an already selected USB mic.
    // Keep the failed default track offline until the two endpoints differ.
    // Its duplicate must not block recovery of an unrelated app or output.
    private static Guid? DeferredDefault(Run run, AudioDevices devices)
    {
        if (devices.Inputs.FirstOrDefault(e => e.IsDefault) is not { } endpoint) return null;
        if (!run.Inputs.Values.Any(i => !i.Backup && i.Source.Kind == RecorderSourceKind.Microphone &&
                Uids.Equals(i.Source.Uid, endpoint.Uid))) return null;
        return run.Inputs.Values.FirstOrDefault(i => i.Failure != null &&
            i.Source.Kind == RecorderSourceKind.Microphone && i.Source.Uid == null)?.Source.Id;
    }

    private static bool SameDevice(RecorderSource a, RecorderSource b) =>
        a.Kind == b.Kind && Uids.Equals(a.Uid, b.Uid) && a.ExcludeIds.SequenceEqual(b.ExcludeIds, Uids);

    private static bool ReusesConnections(RecorderProfile old, RecorderProfile next) =>
        old.FallbackMic == next.FallbackMic && old.Sources.Count == next.Sources.Count &&
        old.Sources.Zip(next.Sources).All(pair =>
        {
            var (a, b) = pair;
            return a.Id == b.Id && SameDevice(a, b) && a.Redirect == b.Redirect &&
                (!a.Muted || b.Muted) && (a.Record || !b.Record) && a.OutputUids.SequenceEqual(b.OutputUids, Uids);
        });

    private static bool PermissionDenied(string failure) =>
        failure.Contains("разрешен", StringComparison.OrdinalIgnoreCase) ||
        failure.Contains("запрещен", StringComparison.OrdinalIgnoreCase) ||
        failure.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
        failure.Contains("нет доступа", StringComparison.OrdinalIgnoreCase) ||
        failure.Contains("0x80070005", StringComparison.OrdinalIgnoreCase);

    private static bool RetryDue(RecordingInput input, long mark) =>
        input.Failure is { } error && !PermissionDenied(error) &&
        mark - input.FailedAt >= Rate * (input.Source.Kind == RecorderSourceKind.Microphone ? 2 : 4);

    private static AudioEndpoint? AvailableBackup(Run run, RecordingInput input)
    {
        if (!run.Profile.FallbackMic || input.Backup || input.Source.Kind != RecorderSourceKind.Microphone ||
            input.Source.Uid == null || input.Failure is not { } problem || PermissionDenied(problem))
            return null;
        var backup = run.Devices.Inputs.FirstOrDefault(e => e.IsDefault && !e.IsVirtual);
        if (backup == null || Uids.Equals(backup.Uid, input.Source.Uid) ||
            UsesMic(run.Inputs.Values.Select(x => x.Source), backup.Uid, run.Devices, input.Source.Id))
            return null;
        return backup;
    }

    // An explicitly enabled fallback does not wait for the usual retry delay.
    private static bool ShouldRetry(Run run, long mark) =>
        run.Inputs.Values.Any(input => RetryDue(input, mark) || AvailableBackup(run, input) != null) ||
        run.Outputs.Values.Any(output => output.Failure != null && mark - output.FailedAt >= Rate * 3);

    private async Task ReconnectAsync(Run run, long mark, Guid? retry, CancellationToken ct,
        RecorderProfile? updated = null)
    {
        var profile = updated ?? run.Profile;
        if (profile.VirtualMic) run.Mix.Configure([], run.Outputs);
        try
        {
            var devices = await audio.DevicesAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var deferred = DeferredDefault(run, devices);
            ValidateDevices(profile, status.Phase, devices, deferred);
            await ConnectAsync(run, profile, devices, status.Phase, mark,
                CancellationToken.None, retry, automatic: retry == null, deferred: deferred).ConfigureAwait(false);
        }
        catch (Exception ex) when (profile.VirtualMic)
        {
            // A failed check also invalidates the previously opened pair.
            // Retain the fault for the UI and discard every queued sample.
            run.Mix.Configure([], run.Outputs);
            var outputs = CloseOutputsAsync(run, run.Outputs.Keys.ToArray());
            foreach (var input in run.Inputs.Values)
            {
                input.Fail(ex.Message);
                await CloseAsync(input, run).ConfigureAwait(false);
            }
            await outputs.ConfigureAwait(false);
            await ObserveAsync(run, now(), poll: false).ConfigureAwait(false);
            throw;
        }
    }

    private async Task ConnectAsync(Run run, RecorderProfile profile, AudioDevices devices, RecordingPhase mode,
        long mark, CancellationToken ct, Guid? retry = null, bool automatic = false, bool retryOnStart = false,
        Guid? deferred = null)
    {
        // Keep muted and temporarily unavailable apps in the exclusion list.
        // Closing changed system streams before opening any new app prevents
        // hearing that app on both the system and isolated tracks.
        var requested = Effective(profile, mode).Where(s => !s.Muted && (s.Record || s.OutputUids.Count > 0))
            .ToDictionary(s => s.Id);
        if (deferred is Guid held) requested[held] = requested[held] with { OutputUids = [] };
        var active = requested.ToDictionary();
        var outputs = requested.Values.SelectMany(s => s.OutputUids).ToHashSet(Uids);
        var previous = run.Profile.Sources.ToDictionary(s => s.Id);
        List<Task> closing = [];
        foreach (var (id, input) in run.Inputs.ToArray())
        {
            if (active.TryGetValue(id, out var next))
            {
                if (id == deferred)
                {
                    input.Configure(next, run.Tape, mode == Paused, mark);
                    closing.Add(CloseAsync(input, run));
                    continue;
                }
                bool keepBackup = input.Backup && profile.FallbackMic && previous.TryGetValue(id, out var old)
                    && SameDevice(old, next) && !UsesMic(requested.Values, input.Source.Uid, devices, id);
                if (keepBackup && id != retry)
                    active[id] = next = next with { Uid = input.Source.Uid, Name = input.Source.Name };
                bool retryFailed = retryOnStart && input.Failure is { } problem && !PermissionDenied(problem);
                if (id != retry && SameDevice(input.Source, next) && !retryFailed && !(automatic && RetryDue(input, mark)))
                {
                    input.Configure(next, run.Tape, mode == Paused, mark);
                    continue;
                }
                if (!SameDevice(input.Source, next))
                    run.Tape?.Note(mark, id, "Смена входа · " + next.Name);
                if (input.Backup && input.Failure != null) active[id] = requested[id];
            }
            closing.Add(CloseAsync(input, run));
            run.Inputs.Remove(id);
            run.Gaps.Remove(id);
        }

        run.Mix.Configure(mode == Paused || profile.VirtualMic ? [] : run.Inputs.Values, run.Outputs);
        var toClose = run.Outputs.Where(p => mode == Paused || !outputs.Contains(p.Key) ||
            (p.Value.Failure != null && (retry.HasValue || automatic && mark - p.Value.FailedAt >= Rate * 3)))
            .Select(p => p.Key).ToArray();
        closing.Add(CloseOutputsAsync(run, toClose));
        await Task.WhenAll(closing).ConfigureAwait(false);
        run.Profile = profile;
        run.Devices = devices;

        List<Task> opening = [];
        foreach (var (id, source) in active)
        {
            if (run.Inputs.ContainsKey(id)) continue;
            var input = new RecordingInput(now, source, mark);
            input.Configure(source, run.Tape, mode == Paused, mark);
            run.Inputs[id] = input;
            opening.Add(input.OpenAsync(audio, ct));
        }
        if (mode != Paused) opening.Add(OpenOutputsAsync(run, ct));
        await Task.WhenAll(opening).ConfigureAwait(false);
        // Opening WASAPI streams is asynchronous. Re-check the physical and
        // virtual endpoints before the mixer can submit its first packet.
        if (profile.VirtualMic)
        {
            run.Devices = await DevicesAsync(profile, mode, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var failure = run.Inputs.Values.Single().Failure ?? run.Outputs.Values.Single().Failure;
            if (failure != null) throw new InvalidOperationException("Передача голоса недоступна. " + failure);
        }
        if (profile.FallbackMic && mode != Paused)
            await FallbackAsync(run, devices, mode, ct).ConfigureAwait(false);
        if (mode != Paused) run.Mix.Configure(run.Inputs.Values, run.Outputs);
    }

    private static bool UsesMic(IEnumerable<RecorderSource> sources, string? uid, AudioDevices devices, Guid except)
    {
        string? system = devices.Inputs.FirstOrDefault(e => e.IsDefault)?.Uid;
        return sources.Any(s => s.Id != except && s.Kind == RecorderSourceKind.Microphone &&
            Uids.Equals(s.Uid ?? system, uid));
    }

    private async Task FallbackAsync(Run run, AudioDevices devices, RecordingPhase mode, CancellationToken ct)
    {
        // Explicit opt-in only. Never open a virtual cable as a replacement,
        // bypass a permission failure or duplicate a microphone on another track.
        foreach (var (id, input) in run.Inputs.ToArray())
        {
            if (AvailableBackup(run, input) is not { } backup) continue;
            var source = input.Source with { Uid = backup.Uid, Name = backup.Name };
            var effective = Effective(run.Profile, mode).Select(s => s.Id == id ? source : s);
            if (WindowsAudioPlatform.RouteProblem(effective, devices) != null) continue;
            long mark = now();
            string message = input.Source.Name + " · " + input.Failure;
            if (run.Alerts.GetValueOrDefault(id) != message) run.Tape?.Note(mark, id, message);
            await CloseAsync(input, run).ConfigureAwait(false);
            var replacement = new RecordingInput(now, source, mark, backup: true);
            replacement.Configure(source, run.Tape, false, mark);
            run.Inputs[id] = replacement;
            run.Gaps.Remove(id);
            await replacement.OpenAsync(audio, ct).ConfigureAwait(false);
            break;
        }
    }

    private async Task OpenOutputsAsync(Run run, CancellationToken ct)
    {
        List<Task> opening = [];
        foreach (string uid in run.Inputs.Values.SelectMany(input => input.Source.OutputUids).Distinct(Uids))
        {
            if (run.Outputs.ContainsKey(uid)) continue;
            var output = new RecordingOutput(uid, now);
            run.Outputs[uid] = output;
            opening.Add(output.OpenAsync(audio, ct));
        }
        await Task.WhenAll(opening).ConfigureAwait(false);
        if (!run.Profile.VirtualMic) run.Mix.Configure(run.Inputs.Values, run.Outputs);
    }

    private async Task CloseAsync(IAsyncDisposable stream, Run run)
    {
        try { await stream.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { run.Tape?.Note(now(), null, "Не удалось отключить устройство. " + ex.Message); }
    }

    private Task CloseOutputsAsync(Run run, IEnumerable<string> uids)
    {
        List<Task> closing = [];
        foreach (var uid in uids)
            if (run.Outputs.Remove(uid, out var output)) closing.Add(CloseAsync(output, run));
        return Task.WhenAll(closing);
    }

    private async Task DisconnectDevicesAsync(Run run)
    {
        await CloseAsync(run.Mix, run).ConfigureAwait(false);
        await Task.WhenAll(run.Inputs.Values.Select(input => CloseAsync(input, run))
            .Concat(run.Outputs.Values.Select(output => CloseAsync(output, run)))).ConfigureAwait(false);
        run.Inputs.Clear();
        run.Outputs.Clear();
    }

    private async Task DisconnectAsync(Run run)
    {
        try { await DisconnectDevicesAsync(run).ConfigureAwait(false); }
        finally { if (run.Tape != null) await run.Tape.DisposeAsync().ConfigureAwait(false); }
    }
}
