using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Fari;

// Layout from audioclientactivationparams.h and PROPVARIANT's VT_BLOB member.
// In particular, the BLOB pointer is naturally aligned on 64-bit Windows.
[StructLayout(LayoutKind.Sequential)]
internal readonly struct ProcessAudioParams
{
    internal readonly uint ActivationType, TargetPid, LoopbackMode;
    internal ProcessAudioParams(int pid, bool exclude)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        ActivationType = 1; // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
        TargetPid = (uint)pid;
        LoopbackMode = exclude ? 1u : 0u;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct ProcessAudioVariant
{
    internal ushort Type, Reserved1, Reserved2, Reserved3;
    internal uint Length;
    internal nint Data;
}

[ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioAgileObject { }

// 20348 is the documented floor. Updated Windows 10 2004–22H2 systems may
// also provide the virtual interface. Share one discovery per process, never
// on a UI thread. Cancelling a device refresh must not cancel other waiters.
internal sealed class ProcessLoopbackAvailability(int build, Action<CancellationToken> activate,
    TimeSpan? timeout = null)
{
    internal static readonly TimeSpan ActivationLimit = TimeSpan.FromSeconds(10);
    private readonly Lazy<Task<bool>> probe = new(() => CheckAsync(activate, timeout ?? ActivationLimit));

    internal bool RequiresProbe => build is >= 19041 and < 20348;

    internal bool Confirmed => build >= 20348 ||
        (probe.IsValueCreated && probe.Value.IsCompletedSuccessfully && probe.Value.Result);

    internal Task<bool> GetAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!RequiresProbe) return Task.FromResult(build >= 20348);
        return probe.Value.WaitAsync(ct);
    }

    internal static async Task<bool> CheckAsync(Action<CancellationToken> activate, TimeSpan limit,
        Action<Exception>? reportFailure = null, Action? retrying = null, TimeSpan? firstWindow = null)
    {
        using var deadline = new CancellationTokenSource(limit);
        using var first = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var window = firstWindow ?? TimeSpan.FromSeconds(3);
        if (window < limit) first.CancelAfter(window);
        Exception? failure = await AttemptAsync(activate, first.Token).ConfigureAwait(false);
        // A cold x86 endpoint can leave the first COM call without a reply.
        // Only this self-probe (no Start or microphone) gets a fresh worker.
        // A returned HRESULT or explicit refusal is final. Both attempts
        // share the original deadline, and a late first result cannot win.
        if (failure is OperationCanceledException && first.IsCancellationRequested && !deadline.IsCancellationRequested)
        {
            retrying?.Invoke();
            failure = await AttemptAsync(activate, deadline.Token).ConfigureAwait(false);
        }
        if (deadline.IsCancellationRequested) failure = new TimeoutException();
        if (failure == null) return true;
        reportFailure?.Invoke(failure.GetBaseException());
        return false;
    }

    private static async Task<Exception?> AttemptAsync(Action<CancellationToken> activate, CancellationToken ct)
    {
        // Activation waits synchronously for a COM completion. Keep the pool
        // available for that completion and the deadline even on a cold VM.
        var worker = Task.Factory.StartNew<Exception?>(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                activate(ct);
                ct.ThrowIfCancellationRequested();
                return null;
            }
            catch (Exception error) { return error; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        // Bound discovery even if an OS call itself blocks. Late COM results
        // are still disposed by the worker and cannot enable a failed probe.
        try { return await worker.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException error) { return error; }
    }
}

[SupportedOSPlatform("windows")]
internal static class ProcessLoopback
{
    private const string VirtualEndpoint = @"VAD\Process_Loopback";

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string device, ref Guid iid, nint parameters,
        IActivateAudioInterfaceCompletionHandler completion, out IActivateAudioInterfaceAsyncOperation operation);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    internal static void Probe(CancellationToken ct) => Probe(ct, null);

    internal static void Probe(CancellationToken ct, Action<string>? stage)
    {
        ct.ThrowIfCancellationRequested();
        stage?.Invoke("mta");
        Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0)); // COINIT_MULTITHREADED
        try
        {
            // Bind the endpoint service on this MTA just as WasapiInput does.
            // A machine without a default endpoint can still isolate a process.
            using var devices = new MMDeviceEnumerator();
            ct.ThrowIfCancellationRequested();
            stage?.Invoke("activation");
            // Only our own process tree, with the same format as WasapiInput.
            // Never call Start, acquire a capture buffer or open a microphone.
            using var signal = new AutoResetEvent(false);
            using var client = Activate(Environment.ProcessId, exclude: false, ct);
            ct.ThrowIfCancellationRequested();
            stage?.Invoke("initialize");
            var flags = CapturePlan.For(RecorderSource.System, processLoopback: true).Timing(true).Flags;
            client.Initialize(AudioClientShareMode.Shared, flags, 0, 0, new WaveFormat(AudioClock.Rate, 16, 2), Guid.Empty);
            client.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle());
            stage?.Invoke("ready");
        }
        finally { CoUninitialize(); }
    }

    private sealed record Result(AudioClient? Client, Exception? Failure);

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAudioAgileObject
    {
        internal readonly TaskCompletionSource<Result> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                operation.GetActivateResult(out int hr, out object instance);
                Marshal.ThrowExceptionForHR(hr);
                if (instance is not IAudioClient audio)
                    throw new NotSupportedException("Windows не предоставила доступ к звуку приложения.");
                Ready.TrySetResult(new Result(new AudioClient(audio), null));
            }
            catch (Exception ex) { Ready.TrySetResult(new Result(null, ex)); }
        }
    }

    // Called on the input's MTA worker. Activation itself cannot be cancelled.
    // On timeout/cancel the completion still owns all arguments, and discards
    // a late client without starting it or falling back to system capture.
    internal static AudioClient Open(int pid, bool exclude, CancellationToken ct)
    {
        if (!WindowsAudioPlatform.ProcessLoopbackSupported) throw new PlatformNotSupportedException(AudioRoutes.OldSystem);
        return Activate(pid, exclude, ct);
    }

    private static AudioClient Activate(int pid, bool exclude, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var completion = new Completion();
        var iid = typeof(IAudioClient).GUID;
        var parameters = new ProcessAudioParams(pid, exclude);
        int size = Marshal.SizeOf<ProcessAudioParams>();
        nint data = 0, variant = 0;
        IActivateAudioInterfaceAsyncOperation? operation = null;
        bool deferred = false;
        void Release()
        {
            if (variant != 0) Marshal.FreeCoTaskMem(variant);
            if (data != 0) Marshal.FreeCoTaskMem(data);
            if (operation != null && Marshal.IsComObject(operation)) Marshal.ReleaseComObject(operation);
            GC.KeepAlive(completion);
        }
        try
        {
            data = Marshal.AllocCoTaskMem(size);
            Marshal.StructureToPtr(parameters, data, false);
            var blob = new ProcessAudioVariant { Type = (ushort)VarEnum.VT_BLOB, Length = (uint)size, Data = data };
            variant = Marshal.AllocCoTaskMem(Marshal.SizeOf<ProcessAudioVariant>());
            Marshal.StructureToPtr(blob, variant, false);
            int hr = ActivateAudioInterfaceAsync(VirtualEndpoint, ref iid, variant, completion, out operation);
            Marshal.ThrowExceptionForHR(hr);
            Result result;
            try
            {
                result = completion.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException)
            {
                deferred = true;
                _ = completion.Ready.Task.ContinueWith(t =>
                {
                    try { t.Result.Client?.Dispose(); } finally { Release(); }
                }, TaskScheduler.Default);
                if (error is TimeoutException) throw new TimeoutException("Windows не ответила на запрос звука приложения.");
                throw;
            }
            if (result.Failure != null)
                throw new InvalidOperationException("Не удалось открыть звук выбранного процесса. " +
                    WindowsAudioPlatform.Describe(result.Failure), result.Failure);
            return result.Client!;
        }
        finally { if (!deferred) Release(); }
    }
}
