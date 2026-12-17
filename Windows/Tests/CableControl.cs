using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Fari.Tests;

public static partial class RecordingTests
{
    // The test VM installs only the signed driver, without the interactive
    // installer. Use the vendor's "Enable Loopback Streaming" option (VB-CABLE
    // manual pp. 11–13) on this disposable cable. No other menu item, volume
    // setting, Windows default, unrelated window or physical device is used.
    internal static async Task ConfigureCable()
    {
        CheckHost();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        await CheckCable(new WindowsAudioPlatform());
        var path = Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!,
            "fari-audio-test", "cable", "VBCABLE_ControlPanel.exe");
        Check(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) ==
            "057d0965a633924acbb6bf6f74f3920e7abc65920f56976bb1d8d1e9fb8c43a1", "unexpected VB-CABLE panel");
        using var panel = Process.Start(new ProcessStartInfo(path)
            { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! })!;
        try
        {
            panel.WaitForInputIdle(8000);
            await Task.Delay(900);
            for (int attempt = 0; attempt < 50 && !panel.HasExited; attempt++)
            {
                panel.Refresh();
                nint window = panel.MainWindowHandle;
                nint menu = window == 0 ? 0 : GetMenu(window);
                if (menu != 0)
                {
                    var options = GetSubMenu(menu, 0);
                    if (options != 0)
                    {
                        SetStreaming(panel, window, options);
                        return;
                    }
                }
                await Task.Delay(100);
            }
            throw new InvalidOperationException("VB-CABLE options were not available.");
        }
        finally
        {
            if (!panel.HasExited)
            {
                panel.CloseMainWindow();
                if (!panel.WaitForExit(3000))
                    Console.WriteLine("VB-CABLE settings window is still active on the test VM");
            }
        }
    }

    private static void SetStreaming(Process panel, nint window, nint options)
    {
        const uint ByPosition = 0x400, Checked = 8, Disabled = 3;
        const uint InitPopup = 0x117, Command = 0x111;
        void Select(uint message, nint item)
        {
            panel.Refresh();
            Check(!panel.HasExited && panel.MainWindowHandle == window &&
                  GetSubMenu(GetMenu(window), 0) == options, "cable panel changed");
            if (SendMessageTimeoutW(window, message, item, 0, 2, 2500, out _) != 0) return;
            Check(message == Command, "cable options timed out");
            AcknowledgeLoopbackNotice(panel, window);
        }
        Select(InitPopup, options);
        for (int i = 0; i < GetMenuItemCount(options); i++)
        {
            var label = new StringBuilder(160);
            GetMenuStringW(options, (uint)i, label, label.Capacity, ByPosition);
            if (!label.ToString().Replace("&", "").Trim().Equals("Enable Loopback Streaming",
                StringComparison.OrdinalIgnoreCase)) continue;
            uint id = GetMenuItemID(options, i);
            Check(id is > 0 and <= 65535, "invalid streaming option");
            bool Enabled()
            {
                uint state = GetMenuState(options, id, 0);
                Check((state & Disabled) == 0, "loopback option not selectable");
                return (state & Checked) != 0;
            }
            Console.WriteLine($"VB-CABLE loopback at startup={Enabled()}");
            if (!Enabled())
            {
                Select(Command, (nint)id);
                Select(InitPopup, options);
                Check(Enabled(), "VB-CABLE loopback did not turn on");
            }
            Console.WriteLine("VB-CABLE loopback streaming enabled");
            return;
        }
        throw new InvalidOperationException("VB-CABLE loopback option missing");
    }

    // The control panel can block the menu action on a modal notification.
    // Only acknowledge the specific cable's loopback notice. Never agree to
    // a system restart, license terms or an unrelated change.
    private static void AcknowledgeLoopbackNotice(Process panel, nint owner)
    {
        nint popup = GetLastActivePopup(owner);
        Check(popup != 0 && popup != owner && GetWindowThreadProcessId(popup, out uint pid) != 0 &&
            pid == panel.Id, "no VB-CABLE notice");
        var text = new StringBuilder(800);
        var lines = new List<string>();
        EnumChildWindows(popup, (child, _) =>
        {
            GetClassNameW(child, text, text.Capacity);
            if (text.ToString() == "Static")
            {
                GetDlgItemTextW(popup, GetDlgCtrlID(child), text, text.Capacity);
                if (text.Length != 0) lines.Add(text.ToString().Trim());
            }
            return true;
        }, 0);
        string info = string.Join(" ", lines).ReplaceLineEndings(" ");
        Console.WriteLine($"VB-CABLE notification: {info}");
        Check(info.Contains("loopback", StringComparison.OrdinalIgnoreCase), "unrecognized VB-CABLE message");
        const int Ok = 1, Cancel = 2, Yes = 6, No = 7;
        nint confirm = GetDlgItem(popup, Ok);
        if (confirm == 0 && info.Contains("enable", StringComparison.OrdinalIgnoreCase) &&
            !new[] { "reboot", "restart", "disable", "license", "reset" }
                .Any(w => info.Contains(w, StringComparison.OrdinalIgnoreCase)))
            confirm = GetDlgItem(popup, Yes);
        else
            Check(GetDlgItem(popup, Cancel) == 0 && GetDlgItem(popup, No) == 0, "ambiguous VB-CABLE notice");
        Check(confirm != 0 && SendMessageTimeoutW(confirm, 0x00F5, 0, 0, 2, 2500, out _) != 0,
            "VB-CABLE notification was not acknowledged");
        panel.WaitForInputIdle(3000);
    }

    private delegate bool VisitChild(nint child, nint unused);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint window, VisitChild visit, nint data);
    [DllImport("user32.dll")] private static extern nint GetLastActivePopup(nint owner);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern nint GetDlgItem(nint window, int id);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(nint child);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint window, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetDlgItemTextW(nint window, int id, StringBuilder name, int length);

    [DllImport("user32.dll")] private static extern nint GetMenu(nint window);
    [DllImport("user32.dll")] private static extern nint GetSubMenu(nint menu, int index);
    [DllImport("user32.dll")] private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")] private static extern uint GetMenuItemID(nint menu, int index);
    [DllImport("user32.dll")] private static extern uint GetMenuState(nint menu, uint id, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetMenuStringW(nint menu, uint item, StringBuilder text, int limit, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nint item, nint parameter,
        uint flags, uint timeout, out nuint result);
}
