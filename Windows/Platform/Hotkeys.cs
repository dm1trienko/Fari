using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Fari;

public static class ShortcutCatalog
{
    public static readonly Dictionary<PlatformCommand, string> Names = new()
    {
        [PlatformCommand.DictateToggle] = "Диктовка",
        [PlatformCommand.RecordToggle] = "Начать или завершить запись",
        [PlatformCommand.Pause] = "Пауза или продолжение",
        [PlatformCommand.Bookmark] = "Добавить закладку",
        [PlatformCommand.MuteMic] = "Включить или выключить микрофон",
        [PlatformCommand.Buffer] = "Включить или выключить буфер",
        [PlatformCommand.SaveBuffer] = "Сохранить из буфера",
        [PlatformCommand.Stop] = "Остановить запись"
    };

    public static readonly ShortcutModifiers[] Modifiers =
    [
        ShortcutModifiers.Control | ShortcutModifiers.Shift, ShortcutModifiers.Control | ShortcutModifiers.Alt,
        ShortcutModifiers.Alt | ShortcutModifiers.Shift,
        ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Shift,
        ShortcutModifiers.Control, ShortcutModifiers.Alt
    ];

    // F12 is reserved for the debugger. No Win key or bare letters.
    public static readonly int[] Keys = [0x20, .. Enumerable.Range('A', 26), .. Enumerable.Range('0', 10),
        .. Enumerable.Range(0x70, 11), .. Enumerable.Range(0x7C, 12)];

    public static string Key(int vk) => vk switch
    {
        0x20 => "Space", >= 0x70 and <= 0x87 => $"F{vk - 0x6F}", _ => ((char)vk).ToString()
    };

    public static string ModifierLabel(ShortcutModifiers modifiers) => string.Join("+",
        new[] { ShortcutModifiers.Control, ShortcutModifiers.Alt, ShortcutModifiers.Shift }
            .Where(x => modifiers.HasFlag(x)).Select(x => x == ShortcutModifiers.Control ? "Ctrl" : x.ToString()));

    public static string Format(Shortcut key) => $"{ModifierLabel(key.Modifiers)}+{Key(key.VirtualKey)}";

    public static string? Error(PlatformCommand command, Shortcut? key)
    {
        if (!Names.TryGetValue(command, out var label)) return "Неизвестная команда для сочетания клавиш.";
        if (key == null || !Modifiers.Contains(key.Modifiers) || !Keys.Contains(key.VirtualKey))
            return $"«{label}» требует Ctrl или Alt и клавишу из списка.";
        // Avoid stealing copy/paste, switching apps or closing a window.
        if (key.Modifiers == ShortcutModifiers.Control && key.VirtualKey is 'C' or 'X' or 'V' or 'Z' or 'A'
            || key.Modifiers == ShortcutModifiers.Alt && key.VirtualKey is 0x20 or 0x73)
            return $"{key} используется для работы с текстом или окнами. Выбери другое сочетание.";
        return null;
    }

    public static IReadOnlyList<string> Validate(IReadOnlyDictionary<PlatformCommand, Shortcut> hotkeys)
    {
        var seen = new HashSet<Shortcut>();
        var errors = new List<string>();
        foreach (var (command, key) in hotkeys)
        {
            if (Error(command, key) is { } problem) errors.Add(problem);
            else if (!seen.Add(key)) errors.Add($"Сочетание {key} назначено дважды.");
        }
        return errors;
    }
}

internal sealed class DictationGesture
{
    internal Shortcut? Held { get; private set; }

    internal PlatformCommand? Press(PlatformCommand command, Shortcut key, bool hold)
    {
        if (command != PlatformCommand.DictateToggle) return command;
        if (!hold) return PlatformCommand.DictateToggle;
        if (Held != null) return null;
        Held = key;
        return PlatformCommand.DictateStart;
    }

    internal PlatformCommand? Release()
    {
        if (Held == null) return null;
        Held = null;
        return PlatformCommand.DictateStop;
    }

    internal void Reset() => Held = null;
}

// Register replacements before releasing live chords. Windows can reject an
// individual key even if all shortcuts are valid within Fari.
internal sealed class RegisteredShortcuts
{
    internal Dictionary<int, (PlatformCommand Command, Shortcut Key)> Entries { get; private set; } = [];
    private int serial;
    private bool initialized;

    internal bool Replace(Dictionary<PlatformCommand, Shortcut> desired, Func<int, Shortcut, bool> register,
        Action<int> unregister, List<string> errors)
    {
        var next = new Dictionary<int, (PlatformCommand Command, Shortcut Key)>();
        foreach (var (command, key) in desired)
        {
            var id = Entries.FirstOrDefault(entry => entry.Value.Key == key).Key;
            if (id == 0)
            {
                do { serial = serial % 0x9FFF + 1; }
                while (Entries.ContainsKey(serial) || next.ContainsKey(serial));
                id = serial;
                if (!register(id, key))
                {
                    errors.Add($"Не удалось назначить {key} для «{ShortcutCatalog.Names[command]}». Возможно, сочетание занято.");
                    continue;
                }
            }
            next.Add(id, (command, key));
        }
        // On first launch register the available subset; preserve the saved
        // request for occupied keys so they can be retried on the next launch.
        if (errors.Count != 0 && initialized)
        {
            foreach (var id in next.Keys.Except(Entries.Keys)) unregister(id);
            return false;
        }
        foreach (var id in Entries.Keys.Except(next.Keys)) unregister(id);
        Entries = next;
        initialized = true;
        return true;
    }
}

// A message queue owns every registration. No keyboard hooks, raw input stream or
// text capture. While holding a chord only its own keys are checked for release.
internal sealed class GlobalHotkeys : IDisposable
{
    private const uint HotkeyMessage = 0x0312, NoRepeat = 0x4000, Wake = 0x8001;
    private const int CancelId = 0xA000, ModifiedCancelId = CancelId + 1;
    private readonly ConcurrentQueue<Action> work = new();
    private readonly RegisteredShortcuts live = new();
    private Dictionary<PlatformCommand, Shortcut>? accepted;
    private Dictionary<int, (PlatformCommand Command, Shortcut Key)> registered => live.Entries;
    private readonly TaskCompletionSource<uint> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DictationGesture gesture = new();
    private readonly Action<PlatformCommand> notify;
    private readonly Action<string> warning;
    private readonly Thread thread;
    private readonly uint threadId;
    private bool hold, active, cancel, modifiedCancel;
    private long? awaitingStart;
    private volatile bool done;

    internal GlobalHotkeys(Action<PlatformCommand> notify, Action<string> warning)
    {
        this.notify = notify;
        this.warning = warning;
        thread = new Thread(Pump) { IsBackground = true, Name = "Fari.Hotkeys" };
        thread.Start();
        threadId = ready.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
    }

    internal IReadOnlyList<string> Apply(AutomationSettings settings)
    {
        var keys = new Dictionary<PlatformCommand, Shortcut>(settings.Hotkeys);
        var mode = settings.HoldToDictate;
        var errors = ShortcutCatalog.Validate(keys).ToList();
        if (errors.Count > 0) return errors;
        (Dictionary<PlatformCommand, Shortcut> Keys, bool Hold)? rollback = null;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(() =>
        {
            try
            {
                if (accepted == null || hold != mode || registered.Count != keys.Count ||
                    registered.Values.Any(x => keys.GetValueOrDefault(x.Command) != x.Key))
                {
                    var changed = live.Replace(keys,
                        (id, key) => RegisterHotKey(0, id, (uint)key.Modifiers | NoRepeat, (uint)key.VirtualKey),
                        id => UnregisterHotKey(0, id), errors);
                    if (!changed)
                    {
                        rollback = (new(accepted!), hold);
                        return;
                    }
                    accepted = keys;
                    if (gesture.Held is { } chord && (mode != hold || keys.GetValueOrDefault(PlatformCommand.DictateToggle) != chord))
                    {
                        gesture.Reset();
                        notify(PlatformCommand.DictateCancel);
                    }
                    ClearCancel();
                    hold = mode;
                    if (active) RegisterCancel();
                }
            }
            finally { completed.TrySetResult(); }
        }) || !completed.Task.Wait(TimeSpan.FromSeconds(2)))
            return ["Служба сочетаний клавиш не отвечает."];
        if (rollback is { } original)
        {
            settings.Hotkeys = original.Keys;
            settings.HoldToDictate = original.Hold;
            errors[0] += " Прежние сочетания сохранены.";
        }
        return errors;
    }

    internal void SetActive(bool value) => Post(() =>
    {
        active = value;
        awaitingStart = null;
        if (!value) { gesture.Reset(); ClearCancel(); }
        else RegisterCancel();
    });

    private bool Post(Action action)
    {
        if (done || !thread.IsAlive) return false;
        work.Enqueue(action);
        return PostThreadMessageW(threadId, Wake, 0, 0);
    }

    private void Pump()
    {
        // Force creation of this thread's message queue before posting to it.
        PeekMessageW(out _, 0, 0, 0, 0);
        ready.TrySetResult(GetCurrentThreadId());
        try
        {
            while (!done)
            {
                while (work.TryDequeue(out var action)) action();
                while (PeekMessageW(out var message, 0, 0, 0, 1))
                {
                    if (message.Id == Wake) { while (work.TryDequeue(out var action)) action(); }
                    if (message.Id == HotkeyMessage) Press((int)message.WParam);
                }
                if (gesture.Held is { } chord && !StillHeld(chord) && gesture.Release() is { } stop)
                    notify(stop);
                if (done) break;
                // An ignored start (busy host, modal dialog) must never leave a
                // system-wide Escape registration behind.
                uint wait = gesture.Held == null ? uint.MaxValue : 20;
                if (awaitingStart is { } deadline)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0) ClearCancel();
                    else wait = Math.Min(wait, (uint)remaining);
                }
                // QS_ALLINPUT | MWMO_INPUTAVAILABLE. Idle threads block indefinitely.
                var result = MsgWaitForMultipleObjectsEx(0, 0, wait, 0x4FF, 4);
                if (result == uint.MaxValue) { warning("Не удалось дождаться команды клавиатуры."); break; }
            }
        }
        finally { ClearKeys(); }
    }

    private static bool StillHeld(Shortcut key)
    {
        static bool Down(int vk) => GetAsyncKeyState(vk) < 0;
        var mods = key.Modifiers;
        return Down(key.VirtualKey)
            && (!mods.HasFlag(ShortcutModifiers.Control) || Down(0x11))
            && (!mods.HasFlag(ShortcutModifiers.Shift) || Down(0x10))
            && (!mods.HasFlag(ShortcutModifiers.Alt) || Down(0x12));
    }

    private void Press(int id)
    {
        if ((id == CancelId && cancel) || (id == ModifiedCancelId && modifiedCancel))
        {
            gesture.Reset();
            ClearCancel();
            notify(PlatformCommand.DictateCancel);
            return;
        }
        if (!registered.TryGetValue(id, out var entry)) return;
        if (gesture.Press(entry.Command, entry.Key, hold) is not { } command) return;
        if (command is PlatformCommand.DictateStart or PlatformCommand.DictateToggle)
        {
            if (!active) awaitingStart = Environment.TickCount64 + 3000;
            RegisterCancel();
        }
        notify(command);
    }

    private void RegisterCancel()
    {
        if (cancel) return;
        cancel = RegisterHotKey(0, CancelId, NoRepeat, 0x1B);
        if (!cancel) warning("Esc занят. Диктовку можно отменить в панели Fari.");
        var chord = registered.Values.FirstOrDefault(x => x.Command == PlatformCommand.DictateToggle).Key;
        if (chord != null && !modifiedCancel)
            modifiedCancel = RegisterHotKey(0, ModifiedCancelId, (uint)chord.Modifiers | NoRepeat, 0x1B);
    }

    private void ClearCancel()
    {
        if (cancel) UnregisterHotKey(0, CancelId);
        if (modifiedCancel) UnregisterHotKey(0, ModifiedCancelId);
        cancel = modifiedCancel = false;
        awaitingStart = null;
    }

    private void ClearKeys()
    {
        ClearCancel();
        foreach (var id in registered.Keys) UnregisterHotKey(0, id);
        registered.Clear();
    }

    public void Dispose()
    {
        if (done) return;
        done = true;
        PostThreadMessageW(threadId, Wake, 0, 0);
        if (Thread.CurrentThread != thread) thread.Join(TimeSpan.FromSeconds(2));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint thread, uint msg, nuint w, nint l);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message msg, nint hwnd, uint first, uint last, uint flags);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint n, nint handles, uint timeout, uint mask, uint flags);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
}
