namespace Fari;

// Apply, Tick and all callbacks run on the host's UI thread. The event pump
// dispatches hotkey events in order, even when a short press ends immediately.
public sealed class WindowsPlatform : IDisposable
{
    private readonly GlobalHotkeys? keys;
    private readonly ITextTarget? target;
    private readonly AutomationEngine engine = new();
    private bool disposed, configured;
    private WindowTarget? currentTarget;
    private Timer? monitor;
    private long lastTick;
    private bool active;

    public event Action<PlatformCommand>? Command;
    public event Action<CallRule, AudioApplication>? CallStarted;
    public event Action<string>? CallEnded;
    public event Action<ScheduleRule>? Scheduled;
    public event Action? RulesChanged;
    public event Action<string>? Warning;

    public WindowsPlatform(Action<Action> dispatch)
    {
        if (OperatingSystem.IsWindows())
        {
            target = new WindowsTextTarget();
            keys = new GlobalHotkeys(
                command =>
                {
                    if (command is PlatformCommand.DictateCancel or PlatformCommand.Stop) CancelInsertion();
                    dispatch(() => { if (!disposed) Command?.Invoke(command); });
                },
                warning => dispatch(() => { if (!disposed) Warning?.Invoke(warning); }));
        }
        engine.Started += (rule, app) => CallStarted?.Invoke(rule, app);
        engine.Ended += uid => CallEnded?.Invoke(uid);
        engine.Scheduled += rule => Scheduled?.Invoke(rule);
        engine.Changed += () => RulesChanged?.Invoke();
        engine.Warning += warning => Warning?.Invoke(warning);
    }

    public IReadOnlyList<string> Apply(AutomationSettings settings)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        engine.Apply(settings, DateTimeOffset.Now);
        var problems = (keys?.Apply(settings) ?? ShortcutCatalog.Validate(settings.Hotkeys)).ToList();
        if (!configured && OperatingSystem.IsWindows() && (settings.LaunchAtLogin || settings.RegisterProtocol))
        {
            var before = (settings.LaunchAtLogin, settings.RegisterProtocol);
            problems.AddRange(UserRegistration.Refresh(settings, Environment.ProcessPath, new UserRegistry(), MissingLocalExecutable));
            if (before != (settings.LaunchAtLogin, settings.RegisterProtocol)) RulesChanged?.Invoke();
        }
        configured = true;
        return problems;
    }

    // File.Exists also returns false for denied access and disconnected
    // volumes. Only a definite absence on an accessible fixed drive permits
    // automatic relocation. Do not follow junctions or probe network paths.
    internal static bool MissingLocalExecutable(string path)
    {
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(3).ContainsAny(':', '/') || !string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase))
            return false;
        var drive = new DriveInfo(path[..3]);
        if (drive.DriveType != DriveType.Fixed || !drive.IsReady) return false;
        string current = path[..3];
        foreach (var part in path[3..].Split('\\'))
        {
            current = Path.Combine(current, part);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return drive.IsReady;
            }
        }
        return false;
    }

    public void Tick(AudioDevices devices)
    {
        if (disposed) return;
        long tick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool interrupted = lastTick != 0 && tick - lastTick >= 30_000;
        lastTick = tick;
        if (interrupted && active)
        {
            CancelInsertion();
            Command?.Invoke(PlatformCommand.DictateCancel);
        }
        engine.Tick(devices, DateTimeOffset.Now, AudioClock.Now, TimeZoneInfo.Local);
    }

    public void SetDictationActive(bool active)
    {
        this.active = active;
        if (active) lastTick = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        else CancelInsertion();
        keys?.SetActive(active);
    }

    public void CancelInsertion()
    {
        Interlocked.Exchange(ref currentTarget, null)?.Revoke("Вставка отменена.");
        Interlocked.Exchange(ref monitor, null)?.Dispose();
    }

    public WindowTarget? CaptureTarget()
    {
        CancelInsertion();
        if (target == null || disposed || TextInsertion.Capture(target) is not { } window) return null;
        currentTarget = window;
        // Only while the user is dictating: catch a switch away and back even
        // if the original HWND happens to be foreground again at completion.
        // Observe identifiers and a sequence number, never clipboard data or keystrokes.
        monitor = new Timer(_ =>
        {
            if (window.Reason == null) window.Observe(target.Current(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }, null, 150, 150);
        return window;
    }

    public Task<string?> TryInsertAsync(WindowTarget? windowTarget, string text, CancellationToken ct = default)
        => target == null || disposed ? Task.FromResult<string?>("Скопируй текст из истории.")
            : TextInsertion.InsertAsync(target, windowTarget, text, ct);

    public static IReadOnlyList<string> ApplyRegistration(AutomationSettings previous, AutomationSettings current)
        => UserRegistration.Apply(previous, current, Environment.ProcessPath, OperatingSystem.IsWindows() ? new UserRegistry() : null);

    public void Dispose()
    {
        disposed = true;
        CancelInsertion();
        keys?.Dispose();
    }
}
