namespace Fari;

internal enum StudioBus { Recording, Text, Device }

internal sealed record StudioPort(StudioBus Bus, string Key, string Name, string Description,
    bool IsVirtual = false, bool Missing = false)
{
    internal bool Connected(RecorderSource input) => Bus switch
    {
        StudioBus.Recording => input.Record,
        StudioBus.Text => input.Record && input.Transcribe,
        _ => input.OutputUids.Contains(Key, StringComparer.OrdinalIgnoreCase)
    };

    internal void Toggle(RecorderSource input)
    {
        bool on = !Connected(input);
        switch (Bus)
        {
            case StudioBus.Recording:
                input.Record = on;
                if (!on) input.Transcribe = false;
                break;
            case StudioBus.Text:
                input.Transcribe = on;
                if (on) input.Record = true;
                break;
            default:
                input.Redirect = false;
                if (on) input.OutputUids.Add(Key);
                else input.OutputUids.RemoveAll(uid => StudioRouting.Same(uid, Key));
                break;
        }
    }

    internal string? Confirmation(RecorderSource source)
    {
        if (Bus != StudioBus.Device || Connected(source)) return null;
        if (IsVirtual && source.Kind != RecorderSourceKind.Microphone)
            return "Не выбирай этот кабель микрофоном в том же приложении. Собеседники услышат собственный голос.";
        if (!IsVirtual && source.Kind == RecorderSourceKind.Microphone)
            return "Слушай микрофон в наушниках. При выводе на динамики может появиться резкий свист.";
        if (!IsVirtual && source.Kind == RecorderSourceKind.System)
            return "Windows продолжит воспроизведение. Если выбрать тот же выход, звук повторится с задержкой.";
        if (!IsVirtual) return "Fari отправит копию звука. Приложение продолжит играть через обычный выход.";
        return null;
    }
}

internal static class StudioRouting
{
    internal const string RequiresApps = "Windows не дает записать одно приложение отдельно. «Звук компьютера» включает все, что слышно на основном выходе.";
    internal static string MissingConversationSource(AudioDevices devices) => devices.ProcessLoopback
        ? "Для разговора добавь приложение или звук компьютера." : "Для разговора добавь «Звук компьютера».";
    internal static bool Same(string? left, string? right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);

    internal static string? VirtualDeviceIssue(IStudioHost host)
    {
        if (!host.VirtualMicActive || host.Status.Phase != RecordingPhase.Monitoring) return null;
        var source = host.Profile.Sources.FirstOrDefault();
        if (source == null || !host.Devices.Inputs.Any(d => !d.IsVirtual && Same(source.Uid, d.Uid)))
            return "Микрофон недоступен";
        if (!host.Devices.Outputs.Any(d => d.IsVirtual && Same(source.OutputUids.FirstOrDefault(), d.Uid)))
            return "Кабель недоступен";
        return null;
    }

    internal static IEnumerable<StudioPort> Ports(RecorderProfile profile, AudioDevices devices)
    {
        yield return new(StudioBus.Recording, "record", "Запись", "Отдельная дорожка");
        yield return new(StudioBus.Text, "text", "Расшифровка",
            profile.AutoTranscribe ? "Включает запись" : "Текст после записи выключен");
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var endpoint in devices.Outputs)
        {
            if (known.Add(endpoint.Uid))
                yield return new(StudioBus.Device, endpoint.Uid, endpoint.Name,
                    endpoint.IsVirtual ? "Виртуальный кабель" : "Копия звука", endpoint.IsVirtual);
        }
        foreach (string uid in profile.Sources.SelectMany(s => s.OutputUids))
        {
            if (known.Add(uid)) yield return new(StudioBus.Device, uid, "Выход отключен", "Нажми, чтобы убрать", Missing: true);
        }
    }

    private static AudioEndpoint? Mic(RecorderSource s, AudioDevices devices) =>
        devices.Inputs.FirstOrDefault(e => s.Uid is null ? e.IsDefault : Same(e.Uid, s.Uid));

    internal const string AlreadyConnected = "Уже подключен";

    // Recompute the system exclusions from the proposed inputs. The old list is
    // valid for the previous profile and may contain an app that has been removed.
    private static string? CheckGraph(IEnumerable<RecorderSource> inputs, AudioDevices devices) =>
        WindowsAudioPlatform.RouteProblem(inputs.Select(s =>
            s.Kind == RecorderSourceKind.System && s.ExcludeIds.Count > 0 ? s with { ExcludeIds = [] } : s), devices);

    internal static string? CanAdd(RecorderProfile profile, AudioDevices devices, RecorderSource source, Guid? replaceMic = null)
    {
        if (replaceMic.HasValue)
        {
            var previous = profile.Sources.Find(s => s.Id == replaceMic && s.Kind == RecorderSourceKind.Microphone);
            if (previous == null || source.Kind != RecorderSourceKind.Microphone) return "Микрофон отключен.";
            if (Same(previous.Uid, source.Uid)) return AlreadyConnected;
            // Keep the actual output routes when evaluating a replacement. A
            // virtual input in place of a physical one can cause a feedback loop.
            source = previous with { Uid = source.Uid, Name = source.Name };
        }
        else if (profile.Sources.Count >= 64) return "Достигнут предел в 64 источника.";
        var unchanged = profile.Sources.Where(s => s.Id != replaceMic);
        foreach (var item in unchanged.Where(s => s.Kind == source.Kind))
        {
            bool duplicate = Same(item.Uid, source.Uid) || source.Kind == RecorderSourceKind.System;
            if (item.Kind == RecorderSourceKind.Microphone && Mic(item, devices) is { } mic)
                duplicate |= Same(mic.Uid, Mic(source, devices)?.Uid);
            if (duplicate) return AlreadyConnected;
        }
        return CheckGraph(unchanged.Append(source), devices);
    }

    internal static string? CanToggle(RecorderProfile profile, AudioDevices devices, Guid id, StudioPort port)
    {
        var source = profile.Sources.Find(s => s.Id == id);
        if (source is null) return "Источник отключен.";
        if (port.Connected(source)) return null;
        if (port.Bus == StudioBus.Device && (port.Missing || !devices.Outputs.Any(o => Same(o.Uid, port.Key))))
            return "Выход недоступен.";
        var candidate = source with { OutputUids = [.. source.OutputUids], Muted = false };
        port.Toggle(candidate);
        return CheckGraph(profile.Sources.Select(s => s.Id == id ? candidate : s), devices);
    }

    internal static string? CanUnmute(RecorderProfile profile, AudioDevices devices, Guid id) =>
        CheckGraph(profile.Sources.Select(s => s.Id == id ? s with { Muted = false } : s), devices);

    internal static RecorderEffects Move(RecorderEffects current, RecorderStage stage, int delta)
    {
        var order = current.Stages.ToList();
        int from = order.IndexOf(stage), to = from + delta;
        if (from < 0 || to < 0 || to >= order.Count || from == to) return current;
        order.RemoveAt(from);
        order.Insert(to, stage);
        return current with { Order = order.SequenceEqual(Enum.GetValues<RecorderStage>()) ? null : order };
    }

    internal static string Label(RecorderMode mode) => mode switch
    {
        RecorderMode.Voice => "Диктофон", RecorderMode.Conversation => "Разговор", _ => "Своя схема"
    };

    internal static string Label(RecorderQuality q) => q switch
    {
        RecorderQuality.Compact => "Экономно · 32 кбит/с", RecorderQuality.Speech => "Речь · 64 кбит/с",
        RecorderQuality.High => "Высокое · 128 кбит/с", RecorderQuality.Lossless => "Без потерь · FLAC",
        _ => "Оригинал · WAV"
    };

    internal static string Label(RecorderStage stage) => stage switch
    {
        RecorderStage.HighPass => "Фильтр низкого гула", RecorderStage.NoiseReduction => "Подавление шума",
        RecorderStage.Tone => "Эквалайзер", _ => "Выравнивание громкости"
    };

    internal static string Summary(RecorderEffects effects, bool compact = false) => !effects.Enabled ? "" :
        string.Join(" → ", effects.Stages.Where(stage => stage switch
        {
            RecorderStage.HighPass => effects.HighPass, RecorderStage.NoiseReduction => effects.NoiseReduction,
            RecorderStage.Tone => effects.Bass != 0 || effects.Treble != 0, _ => effects.Compression
        }).Select(stage => !compact ? Label(stage) : stage switch
        {
            RecorderStage.HighPass => "Гул", RecorderStage.NoiseReduction => "Шум",
            RecorderStage.Tone => "Тембр", _ => "Уровень"
        }));
}

/// <summary>Always edit the latest host snapshot. Flyouts may stay open through device changes.</summary>
internal sealed class StudioSession(IStudioHost host)
{
    private readonly Dictionary<Guid, StudioPeakHistory> _peaks = [];
    private string? _dismissedWarning;

    internal StudioPeakHistory Peaks(Guid id)
    {
        if (!_peaks.TryGetValue(id, out var item)) _peaks.Add(id, item = new());
        return item;
    }

    internal void UpdatePeaks()
    {
        var status = Status;
        foreach (var id in _peaks.Keys.Where(id => Source(id) == null).ToArray()) _peaks.Remove(id);
        foreach (var input in Profile.Sources)
            Peaks(input.Id).Update(input, status.Levels.FirstOrDefault(l => l.Id == input.Id), status.Phase);
    }

    internal string? Warning
    {
        get
        {
            var warning = Status.Warning;
            if (_dismissedWarning != warning) _dismissedWarning = null;
            return Error ?? host.Warning ?? (_dismissedWarning == null ? warning : null);
        }
    }

    internal void Dismiss()
    {
        if (Error != null) { ShowError(null); return; }
        if (host.Warning != null) { host.ClearWarning(); return; }
        _dismissedWarning = Status.Warning;
        Changed?.Invoke();
    }

    internal IStudioHost Host => host;
    internal RecorderProfile Profile => host.Profile;
    internal RecordingStatus Status => host.Status;
    internal bool Locked => host.VirtualMicActive || Status.Phase is RecordingPhase.Starting or RecordingPhase.Stopping;
    internal RecorderSource? Source(Guid id) => Profile.Sources.Find(s => s.Id == id);
    internal string? Error { get; private set; }
    internal event Action? Changed;

    internal void ShowError(string? error)
    {
        Error = error;
        Changed?.Invoke();
    }

    internal void Execute(Action command)
    {
        try { command(); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    internal async Task Run(Func<Task> command)
    {
        try { await command(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    internal void Edit(Action<RecorderProfile> edit)
    {
        if (Locked) return;
        var profile = Profile.DeepCopy();
        edit(profile);
        Execute(() => host.SetProfile(profile));
    }

    internal void Edit(Guid id, Action<RecorderSource> edit)
    {
        if (Source(id) != null) Edit(p => edit(p.Sources.First(s => s.Id == id)));
    }

    internal void Mute(Guid id)
    {
        if (Source(id) is not { } source) return;
        if (source.Muted && StudioRouting.CanUnmute(Profile, host.Devices, id) is { } reason)
        {
            ShowError(reason);
            return;
        }
        Edit(id, s => s.Muted = !s.Muted);
    }

    internal void Toggle(Guid id, StudioPort port)
    {
        string? reason = StudioRouting.CanToggle(Profile, host.Devices, id, port);
        if (reason != null) { ShowError(reason); return; }
        Edit(id, port.Toggle);
    }
}
