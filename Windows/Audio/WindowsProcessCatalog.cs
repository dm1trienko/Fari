using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Fari;

[SupportedOSPlatform("windows")]
internal static class WindowsProcessCatalog
{
    private const uint SnapshotProcesses = 2, QueryLimitedInformation = 0x1000, Synchronize = 0x100000;
    private const uint Timeout = 258;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Pid;
        public nuint Heap;
        public uint ModuleId, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }

    private delegate bool WindowVisitor(nint window, nint context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", ExactSpelling = true)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", ExactSpelling = true)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint rights, bool inherit, int pid);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool ProcessIdToSessionId(int pid, out uint session);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernelTime, out long userTime);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryImage(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumWindows(WindowVisitor visitor, nint context);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out int pid);

    internal static Dictionary<int, AppNode> Read(IEnumerable<int> sessionPids, CancellationToken ct)
    {
        var result = new Dictionary<int, AppNode>();
        if (!ProcessIdToSessionId(Environment.ProcessId, out uint currentSession)) return result;
        var windows = new HashSet<int>();
        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) && GetWindowThreadProcessId(window, out int pid) != 0 && pid > 0)
                windows.Add(pid);
            return true;
        }, 0);

        var parents = new Dictionary<int, int>();
        using var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), Name = "" };
        if (!snapshot.IsInvalid && Process32First(snapshot, ref entry))
        {
            do
            {
                parents[(int)entry.Pid] = (int)entry.Parent;
            } while (Process32Next(snapshot, ref entry));
        }

        // Inspect only the current session's visible apps, audio clients and
        // their ancestors. No command lines, titles, window contents or audio.
        var seen = new HashSet<int>();
        foreach (int candidate in windows.Concat(sessionPids))
        {
            ct.ThrowIfCancellationRequested();
            int pid = candidate;
            for (int level = 0; level < 24 && pid > 0 && seen.Add(pid); level++)
            {
                if (!ProcessIdToSessionId(pid, out uint session) || session != currentSession) break;
                using var process = OpenProcess(QueryLimitedInformation, false, pid);
                if (process.IsInvalid || !TryIdentify(process, out long birth, out string image)) break;
                int parent = parents.GetValueOrDefault(pid);
                result[pid] = new AppNode(pid, parent, birth, image, windows.Contains(pid));
                pid = parent;
            }
        }
        return result;
    }

    private static bool TryIdentify(SafeProcessHandle process, out long birth, out string image)
    {
        image = "";
        if (!GetProcessTimes(process, out birth, out _, out _, out _)) return false;
        int length = 1024;
        var path = new StringBuilder(length);
        if (!QueryImage(process, 0, path, ref length)) return false;
        image = path.ToString();
        return image.Length > 0;
    }

    internal static SafeProcessHandle Pin(AppNode target)
    {
        var handle = OpenProcess(QueryLimitedInformation | Synchronize, false, target.Pid);
        try
        {
            if (handle.IsInvalid || !TryIdentify(handle, out long birth, out string image) ||
                birth != target.Birth || !WindowsAudioPlatform.Uids.Equals(image, target.Image))
                throw new InvalidOperationException("Приложение сменило процесс. Подключи его заново.");
            VerifyAlive(handle);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static void VerifyAlive(SafeProcessHandle? process)
    {
        if (process != null && WaitForSingleObject(process, 0) != Timeout)
            throw new InvalidOperationException("Приложение закрылось. Ожидаю повторного запуска.");
    }
}
