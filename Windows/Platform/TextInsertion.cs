using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Fari;

internal readonly record struct FocusIdentity(nint Window, nint Control, uint Process, uint Thread, uint ClipboardVersion);

internal interface ITextTarget
{
    FocusIdentity? Current();
    Task<string?> ElementAsync(FocusIdentity identity);
    bool ModifiersDown();
    uint Send(UnicodeInput[] events);
}

internal static class TextInsertion
{
    private const string Changed = "Фокус изменился. Текст можно скопировать из истории.";
    private const string Unavailable = "Нет доступного поля для ввода. Текст можно скопировать из истории.";

    internal static WindowTarget? Capture(ITextTarget target)
    {
        if (target.Current() is not { } identity) return null;
        return new WindowTarget(identity, target.ElementAsync(identity));
    }

    internal static async Task<string?> InsertAsync(ITextTarget target, WindowTarget? window, string text, CancellationToken ct)
    {
        if (window == null) return Unavailable;
        // Never translate tab, line breaks or control codes to keystrokes, and
        // never split a paste between multiple potentially different windows.
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4096 || text.Any(char.IsControl) ||
            text.EnumerateRunes().Any(r => r == Rune.ReplacementChar))
            return "Для этого текста выбери «Скопировать» в истории.";
        ct.ThrowIfCancellationRequested();
        try
        {
            if (window.Reason is { } revoked) return revoked;
            var original = await window.Element.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (original == null) return Unavailable;
            for (int retry = 0; target.ModifiersDown() && retry < 25; ++retry)
                await Task.Delay(20, ct).ConfigureAwait(false);
            if (CheckTarget(target, window) is { } problem) return problem;
            var focused = await target.ElementAsync(window.Identity).WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (focused != original) { window.Revoke(Changed); return Changed; }

            var input = new UnicodeInput[2 * text.Length];
            for (int i = 0; i < text.Length; ++i)
            {
                input[2 * i] = new(text[i], false);
                input[2 * i + 1] = new(text[i], true);
            }
            ct.ThrowIfCancellationRequested();
            if (target.ModifiersDown()) return "Клавиши еще нажаты. Текст можно скопировать из истории.";
            if (CheckTarget(target, window) is { } finalProblem) return finalProblem;
            ct.ThrowIfCancellationRequested();
            if (window.Claim() is { } declined) return declined;
            var sent = target.Send(input);
            if (sent == input.Length) return null;
            return sent == 0 ? "Windows отклонила ввод. Текст можно скопировать из истории."
                : "Возможна частичная вставка. Проверь текст перед ручным копированием.";
        }
        catch (Exception ex) when (ex is TimeoutException or COMException or InvalidComObjectException or
            InvalidCastException or UnauthorizedAccessException or NotSupportedException)
        { return Unavailable; }
    }

    private static string? CheckTarget(ITextTarget target, WindowTarget window)
    {
        window.Observe(target.Current(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return window.Reason;
    }
}

// INPUT contains a union, whose size is determined by MOUSEINPUT (32 bytes on
// x64/arm64). Use the native pointer size so the keyboard records have the right stride.
[StructLayout(LayoutKind.Sequential)]
internal struct UnicodeInput
{
    public uint Type;
    public InputData Data;

    public UnicodeInput(char unit, bool up)
    {
        Type = 1; // INPUT_KEYBOARD
        Data = new() { Key = new() { ScanCode = unit, Flags = up ? 6u : 4u } };
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputData
    {
        [FieldOffset(0)] public Keyboard Key;
        [FieldOffset(0)] public Mouse Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Keyboard
    {
        public ushort VirtualKey, ScanCode;
        public uint Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Mouse
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint Extra;
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsTextTarget : ITextTarget
{
    public FocusIdentity? Current()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0) return null;
        var thread = GetWindowThreadProcessId(hwnd, out var process);
        if (thread == 0 || process == Environment.ProcessId) return null;
        var info = new GuiInfo { Size = (uint)Marshal.SizeOf<GuiInfo>() };
        if (!GetGUIThreadInfo(thread, ref info) || info.Active != hwnd || info.Focus == 0 ||
            info.MenuOwner != 0 || info.MoveSize != 0 || (info.Flags & 0x1E) != 0) return null;
        // Sequence number only. Never read or replace the user's clipboard contents.
        return new(hwnd, info.Focus, process, thread, GetClipboardSequenceNumber());
    }

    public bool ModifiersDown() => GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0 ||
        GetAsyncKeyState(0x12) < 0 || GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0;

    public uint Send(UnicodeInput[] events) => SendInput((uint)events.Length, events, Marshal.SizeOf<UnicodeInput>());

    // UI Automation must run off the app's UI thread. A blocked provider is never
    // allowed to send input on its own when a timed-out request finally returns.
    public Task<string?> ElementAsync(FocusIdentity identity) => Task.Run<string?>(() =>
    {
        if (Current() != identity) return null;
        IAutomation? automation = null;
        IElement? element = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"), true)!;
            automation = (IAutomation)Activator.CreateInstance(type)!;
            element = automation.GetFocusedElement();
            // Request only status and identity, never the existing text, name or selection.
            const int controlType = 30003, hasFocus = 30008, enabled = 30010, password = 30019, readOnly = 30046;
            const int edit = 50004, document = 50030;
            if (element == null || element.Property(controlType) is not (edit or document) || element.Property(enabled) is not true ||
                element.Property(hasFocus) is not true || element.PropertyEx(password, true) is not false ||
                element.Property(readOnly) is true) return null;
            var id = element.GetRuntimeId();
            return id is { Length: > 0 } && Current() == identity ? string.Join(".", id) : null;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or TypeLoadException or
            InvalidOperationException or UnauthorizedAccessException or System.Reflection.TargetInvocationException)
        { return null; }
        finally
        {
            if (element != null) Marshal.ReleaseComObject(element);
            if (automation != null) Marshal.ReleaseComObject(automation);
        }
    });

    // Prefix of the Windows SDK's IUIAutomation and IUIAutomationElement COM vtables.
    // The unused slots preserve ABI order, and are deliberately never invoked.
    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAutomation
    {
        void CompareElements();
        void CompareRuntimeIds();
        void GetRootElement();
        void ElementFromHandle();
        void ElementFromPoint();
        [return: MarshalAs(UnmanagedType.Interface)] IElement GetFocusedElement();
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IElement
    {
        void SetFocus();
        [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] GetRuntimeId();
        void FindFirst();
        void FindAll();
        void FindFirstBuildCache();
        void FindAllBuildCache();
        void BuildUpdatedCache();
        [return: MarshalAs(UnmanagedType.Struct)] object Property(int id);
        [return: MarshalAs(UnmanagedType.Struct)] object PropertyEx(int id, [MarshalAs(UnmanagedType.Bool)] bool ignoreDefault);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, [In] UnicodeInput[] input, int size);
}
