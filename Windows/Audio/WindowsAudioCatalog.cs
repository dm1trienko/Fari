using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Fari;

[SupportedOSPlatform("windows")]
internal static class WindowsAudioCatalog
{
    internal static MMDevice Open(MMDeviceEnumerator enumerator, DataFlow flow, string? uid)
    {
        if (uid != null && string.IsNullOrWhiteSpace(uid))
            throw new InvalidOperationException("Не задан идентификатор аудиоустройства.");
        // A selected but unavailable endpoint is never replaced with the default.
        var device = uid == null ? enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia) : enumerator.GetDevice(uid);
        try
        {
            if (device.DataFlow != flow || device.State != DeviceState.Active ||
                (uid != null && !WindowsAudioPlatform.Uids.Equals(uid, device.ID)))
                throw new InvalidOperationException("Выбранное аудиоустройство недоступно.");
            return device;
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    internal static string? Default(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        try
        {
            using var device = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            return device.ID;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal static AudioEndpoint Endpoint(MMDevice endpoint, string? defaultUid = null)
    {
        string name = endpoint.FriendlyName;
        return new AudioEndpoint(endpoint.ID, name, WindowsAudioPlatform.Uids.Equals(defaultUid, endpoint.ID),
            AudioRoutes.Virtual(name) || AudioRoutes.Virtual(endpoint.DeviceFriendlyName ?? ""));
    }

    internal static AudioDevices Devices(CancellationToken ct)
    {
        var scan = Scan(ct);
        return new AudioDevices(scan.Inputs, scan.Outputs, scan.Apps.Select(a => a.App).ToArray(),
            WindowsAudioPlatform.ProcessLoopbackSupported);
    }

    internal static AppTarget Resolve(string uid, CancellationToken ct)
    {
        var targets = Scan(ct).Apps;
        return AppTargets.Resolve(targets, uid);
    }

    internal static bool HasRenderSession(int? rootPid, int? excludedPid, CancellationToken ct)
    {
        var apps = Scan(ct).Apps;
        return apps.Any(t => t.App.Pid != excludedPid && (rootPid is null || t.App.Pid == rootPid) && t.App.Rendering);
    }

    private static (List<AudioEndpoint> Inputs, List<AudioEndpoint> Outputs, List<AppTarget> Apps) Scan(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var devices = new MMDeviceEnumerator();
        List<AudioEndpoint> inputs = [], outputs = [];
        Dictionary<int, SessionUse> sessions = [];
        foreach (var flow in new[] { DataFlow.Capture, DataFlow.Render })
        {
            string? defaultUid = Default(devices, flow);
            var active = devices.EnumerateAudioEndPoints(flow, DeviceState.Active);
            for (int i = 0; i < active.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var device = active[i];
                    var endpoint = Endpoint(device, defaultUid);
                    (flow == DataFlow.Capture ? inputs : outputs).Add(endpoint);
                    // Query metadata only. Device.AudioClient is never opened for discovery.
                    var list = device.AudioSessionManager.Sessions;
                    for (int j = 0; j < list.Count; j++)
                    {
                        try
                        {
                            using var session = list[j];
                            if (session.State != AudioSessionState.AudioSessionStateActive || session.IsSystemSoundsSession)
                                continue;
                            uint pid = session.GetProcessID;
                            if (pid == 0 || pid > int.MaxValue || pid == Environment.ProcessId) continue;
                            var use = flow == DataFlow.Capture ? SessionUse.Capture : SessionUse.Render;
                            sessions[(int)pid] = sessions.GetValueOrDefault((int)pid) | use;
                        }
                        catch (Exception ex) when (Unavailable(ex)) { } // A session vanished during the snapshot.
                    }
                }
                catch (Exception ex) when (Unavailable(ex)) { } // USB removal can't hide the other devices.
            }
        }
        var nodes = WindowsProcessCatalog.Read(sessions.Keys, ct);
        return (inputs, outputs, AppTargets.Build(nodes, sessions, Environment.ProcessId));
    }

    // AudioSessionManager.RefreshSessions can return HRESULT_FROM_WIN32(ERROR_PATH_NOT_FOUND)
    // during plug/unplug. The CLR maps it to DirectoryNotFoundException, not COMException.
    // Keep an endpoint already added above, skip its stale sessions and continue the snapshot.
    // Do not suppress errors from opening a stream or fall back to another microphone.
    internal static bool Unavailable(Exception error) => error is COMException or InvalidCastException
        or InvalidComObjectException or UnauthorizedAccessException or NotSupportedException or ArgumentException
        || error.HResult is unchecked((int)0x80070003) or unchecked((int)0x80070002);
}

[Flags]
internal enum SessionUse { None = 0, Capture = 1, Render = 2 }

internal sealed record AppNode(int Pid, int Parent, long Birth, string Image, bool Visible)
{
    internal string Leaf => Image[(Image.LastIndexOf('\\') + 1)..];
    internal string Directory => Image[..(Image.LastIndexOf('\\') + 1)];
    internal string Uid => "exe:" + Image;
    internal string InstanceUid => $"{Uid}|{Pid}:{Birth:X}";
}

internal sealed record AppTarget(AppNode Node, AudioApplication App);

/// Audio sessions commonly belong to a renderer, browser or call helper.
/// Merge only verified parent chains, never unrelated processes with a similar name.
internal static class AppTargets
{
    private static readonly StringComparer Uids = WindowsAudioPlatform.Uids;
    private static readonly HashSet<string> Hosts = new(Uids)
    {
        "explorer.exe", "sihost.exe", "dwm.exe", "audiodg.exe", "svchost.exe", "RuntimeBroker.exe",
        "ApplicationFrameHost.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "SearchHost.exe"
    };

    internal static AppTarget Resolve(IEnumerable<AppTarget> targets, string uid)
    {
        var current = targets.Where(t => Uids.Equals(uid, t.App.Uid) || Uids.Equals(uid, t.Node.InstanceUid)).ToList();
        if (current.Count == 1) return current[0];
        if (targets.Count(t => Uids.Equals(uid, t.Node.Uid)) > 1)
            throw new InvalidOperationException("Запущено несколько отдельных экземпляров приложения. Выбери нужный в микшере.");
        throw new InvalidOperationException("Выбранное приложение недоступно. Запусти его и проверь источник.");
    }

    internal static List<AppTarget> Build(IReadOnlyDictionary<int, AppNode> nodes,
        IReadOnlyDictionary<int, SessionUse> sessions, int self)
    {
        var owners = new Dictionary<int, SessionUse>();
        foreach (var origin in nodes.Values)
        {
            if ((!origin.Visible && !sessions.ContainsKey(origin.Pid)) || origin.Pid == self || Hosts.Contains(origin.Leaf))
                continue;
            var owner = origin;
            var current = origin;
            bool own = false;
            for (int depth = 0; depth < 24 && nodes.TryGetValue(current.Parent, out var parent); depth++)
            {
                // A PID may have been reused after the original parent exited.
                if (parent.Birth > current.Birth || parent.Pid == current.Pid || Hosts.Contains(parent.Leaf)) break;
                if (parent.Pid == self) { own = true; break; }
                bool isRenderer = Uids.Equals(current.Leaf, "msedgewebview2.exe");
                bool related = Uids.Equals(parent.Image, current.Image) || (!current.Visible &&
                    (isRenderer || Uids.Equals(parent.Directory, current.Directory) ||
                     current.Image.StartsWith(parent.Directory, StringComparison.OrdinalIgnoreCase)));
                if (!related) break;
                owner = parent;
                current = parent;
            }
            if (own) continue;
            sessions.TryGetValue(origin.Pid, out var use);
            owners[owner.Pid] = owners.GetValueOrDefault(owner.Pid) | use;
        }

        var counts = owners.Keys.GroupBy(pid => nodes[pid].Uid, Uids)
            .ToDictionary(g => g.Key, g => g.Count(), Uids);
        var results = new List<AppTarget>();
        foreach (var (pid, use) in owners)
        {
            var root = nodes[pid];
            // A stable image path survives a relaunch. Separate roots sharing
            // that path require an explicit, creation-time-pinned selection.
            bool distinct = counts[root.Uid] > 1;
            var label = root.Leaf.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? root.Leaf[..^4] : root.Leaf;
            if (distinct) label += $" · PID {pid}";
            var app = new AudioApplication(distinct ? root.InstanceUid : root.Uid, label, pid,
                use.HasFlag(SessionUse.Capture), use.HasFlag(SessionUse.Render));
            results.Add(new AppTarget(root, app));
        }
        return results.OrderByDescending(a => a.App.Capturing && a.App.Rendering)
            .ThenByDescending(a => a.App.Rendering).ThenBy(a => a.App.Name, Uids).ToList();
    }
}
