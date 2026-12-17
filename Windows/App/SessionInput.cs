namespace Fari;

internal sealed partial class SessionHost
{
    private Task? inputCheck;
    private bool checkingInput;

    // Never open the recognizer, a file, or an output during a level check.
    public Task CheckDictationInputAsync(IProgress<float> level, CancellationToken ct)
    {
        if (closing || Busy || loading) throw new InvalidOperationException("Сначала заверши текущую сессию.");
        var sources = Pref.DictationInputs.Select(s => s.DeepCopy()).ToArray();
        if (WindowsAudioPlatform.RouteProblem(sources, Devices) is { } problem) throw new IOException(problem);
        return inputCheck = CheckAsync();

        async Task CheckAsync()
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
            var token = cancel.Token;
            var inputs = new List<IAsyncDisposable>();
            string? error = null;
            float peak = 0;
            void Receive(AudioPacket packet)
            {
                if (token.IsCancellationRequested) return;
                float high = 0;
                foreach (var sample in packet.Samples)
                    if (float.IsFinite(sample)) high = Math.Max(high, Math.Abs(sample));
                float old;
                do
                {
                    old = Volatile.Read(ref peak);
                    if (old >= high) return;
                } while (Interlocked.CompareExchange(ref peak,high,old) != old);
            }
            void Failed(string reason)
            {
                if (token.IsCancellationRequested) return;
                Interlocked.CompareExchange(ref error,reason,null);
                try { cancel.Cancel(); } catch (ObjectDisposedException) { }
            }

            checkingInput = true;
            Changed?.Invoke();
            try
            {
                token.ThrowIfCancellationRequested();
                Player.Pause();
                foreach (var source in sources)
                {
                    inputs.Add(await audio.StartInputAsync(source,Receive,Failed,token));
                    token.ThrowIfCancellationRequested();
                }
                level.Report(0);
                while (true)
                {
                    await Task.Delay(50,token);
                    token.ThrowIfCancellationRequested();
                    float sample = Interlocked.Exchange(ref peak,0);
                    level.Report(Math.Clamp(sample * (float)DictationGain,0,1));
                }
            }
            catch (OperationCanceledException) when (error != null && !ct.IsCancellationRequested && !closing)
            {
                throw new IOException(error);
            }
            finally
            {
                try
                {
                    cancel.Cancel();
                    foreach (var stream in inputs)
                    {
                        try { await stream.DisposeAsync(); }
                        catch (Exception ex) { Alert(ex.Message); }
                    }
                }
                finally
                {
                    checkingInput = false;
                    if (!closing) Changed?.Invoke();
                }
            }
        }
    }
}
