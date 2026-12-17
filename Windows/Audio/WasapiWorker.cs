using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Fari;

/// Own a COM apartment and all WASAPI objects for the lifetime of a stream.
/// In particular, GetBuffer and ReleaseBuffer must always run on the same thread.
[SupportedOSPlatform("windows")]
internal abstract class WasapiWorker(Action<string> failed) : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int closing;
    protected bool IsOpen => !ended.Task.IsCompleted && Volatile.Read(ref closing) == 0;

    protected abstract void Run(CancellationToken ct);
    protected void Ready() => started.TrySetResult();

    protected async Task Begin(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var thread = new Thread(Entry) { IsBackground = true, Name = "Fari " + GetType().Name };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        try { await started.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void Entry()
    {
        Exception? error = null;
        try
        {
            Marshal.ThrowExceptionForHR(CoInitializeEx(0, 0));
            try { Run(stop.Token); }
            finally { CoUninitialize(); }
            if (!stop.IsCancellationRequested)
                error = new InvalidOperationException("Аудиопоток остановлен устройством.");
        }
        catch (Exception ex) { error = ex; }

        bool wasRunning = started.Task.IsCompletedSuccessfully;
        if (!wasRunning)
        {
            if (stop.IsCancellationRequested) started.TrySetCanceled(stop.Token);
            else if (error is not null)
                started.TrySetException(new InvalidOperationException(WindowsAudioPlatform.Describe(error), error));
            else started.TrySetException(new InvalidOperationException("Не удалось запустить звук."));
        }
        ended.TrySetResult();
        if (error != null && wasRunning && Volatile.Read(ref closing) == 0)
        {
            // A UI callback cannot be allowed to tear down a background thread.
            try { failed(WindowsAudioPlatform.Describe(error)); }
            catch (Exception) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        bool first = Interlocked.Exchange(ref closing, 1) == 0;
        if (first) stop.Cancel();
        await ended.Task.ConfigureAwait(false);
        if (first) stop.Dispose();
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
}
