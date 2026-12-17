namespace Fari;

/// One passive tap per selected recording track. The only state leaving
/// the audio callback is a peak and the time of the last packet.
internal sealed class SourceCheck(RecorderSource input)
{
    internal bool Enabled => input.Record && !input.Muted;
    private double lastPacket;
    private int connected;
    private string? failure;
    private float peak, maximum;

    private void Receive(AudioPacket packet)
    {
        if (packet.Samples.Length == 0) return;
        float value = 0;
        foreach (float sample in packet.Samples)
            if (float.IsFinite(sample)) value = Math.Max(value,Math.Abs(sample));
        Volatile.Write(ref lastPacket,AudioClock.Now);
        float previous;
        do
        {
            previous = Volatile.Read(ref peak);
            if (value <= previous) return;
        } while (Interlocked.CompareExchange(ref peak,value,previous)!=previous);
    }

    private void Failed(string message) =>
        Interlocked.CompareExchange(ref failure,string.IsNullOrWhiteSpace(message) ? "Источник недоступен" : message,null);

    internal async Task OpenAsync(IAudioPlatform audio, CancellationToken ct)
    {
        if (!Enabled) return;
        try
        {
            ct.ThrowIfCancellationRequested();
            // The profile is normalized before muting outputs, so the system
            // input still excludes the application even if that tap is muted.
            var source = input with { OutputUids = [], Transcribe = false, Effects = new() };
            if (source.Redirect) throw new IOException("Отключи перенаправление для проверки.");
            await using var stream = await audio.StartInputAsync(source,Receive,Failed,ct);
            Volatile.Write(ref connected,1);
            await Task.Delay(Timeout.Infinite,ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Failed(ex.Message); }
    }

    internal SourceLevel Read(bool final, double seconds)
    {
        if (!Enabled) return new(input.Id,0,input.Muted ? "Выключен" : "Запись выключена",Silent:true);
        if (Volatile.Read(ref failure) is { } problem) return new(input.Id,0,problem,Fault:true,Silent:true);
        bool opened = Volatile.Read(ref connected)!=0;
        double last = Volatile.Read(ref lastPacket);
        if (!opened || last == 0)
        {
            if (final || (opened && seconds >= 2)) return new(input.Id,0,"Нет данных",Silent:true);
            return new(input.Id,0,opened ? "Ожидаю звук…" : "Подключаюсь…",Silent:true);
        }
        float value = Interlocked.Exchange(ref peak,0);
        maximum = Math.Max(maximum,value);
        // Remember the signal across normal pauses. A dead microphone after
        // earlier sound is more important than a historical peak.
        if (input.Kind==RecorderSourceKind.Microphone && AudioClock.Now-last>3)
            return new(input.Id,0,"Микрофон перестал передавать данные",Fault:true,Silent:true);
        if (maximum<=.0006f) return new(input.Id,0,"Тишина",Silent:true);
        float current = final ? maximum : value;
        float scaled = Math.Clamp((20*MathF.Log10(MathF.Max(current,.0001f))+66)/66,0,1);
        string label = final ? "Сигнал получен" : value>.0006f ? "Есть сигнал" : "Сигнал был";
        return new(input.Id,scaled,label) { MaximumDb = (int)MathF.Round(20*MathF.Log10(maximum)) };
    }
}

internal sealed partial class SessionHost
{
    private CancellationTokenSource? activeSourceCheck;

    public Task CheckSourcesAsync(Action<IReadOnlyList<SourceLevel>> report, CancellationToken ct)
    {
        if (closing || loading || Busy) throw new InvalidOperationException("Сначала заверши текущую сессию.");
        var selected = WindowsAudioPlatform.Normalize(Profile).Sources;
        if (selected.Count is 0 or > 64 || selected.Select(s=>s.Id).Distinct().Count()!=selected.Count)
            throw new InvalidOperationException("Проверь список источников.");
        var checks = selected.Select(source=>new SourceCheck(source)).ToArray();
        return inputCheck = CheckAsync();

        async Task CheckAsync()
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
            activeSourceCheck = cancel;
            checkingInput = true;
            var token = cancel.Token;
            double start = AudioClock.Now;
            Task[] running = [];
            void Publish(bool final) => report(checks.Select(p=>p.Read(final,AudioClock.Now-start)).ToArray());
            try
            {
                Changed?.Invoke();
                token.ThrowIfCancellationRequested();
                if (checks.All(s=>!s.Enabled)) return;
                Player.Pause();
                cancel.CancelAfter(TimeSpan.FromSeconds(12));
                running = checks.Select(p=>p.OpenAsync(audio,token)).ToArray();
                do
                {
                    Publish(false);
                    if (running.All(s=>s.IsCompleted)) break;
                    await Task.Delay(65,token);
                } while (!token.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                try
                {
                    cancel.Cancel();
                    await Task.WhenAll(running);
                    if (!closing) Publish(true);
                }
                finally
                {
                    activeSourceCheck = null;
                    checkingInput = false;
                    if (!closing) Changed?.Invoke();
                }
            }
        }
    }
}
