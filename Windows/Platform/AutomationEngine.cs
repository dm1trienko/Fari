namespace Fari;

public static class RuleValidation
{
    public static string? Schedule(ScheduleRule rule)
    {
        if (rule.NextLocal < DateTime.MinValue.AddDays(1) || !Enum.IsDefined(rule.Repeat) || rule.Minutes is < 1 or > 1440)
            return "Проверь время и длительность записи от 1 до 1440 минут.";
        return Profile(rule.Profile);
    }

    public static string? Call(CallRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Uid)) return "Выбери приложение для звонков.";
        if (Profile(rule.Profile) is { } problem) return problem;
        var tracks = rule.Profile.Sources.Where(s => s.Record && !s.Muted).ToList();
        if (!tracks.Any(s => s.Kind == RecorderSourceKind.Application && UidEquals(rule.Uid, s.Uid)))
            return "Добавь в схему дорожку выбранного приложения и включи ее запись.";
        if (!tracks.Any(s => s.Kind == RecorderSourceKind.Microphone))
            return "Для звонка нужна схема с включенной записью микрофона.";
        if (rule.Automatic && rule.Profile.Sources.Any(s => !s.Muted && (s.Record || s.OutputUids.Count > 0) &&
            (s.Kind == RecorderSourceKind.System || s.Kind == RecorderSourceKind.Application && !UidEquals(s.Uid, rule.Uid))))
            return "Для автозаписи оставь в схеме только микрофон и выбранное приложение.";
        return null;
    }

    private static bool UidEquals(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? Profile(RecorderProfile? profile)
    {
        if (profile?.Sources == null || !profile.Sources.Any(s => s.Record && !s.Muted))
            return "Выбери схему с включенной записью хотя бы одной дорожки.";
        var tracks = profile.Sources.Where(s => s.Record && !s.Muted).ToList();
        if (tracks.Any(s => s.Kind == RecorderSourceKind.Application && string.IsNullOrWhiteSpace(s.Uid)))
            return "Выбери приложение в схеме записи.";
        if (profile.Mode == RecorderMode.Conversation &&
            (!tracks.Any(s => s.Kind == RecorderSourceKind.Microphone) ||
             !tracks.Any(s => s.Kind != RecorderSourceKind.Microphone)))
            return "Для разговора включи запись микрофона и приложения или звука компьютера.";
        return null;
    }
}

internal sealed class AutomationEngine
{
    private sealed class CallState
    {
        public bool Active;
        public double? Since;
        public double? LastSample;

        public bool Changed(bool input, bool output, double now)
        {
            if (LastSample is { } last && (now < last || now - last > 6)) Since = null;
            LastSample = now;
            if (!(Active ? !input : input && output))
            {
                Since = null;
                return false;
            }
            Since ??= now;
            if (now - Since < (Active ? 30 : 4)) return false;
            Since = null;
            Active = !Active;
            return true;
        }
    }

    private static readonly StringComparer Uids = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, CallState> states = new(Uids);
    private AutomationSettings settings = new();
    private DateTimeOffset? previous;

    internal event Action<CallRule, AudioApplication>? Started;
    internal event Action<string>? Ended;
    internal event Action<ScheduleRule>? Scheduled;
    internal event Action? Changed;
    internal event Action<string>? Warning;

    internal void Apply(AutomationSettings value, DateTimeOffset now)
    {
        settings = value;
        previous ??= now;
        var allowed = settings.Calls.Where(r => r.Enabled && RuleValidation.Call(r) == null)
            .Select(r => r.Uid).ToHashSet(Uids);
        foreach (var uid in states.Keys.Where(uid => !allowed.Contains(uid)).ToArray())
        {
            if (states.Remove(uid, out var state) && state.Active) Ended?.Invoke(uid);
        }
    }

    internal void Tick(AudioDevices devices, DateTimeOffset now, double monotonic, TimeZoneInfo zone)
    {
        var last = previous ?? now;
        previous = now;
        var gap = (now - last).TotalSeconds;
        if (gap >= 30)
        {
            // No observations during sleep. An old call is not permission to
            // keep recording a new session after resume, even for the same app.
            var interrupted = states.Where(pair => pair.Value.Active).Select(pair => pair.Key).ToList();
            states.Clear();
            foreach (var uid in interrupted) Ended?.Invoke(uid);
        }
        var seen = new HashSet<string>(Uids);
        foreach (var rule in settings.Calls.ToArray())
        {
            if (!rule.Enabled || RuleValidation.Call(rule) != null || !seen.Add(rule.Uid)) continue;
            if (!states.TryGetValue(rule.Uid, out var state)) states[rule.Uid] = state = new();
            if (gap is < 0 or > 6) state.Since = null;
            // Do not infer a call from an installed app, an open window or playback alone.
            var app = devices.Applications.FirstOrDefault(a => Uids.Equals(a.Uid, rule.Uid) && a.Capturing && a.Rendering)
                ?? devices.Applications.FirstOrDefault(a => Uids.Equals(a.Uid, rule.Uid) && a.Capturing);
            if (!state.Changed(app?.Capturing == true, app?.Rendering == true, monotonic)) continue;
            if (state.Active && app != null)
                Started?.Invoke(rule with { Profile = rule.Profile.DeepCopy() }, app);
            else Ended?.Invoke(rule.Uid);
        }

        // Advance and persist first, before invoking a potentially reentrant recording action.
        var due = new List<ScheduleRule>();
        bool changed = false;
        string? warning = null;
        var local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        foreach (var rule in settings.Schedules.ToArray())
        {
            if (!rule.Enabled) continue;
            var at = DateTime.SpecifyKind(rule.NextLocal, DateTimeKind.Unspecified);
            if (at > local) continue;
            if (RuleValidation.Schedule(rule) is { } problem)
            {
                rule.Enabled = false;
                changed = true;
                warning = problem;
                continue;
            }
            if (!zone.IsInvalidTime(at))
            {
                // In a fall-back overlap, only the first occurrence is authorized.
                var offset = zone.IsAmbiguousTime(at) ? zone.GetAmbiguousTimeOffsets(at).Max() : zone.GetUtcOffset(at);
                var instant = new DateTimeOffset(at, offset);
                if (instant >= last && (now - instant).TotalSeconds is >= 0 and < 15 && gap is >= 0 and < 15)
                    due.Add(rule with { Profile = rule.Profile.DeepCopy() });
                else warning = "Время записи пропущено. Fari не начинает запись с опозданием.";
            }
            else warning = "Время записи пропущено при смене часового пояса.";
            Advance(rule, local, zone);
            changed = true;
        }
        if (changed) Changed?.Invoke();
        if (warning != null) Warning?.Invoke(warning);
        foreach (var rule in due) Scheduled?.Invoke(rule);
    }

    private static void Advance(ScheduleRule rule, DateTime local, TimeZoneInfo zone)
    {
        if (rule.Repeat == ScheduleRepeat.Once) { rule.Enabled = false; return; }
        var step = rule.Repeat == ScheduleRepeat.Daily ? 1 : 7;
        var start = DateTime.SpecifyKind(rule.NextLocal, DateTimeKind.Unspecified);
        var count = Math.Max(1, (int)((local - start).TotalDays / step) + 1);
        try
        {
            var next = start.AddDays(count * step);
            while (zone.IsInvalidTime(next)) next = next.AddDays(step);
            rule.NextLocal = next;
        }
        catch (ArgumentOutOfRangeException) { rule.Enabled = false; }
    }
}
