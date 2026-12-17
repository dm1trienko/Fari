using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("Fari.Tests")]

namespace Fari;

/// One independent WASAPI stream per source. Never change system defaults or mute other apps.
public sealed class WindowsAudioPlatform : IAudioPlatform
{
    internal static readonly StringComparer Uids = StringComparer.OrdinalIgnoreCase;
    private static readonly ProcessLoopbackAvailability Availability = OperatingSystem.IsWindowsVersionAtLeast(10)
        ? new(Environment.OSVersion.Version.Build, Fari.ProcessLoopback.Probe)
        : new(0, _ => { });
    private readonly bool disableProcessLoopback;

    // On Windows 10 builds below the documented API floor, this is true
    // only after successful async discovery. A synchronous read never probes.
    public static bool ProcessLoopbackSupported => Availability.Confirmed;
    internal static bool RequiresProcessLoopbackProbe => Availability.RequiresProbe;
    internal static Task<bool> CheckProcessLoopbackAsync(CancellationToken ct = default) => Availability.GetAsync(ct);
    internal bool ProcessLoopback => !disableProcessLoopback && ProcessLoopbackSupported;
    internal bool LoopbackEvents { get; }

    public WindowsAudioPlatform() : this(disableProcessLoopback: false) { }

    // Let integration tests exercise older Windows paths on a newer host.
    // Never enable an API that the OS itself does not support.
    internal WindowsAudioPlatform(bool disableProcessLoopback, bool disableLoopbackEvents = false)
    {
        this.disableProcessLoopback = disableProcessLoopback;
        LoopbackEvents = !disableLoopbackEvents && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063);
    }

    public static RecorderProfile Normalize(RecorderProfile profile)
    {
        var copy = profile.DeepCopy();
        // Muting one application must not reintroduce it through the system track.
        string[] apps = copy.Sources.Where(s => s.Kind == RecorderSourceKind.Application)
            .Select(s => s.Uid ?? "").Distinct(Uids).OrderBy(s => s, Uids).ToArray();
        foreach (var source in copy.Sources)
            source.ExcludeIds = source.Kind == RecorderSourceKind.System ? [.. apps] : [];
        return copy;
    }

    public static string? RouteProblem(IEnumerable<RecorderSource> sources, AudioDevices devices)
    {
        var all = sources.ToArray();
        if (RouteProblem(all, devices.ProcessLoopback) is { } problem) return problem;
        var active = all.Where(Connected).ToArray();
        var outputs = active.SelectMany(s => s.OutputUids).Distinct(Uids)
            .Select(uid => Find(devices.Outputs, uid, true)).OfType<AudioEndpoint>().ToArray();
        var inputs = new HashSet<string>(Uids);
        foreach (var mic in active.Where(s => s.Kind == RecorderSourceKind.Microphone))
        {
            var input = Find(devices.Inputs, mic.Uid, false);
            if (input is null) continue;
            if (!inputs.Add(input.Uid)) return "Этот микрофон уже подключен.";
            if (outputs.Any(output => AudioRoutes.Loop(input, output))) return AudioRoutes.Feedback;
        }
        return null;
    }

    private static AudioEndpoint? Find(IEnumerable<AudioEndpoint> values, string? uid, bool output) =>
        values.FirstOrDefault(e => uid == null || (output && uid.Length == 0) ? e.IsDefault : Uids.Equals(uid, e.Uid));

    private static bool Connected(RecorderSource s) => !s.Muted && (s.Record || s.OutputUids.Count > 0);

    public static string? RouteProblem(IEnumerable<RecorderSource> sources, bool processLoopback)
    {
        var all = sources.ToArray();
        var active = all.Where(Connected).ToArray();
        if (active.Any(s => s.Redirect)) return AudioRoutes.Redirect;
        var apps = all.Where(s => s.Kind == RecorderSourceKind.Application).ToArray();
        var system = active.FirstOrDefault(s => s.Kind == RecorderSourceKind.System);
        if (apps.Any(s => (system != null || Connected(s)) && string.IsNullOrWhiteSpace(s.Uid)))
            return AudioRoutes.SelectApp;
        if (!processLoopback && apps.Any(Connected)) return AudioRoutes.OldSystem;
        if (system == null) return null;
        if (active.Count(s => s.Kind == RecorderSourceKind.System) > 1)
            return "Для звука компьютера нужна только одна дорожка.";
        var exclusions = apps.Select(s => s.Uid!).Concat(system.ExcludeIds).Distinct(Uids).ToArray();
        if (exclusions.Any(string.IsNullOrWhiteSpace)) return AudioRoutes.SelectApp;
        if (exclusions.Length > 1) return AudioRoutes.Multiple;
        if (!processLoopback && exclusions.Length != 0) return AudioRoutes.OldSystem;
        if ((!processLoopback || exclusions.Length != 0) && active.Any(s => s.OutputUids.Count > 0))
            return AudioRoutes.NoMonitoring;
        return null;
    }

    public async Task<AudioDevices> DevicesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bool processes = !disableProcessLoopback && await CheckProcessLoopbackAsync(ct).ConfigureAwait(false);
        return await Task.Run(() => OperatingSystem.IsWindows()
            ? WindowsAudioCatalog.Devices(processes, ct) : AudioDevices.Empty, ct).ConfigureAwait(false);
    }

    public async Task<IAsyncDisposable> StartInputAsync(RecorderSource source, Action<AudioPacket> receive,
        Action<string> failed, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Захват WASAPI работает только в Windows.");
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentNullException.ThrowIfNull(failed);
        var copy = source.DeepCopy();
        if (copy.Muted) throw new InvalidOperationException("Сначала включи источник.");
        if (copy.Redirect) throw new NotSupportedException(AudioRoutes.Redirect);
        bool processes = !disableProcessLoopback && copy.Kind != RecorderSourceKind.Microphone &&
            await CheckProcessLoopbackAsync(ct).ConfigureAwait(false);
        if (RouteProblem([copy with { Record = true }], processes) is { } problem)
            throw new NotSupportedException(problem);
        var plan = CapturePlan.For(copy, processes);
        return await WasapiInput.Start(plan, plan.Timing(LoopbackEvents), receive, failed, ct).ConfigureAwait(false);
    }

    public async Task<IAudioOutput> StartOutputAsync(string uid, Action<string> failed, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Вывод WASAPI работает только в Windows.");
        ArgumentNullException.ThrowIfNull(uid);
        ArgumentNullException.ThrowIfNull(failed);
        return await WasapiOutput.Start(uid, failed, ct).ConfigureAwait(false);
    }

    internal static string Describe(Exception error) => error.HResult switch
    {
        unchecked((int)0x80070005) => "Доступ к звуку запрещен. Проверь разрешения Windows для микрофона и классических приложений.",
        unchecked((int)0x88890004) or unchecked((int)0x88890026) or unchecked((int)0x80070490)
            or unchecked((int)0x80070003) or unchecked((int)0x80070002) =>
            "Аудиоустройство отключено или изменилось. Проверь подключение.",
        unchecked((int)0x8889000A) => "Устройство занято другим приложением в монопольном режиме.",
        unchecked((int)0x88890008) => "Аудиоустройство не принимает формат записи 48 кГц.",
        unchecked((int)0x88890010) => "Служба Windows Audio недоступна.",
        _ => error is COMException or InvalidCastException ? $"Ошибка WASAPI (0x{error.HResult:X8})." : error.Message
    };
}

/// Check the actual concurrent streams as well as saved profiles. Playback may
/// start from a different window or while the recording profile is changing.
internal static class AudioRoutes
{
    public const string SelectApp = "Выбери запущенное приложение для отдельной дорожки.";
    public const string OldSystem = "Windows не позволяет записать приложение отдельно. " +
        "Проверь обновления Windows или выбери «Звук компьютера» для записи общего звука.";
    public const string Multiple = "Windows может исключить из звука компьютера только одно приложение. Убери системную дорожку или оставь одно приложение.";
    public const string NoMonitoring = "Воспроизведение Fari попадет в системную дорожку. Отключи прослушивание и плеер или убери звук компьютера.";
    public const string Feedback = "Один виртуальный кабель нельзя одновременно использовать для входа и выхода.";
    public const string Redirect = "В Windows доступно копирование звука. Перенаправление с отключением исходного выхода не поддерживается.";

    public static bool Virtual(string name) =>
        Cable(name) != null || new[] { "VB-Audio", "VB Audio", "Voicemeeter", "Virtual Audio", "Virtual Cable",
                "Virtual Mic", "CABLE Input", "CABLE Output", "BlackHole", "Audio Repeater", "Dante Via" }
            .Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase));

    // Render and capture sides of a cable have different Windows endpoint IDs.
    // Unknown virtual pairs are treated conservatively. VB-Cables A/B/C/D are distinct.
    private static string? Cable(string name)
    {
        name = name.ToUpperInvariant();
        foreach (var suffix in new[] { "-A", "-B", "-C", "-D", "" })
            if (name.Contains($"CABLE{suffix} INPUT") || name.Contains($"CABLE{suffix} OUTPUT"))
                return "CABLE" + suffix;
        return null;
    }

    public static bool Loop(AudioEndpoint input, AudioEndpoint output)
    {
        if (WindowsAudioPlatform.Uids.Equals(input.Uid, output.Uid)) return true;
        if (!input.IsVirtual || !output.IsVirtual) return false;
        var left = Cable(input.Name);
        var right = Cable(output.Name);
        return left == null || right == null || left == right;
    }

    private static readonly Lock Gate = new();
    private static readonly HashSet<Lease> Live = [];
    internal sealed class Lease : IDisposable
    {
        internal AudioEndpoint? Input, Output;
        internal string? App, ExcludedApp;
        internal bool System, ForbidPlayback;

        public void Dispose() { lock (Gate) Live.Remove(this); }
    }

    public static Lease Reserve(Lease next)
    {
        lock (Gate)
        {
            foreach (var other in Live)
            {
                if (next.System && other.System) throw new InvalidOperationException("Звук компьютера уже записывается.");
                if ((next.ForbidPlayback && other.Output != null) || (other.ForbidPlayback && next.Output != null))
                    throw new InvalidOperationException(NoMonitoring);
                if ((next.System && other.App is { } oldApp && !WindowsAudioPlatform.Uids.Equals(next.ExcludedApp, oldApp)) ||
                    (other.System && next.App is { } app && !WindowsAudioPlatform.Uids.Equals(other.ExcludedApp, app)))
                    throw new InvalidOperationException("Сначала обнови исключения системной дорожки.");
                if ((next.Input != null && other.Output != null && Loop(next.Input, other.Output)) ||
                    (other.Input != null && next.Output != null && Loop(other.Input, next.Output)))
                    throw new InvalidOperationException(Feedback);
                if (next.Input is { } mic && other.Input is { } prior && WindowsAudioPlatform.Uids.Equals(mic.Uid, prior.Uid))
                    throw new InvalidOperationException("Этот микрофон уже подключен.");
            }
            Live.Add(next);
            return next;
        }
    }
}
