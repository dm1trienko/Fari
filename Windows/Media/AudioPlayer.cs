namespace Fari;

/// One render stream for the whole window. Controls are updated on the UI thread;
/// the pump is clocked against the device and never decodes an entire file into RAM.
public sealed class AudioPlayer(IAudioPlatform platform, MediaTools media) : IAsyncDisposable
{
    private readonly Lock gate = new();
    private CancellationTokenSource? active;
    private Task pump = Task.CompletedTask;
    private double position;
    private long generation;
    public Action<string>? Warning { get; set; }
    public double Position { get { lock (gate) return position; } }
    public bool Playing { get { lock (gate) return active != null; } }

    public void Pause()
    {
        lock (gate)
        {
            generation++;
            active?.Cancel();
            active = null;
        }
    }

    public void Seek(double time)
    {
        Pause();
        lock (gate) position = Math.Max(0, time);
    }

    public void PlayFile(string path, double time)
    {
        Start(time, (_, ct) => Task.FromResult(media.DecodeAsync(path,time,ct:ct)));
    }

    public void Play(string directory, IReadOnlyList<RecorderTrack> tracks, AudioVersion version, double start)
    {
        var copy = tracks.Select(t => t.DeepCopy()).ToList();
        Start(start, async (show,ct) =>
        {
            var available = new List<RecorderTrack>();
            var missing = new List<string>();
            foreach (var t in copy)
            {
                if (start >= t.Duration) continue;
                try
                {
                    var path = MediaTools.TrackPath(directory,t);
                    await media.ProbeAsync(path,ct).ConfigureAwait(false);
                    available.Add(t);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    missing.Add(t.Source.Name);
                }
            }
            if (available.Count == 0) throw new IOException("Нет доступных дорожек в выбранном месте.");
            if (missing.Count > 0) show("Не удалось открыть: " + string.Join(", ", missing));
            return media.MixAsync(directory, available, version, start, ct: ct);
        });
    }

    private void Start(double start, Func<Action<string>, CancellationToken, Task<IAsyncEnumerable<float[]>>> read)
    {
        lock (gate)
        {
            active?.Cancel();
            var token = new CancellationTokenSource();
            active = token;
            var previous = pump;
            var id = ++generation;
            position = start;
            pump = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                var ct = token.Token;
                void Report(string message)
                {
                    lock (gate) { if (generation != id) return; }
                    Warning?.Invoke(message);
                }
                void Fault(string message) { Report(message); try { token.Cancel(); } catch (ObjectDisposedException) { } }
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var samples = await read(Report,ct).ConfigureAwait(false);
                    await using var output = await platform.StartOutputAsync("", Fault, ct).ConfigureAwait(false);
                    long frames = 0;
                    double clock = -1;
                    await foreach (var block in samples.WithCancellation(ct).ConfigureAwait(false))
                    {
                        for (int offset = 0; offset < block.Length; offset += 960)
                        {
                            ct.ThrowIfCancellationRequested();
                            double now = AudioClock.Now;
                            if (clock < 0 || now - clock - frames / 48000d > .04) clock = now - frames / 48000d;
                            int n = Math.Min(960,block.Length-offset);
                            double delay = clock + frames/48000d - now - .075;
                            if (delay > .001) await Task.Delay(TimeSpan.FromSeconds(delay),ct).ConfigureAwait(false);
                            output.Write(block.AsSpan(offset,n));
                            frames += n;
                            lock (gate)
                            {
                                if (generation != id) return;
                                position = start + Math.Min(frames/48000d,Math.Max(0, AudioClock.Now - clock));
                            }
                        }
                    }
                    if (frames == 0) throw new IOException("В этом месте нет данных для воспроизведения.");
                    var tail = clock + frames/48000d + .05 - AudioClock.Now;
                    if (tail > 0) await Task.Delay(TimeSpan.FromSeconds(tail),ct).ConfigureAwait(false);
                    lock (gate) { if (generation == id) position = 0; }
                }
                catch (Exception) when (ct.IsCancellationRequested) { }
                catch (Exception e) { Report(e.Message); }
                finally
                {
                    lock (gate) { if (generation == id) active = null; }
                    token.Dispose();
                }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        Pause();
        await pump.ConfigureAwait(false);
    }
}
