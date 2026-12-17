using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;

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

[SupportedOSPlatform("windows")]
internal static class ProcessLoopback
{
    private const string VirtualEndpoint = @"VAD\Process_Loopback";

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string device, ref Guid iid, nint parameters,
        IActivateAudioInterfaceCompletionHandler completion, out IActivateAudioInterfaceAsyncOperation operation);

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
