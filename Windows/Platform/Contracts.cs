namespace Fari;

public enum PlatformCommand
{
    DictateStart, DictateStop, DictateToggle, DictateCancel,
    RecordToggle, Bookmark, Pause, MuteMic, Buffer, SaveBuffer, Stop
}

public enum ScheduleRepeat { Once, Daily, Weekly }

[Flags]
public enum ShortcutModifiers { None = 0, Alt = 1, Control = 2, Shift = 4 }

public sealed record Shortcut(ShortcutModifiers Modifiers, int VirtualKey)
{
    public override string ToString() => ShortcutCatalog.Format(this);
}

public sealed record CallRule
{
    public string Uid { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool Automatic { get; set; }
    public RecorderProfile Profile { get; set; } = new();
}

public sealed record ScheduleRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool Enabled { get; set; } = true;
    // Unspecified wall time, following the user's local time zone.
    public DateTime NextLocal { get; set; }
    public int Minutes { get; set; } = 60;
    public ScheduleRepeat Repeat { get; set; }
    public RecorderProfile Profile { get; set; } = new();
}

public sealed record AutomationSettings
{
    public bool HoldToDictate { get; set; } = true;
    // DictateToggle stores the dictation chord for both hold and toggle modes.
    public Dictionary<PlatformCommand, Shortcut> Hotkeys { get; set; } = new()
    {
        [PlatformCommand.DictateToggle] = new(ShortcutModifiers.Control | ShortcutModifiers.Shift, 0x20)
    };
    public List<CallRule> Calls { get; set; } = [];
    public List<ScheduleRule> Schedules { get; set; } = [];
    public bool LaunchAtLogin { get; set; }
    public bool RegisterProtocol { get; set; }

    public AutomationSettings DeepCopy() => this with
    {
        Hotkeys = new(Hotkeys),
        Calls = Calls.Select(x => x with { Profile = x.Profile.DeepCopy() }).ToList(),
        Schedules = Schedules.Select(x => x with { Profile = x.Profile.DeepCopy() }).ToList()
    };
}

public interface IAutomationHost
{
    AutomationSettings Automation { get; }
    IReadOnlyList<RecorderProfile> Profiles { get; }
    AudioDevices Devices { get; }
    IReadOnlyList<string> SaveAutomation(AutomationSettings settings);
}

// An opaque, short-lived handle. Never persist it in preferences or history.
public sealed class WindowTarget
{
    internal WindowTarget(FocusIdentity identity, Task<string?> element)
    {
        Identity = identity;
        Element = element;
    }

    private string? reason;
    private long observed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal string? Reason => Volatile.Read(ref reason);

    // One irreversible decision. A late focus change, cancel, or another
    // completion racing this request cannot be followed by a second send.
    internal string? Claim() => Interlocked.CompareExchange(ref reason,
        "Вставка уже выполнялась. Проверь текст в приложении.", null);
    internal void Revoke(string message) => Interlocked.CompareExchange(ref reason, message, null);
    internal void Observe(FocusIdentity? current, long now)
    {
        if (now - Interlocked.Exchange(ref observed, now) >= 15_000)
            Revoke("Диктовка прервалась. Скопируй текст из истории.");
        else if (current is { } focus && focus.ClipboardVersion != Identity.ClipboardVersion)
            Revoke("Буфер обмена изменился. Текст можно скопировать из истории.");
        else if (current != Identity)
            Revoke("Фокус изменился. Текст можно скопировать из истории.");
    }
    internal FocusIdentity Identity { get; }
    internal Task<string?> Element { get; }
}
