using System.Buffers;
using System.Globalization;
using System.Threading.Channels;
using static Fari.RecordingClock;

namespace Fari;

internal sealed record TakeStatus(long Buffered, long Saved, IReadOnlyDictionary<Guid, string> Errors, string? Warning)
{
    internal static readonly TakeStatus Empty = new(0, 0, new Dictionary<Guid, string>(), null);
}

/// <summary>
/// One serial disk worker per active run. Control messages and accepted packets
/// share a FIFO so pause, checkpoints and stop are fences. A slow disk never
/// holds a device or mixer lock. Limit both per-source and total queued audio.
/// </summary>
internal sealed class RecordingTake : IAsyncDisposable
{
    private readonly RecordingLibrary library;
    private readonly Channel<Action> work = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    private readonly Task worker;
    private readonly Lock ingress = new();
    private readonly Dictionary<Guid, int> queued = [];
    private readonly HashSet<Guid> overflow = [];
    private int frames, packets;
    private bool closed;

    // Disk worker only.
    private readonly Dictionary<Guid, Track> tracks = [];
    private readonly Dictionary<Guid, string> issues = [];
    private RecorderSession? session;
    private string? folder;
    private RecordingHistory? history;
    private HashSet<Guid>? enabled;
    private RecordingClock? timeline;
    private long checkpoint, spaceCheck;
    private string? spaceWarning, metadataWarning;
    internal bool HadInputLoss { get; private set; }

    internal RecordingTake(RecordingLibrary library, int seconds, long now)
    {
        this.library = library;
        history = new(seconds, now);
        worker = Task.Run(async () =>
        {
            await foreach (var run in work.Reader.ReadAllAsync().ConfigureAwait(false)) run();
        });
    }

    private Task<T> Send<T>(Func<T> body)
    {
        var reply = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!work.Writer.TryWrite(() =>
        {
            try { reply.SetResult(body()); }
            catch (Exception ex) { reply.SetException(ex); }
        })) reply.SetException(new ObjectDisposedException(nameof(RecordingTake)));
        return reply.Task;
    }

    internal void Submit(Guid id, float[] raw, long stamp)
    {
        if (raw.Length == 0) return;
        lock (ingress)
        {
            if (closed) return;
            int count = queued.GetValueOrDefault(id);
            if (raw.Length > 8 * Rate - count || raw.Length > 96 * Rate - frames || packets >= 16384)
            {
                overflow.Add(id);
                return;
            }
            queued[id] = count + raw.Length;
            frames += raw.Length;
            packets++;
            work.Writer.TryWrite(() =>
            {
                short[] pcm = ArrayPool<short>.Shared.Rent(raw.Length);
                try
                {
                    // A previously active driver may enqueue one last packet
                    // while a profile edit is releasing the device.
                    if (enabled != null && !enabled.Contains(id)) return;
                    for (int i = 0; i < raw.Length; i++) pcm[i] = Pcm16(raw[i]);
                    if (history != null) history.Insert(id, pcm.AsSpan(0, raw.Length), stamp);
                    else if (tracks.TryGetValue(id, out var track))
                        Write(track, pcm.AsSpan(0, raw.Length), stamp);
                }
                catch (Exception ex) { Report(id, "Пропущен фрагмент записи. " + ex.Message); }
                finally
                {
                    ArrayPool<short>.Shared.Return(pcm, clearArray: true);
                    lock (ingress)
                    {
                        if ((queued[id] -= raw.Length) == 0) queued.Remove(id);
                        frames -= raw.Length;
                        packets--;
                    }
                }
            });
        }
    }

    private void FlushDrops()
    {
        lock (ingress)
        {
            foreach (var id in overflow)
                Report(id, "Диск не успел сохранить часть звука. В этом месте осталась тишина.");
            overflow.Clear();
        }
    }

    private sealed class Track(RecorderTrack item, RecordingWav file)
    {
        public readonly RecordingWav File = file;
        public readonly RecorderTrack Item = item;
        public bool Failed;
        private long? firstData, firstSound;
        private readonly float[] peaks = new float[1024];
        private long width = Rate / 40;

        public void Write(ReadOnlySpan<short> samples, long at)
        {
            File.Write(samples, at);
            firstData = Math.Min(firstData ?? at, at);
            EnsureWidth(at + samples.Length);
            for (int i = 0; i < samples.Length; i++)
            {
                float value = Math.Abs((int)samples[i]) / 32768f;
                if (value > .0005f && (!firstSound.HasValue || at + i < firstSound.Value))
                    firstSound = at + i;
                int index = (int)((at + i) / width);
                peaks[index] = Math.Max(peaks[index], value);
            }
        }

        // Adjacent peak pairs can be combined as the session grows without
        // ever loading a complete multi-hour recording back into memory.
        private void EnsureWidth(long length)
        {
            while (length > width * peaks.Length)
            {
                for (int i = 0; i < peaks.Length / 2; i++)
                    peaks[i] = Math.Max(peaks[i * 2], peaks[i * 2 + 1]);
                Array.Clear(peaks, peaks.Length / 2, peaks.Length / 2);
                width *= 2;
            }
        }

        public void Resize(long frames)
        {
            if (frames < File.Frames)
            {
                int from = (int)((frames + width - 1) / width);
                Array.Clear(peaks, from, peaks.Length - from);
                if (firstData >= frames) firstData = null;
                if (firstSound >= frames) firstSound = null;
            }
            File.Resize(frames);
            EnsureWidth(frames);
        }

        public void Describe(bool final)
        {
            Item.Duration = Seconds(File.Frames);
            Item.Bytes = RecordingWav.HeaderBytes + 2 * File.Frames;
            if (final)
            {
                EnsureWidth(File.Frames);
                Item.Waveform = peaks[..(int)((File.Frames + width - 1) / width)];
            }
        }

        public string? Silence => firstData == null ? "Источник не передал данные" :
            firstSound == null ? "На дорожке тишина" : null;
    }

    private void Write(Track track, ReadOnlySpan<short> samples, long stamp)
    {
        if (track.Failed) return;
        try { timeline!.Route(samples, stamp, track.Write); }
        catch (Exception ex) { Fail(track, ex); }
    }

    private void Report(Guid id, string message)
    {
        if (!issues.TryAdd(id, message)) return;
        if (session != null) AddEvent(session.Duration, id, message);
    }

    private void Fail(Track track, Exception ex)
    {
        track.Failed = true;
        Report(track.Item.Id, "Не удалось записать дорожку. " + ex.Message);
    }

    private static RecorderTrack NewTrack(RecorderSource source) =>
        new() { Source = source.DeepCopy(), File = source.Filename };

    private static string Title(RecorderProfile profile, DateTimeOffset date)
    {
        var apps = profile.Sources.Where(s => s.Record && !s.Muted && s.Kind == RecorderSourceKind.Application)
            .Select(s => s.Name).Where(name => !string.IsNullOrWhiteSpace(name));
        string name = string.Join(", ", apps);
        if (name.Length == 0) name = profile.Name.Trim();
        if (name.Length == 0) name = profile.Mode switch
        {
            RecorderMode.Conversation => "Разговор",
            RecorderMode.Voice => "Диктофон",
            _ => "Запись"
        };
        return name + " · " + date.ToString("d MMM HH:mm", CultureInfo.GetCultureInfo("ru-RU"));
    }

    internal Task<long> BeginAsync(RecorderProfile profile, long mark, DateTimeOffset date) => Send(() =>
    {
        if (session != null || history == null) throw new InvalidOperationException("Запись уже идет.");
        var selected = profile.Sources.Where(s => s.Record).Select(NewTrack).ToList();
        if (selected.Count == 0) throw new InvalidOperationException("Выбери дорожки для записи.");
        var ids = selected.Select(t => t.Id).ToHashSet();
        long origin = history.Origin(mark, ids);
        long offset = mark - origin;
        var started = date.AddSeconds(-Seconds(offset));
        var item = new RecorderSession
        {
            Date = started, Title = Title(profile, started), FolderId = profile.FolderId,
            Mode = profile.Mode, Quality = profile.Quality, Tracks = selected
        };
        if (library.GetFreeBytes() - 2 * offset * selected.Count < Math.Max(library.MinimumFreeBytes, 1024 * 1024))
            throw new IOException("Недостаточно места для сохранения буфера.");
        folder = library.Create(item);
        try
        {
            foreach (var track in selected)
                tracks.Add(track.Id, new Track(track, new RecordingWav(Path.Combine(folder, track.File))));
        }
        catch
        {
            try
            {
                CloseFiles();
                library.AbandonEmpty(item.Id);
            }
            finally
            {
                tracks.Clear();
                library.Release(item.Id);
            }
            throw;
        }

        session = item;
        enabled = profile.Sources.Where(s => s.Record && !s.Muted).Select(s => s.Id).ToHashSet();
        timeline = new(origin);
        foreach (var id in issues.Keys.Except(ids).ToArray()) issues.Remove(id);
        foreach (var (id, message) in issues) AddEvent(0, id, message);
        history.ReplayNotices(origin, note =>
        {
            if (note.Source is not Guid id || ids.Contains(id)) AddNotice(note);
        });
        foreach (var (id, track) in tracks)
        {
            if (history.MissedStart(id, origin))
                Report(id, "Пока открывалась папка, часть звука в начале записи была пропущена.");
            history.Replay(id, (samples, stamp) => Write(track, samples, stamp));
        }
        history.Clear();
        history = null;
        if (offset > 0) AddEvent(Seconds(offset), null, "Начало записи после буфера");
        Checkpoint(mark);
        return origin;
    });

    internal Task ConfigureAsync(RecorderProfile profile, long now) => Send(() =>
    {
        var selected = profile.Sources.Where(s => s.Record).Select(s => s.Id).ToArray();
        if (history != null)
        {
            enabled = profile.Sources.Where(s => s.Record && !s.Muted).Select(s => s.Id).ToHashSet();
            history.Configure(profile.BufferSeconds, selected, now,
                profile.Sources.Where(s => !s.Muted).SelectMany(s => s.OutputUids));
            return true;
        }
        if (session == null) return false;
        if (tracks.Keys.Union(selected).Count() > 256)
            throw new InvalidOperationException("В одной записи может быть не более 256 дорожек.");
        foreach (var source in profile.Sources)
        {
            if (tracks.TryGetValue(source.Id, out var current))
            {
                var old = current.Item.Source;
                if (old.Muted != source.Muted || old.Record != source.Record)
                    AddEvent(Seconds(timeline!.Elapsed(now)), source.Id, source.Name +
                        (source.Muted || !source.Record ? " · запись отключена" : " · запись включена"));
                current.Item.Source = source.DeepCopy();
            }
            else if (source.Record)
            {
                var item = NewTrack(source);
                var track = new Track(item, new RecordingWav(Path.Combine(folder!, item.File)));
                tracks.Add(item.Id, track);
                session.Tracks.Add(item);
                AddEvent(Seconds(timeline!.Elapsed(now)), item.Id, "Добавлена дорожка · " + source.Name);
                Checkpoint(now);
            }
        }
        enabled = profile.Sources.Where(s => s.Record && !s.Muted).Select(s => s.Id).ToHashSet();
        return true;
    });

    internal Task PauseAsync(bool paused, long now) => Send(() =>
    {
        timeline!.SetPaused(paused, now);
        AddEvent(Seconds(timeline.Elapsed(now)), null, paused ? "Пауза" : "Запись продолжена");
        Checkpoint(now, exact: paused);
        return true;
    });

    internal void Mark(RecorderBookmark bookmark) => work.Writer.TryWrite(() =>
    {
        if (session == null) return;
        session.Bookmarks.Add(bookmark with { });
        Persist();
    });

    internal void Note(long now, Guid? id, string text, RecordingNoticeKind kind = RecordingNoticeKind.Info,
        string? output = null) => work.Writer.TryWrite(() =>
    {
        var note = new RecordingNotice(now, id, text, kind, output);
        if (history != null) history.Note(note);
        else if (session != null) AddNotice(note);
    });

    private void AddNotice(RecordingNotice note)
    {
        if (note.Source is Guid id && tracks.ContainsKey(id) &&
            note.Kind is RecordingNoticeKind.Fault or RecordingNoticeKind.Gap)
            HadInputLoss = true;
        AddEvent(Seconds(timeline!.Elapsed(note.At)), note.Source, note.Text);
    }

    private void AddEvent(double time, Guid? id, string text) =>
        session!.Events.Add(new RecorderEvent { Time = time, SourceId = id, Message = text });

    private void Persist()
    {
        try
        {
            library.Save(session!);
            metadataWarning = null;
        }
        catch (Exception ex) { metadataWarning = "Не удалось сохранить данные записи. " + ex.Message; }
    }

    private void Checkpoint(long now, bool exact = false)
    {
        FlushDrops();
        long length = timeline!.Elapsed(now);
        session!.Duration = Seconds(length);
        foreach (var track in tracks.Values)
        {
            try
            {
                // Missing input reads as silence. A failed disk must never be
                // padded past the last frame actually saved for this track.
                if ((!track.Failed && track.File.Frames < length) || (exact && track.File.Frames > length))
                    track.Resize(length);
                track.File.Checkpoint();
            }
            catch (Exception ex) { Fail(track, ex); }
            track.Describe(final: false);
            track.Item.Issue = issues.GetValueOrDefault(track.Item.Id);
        }
        checkpoint = now;
        Persist();
    }

    internal Task<TakeStatus> PollAsync(long now) => Send(() =>
    {
        FlushDrops();
        if (history != null) return new TakeStatus(now - history.Origin(now), 0, new Dictionary<Guid, string>(issues), null);
        if (timeline == null) return TakeStatus.Empty;
        if (now - checkpoint >= Rate) Checkpoint(now);
        if (spaceCheck == 0 || now - spaceCheck >= 8 * Rate)
        {
            spaceCheck = now;
            try
            {
                spaceWarning = library.GetFreeBytes() < 2L * Rate * tracks.Count * 120 + 64 * 1024 * 1024
                    ? "Заканчивается место на диске. Освободи место или заверши запись." : null;
            }
            catch (Exception ex) { spaceWarning = "Не удалось проверить место на диске. " + ex.Message; }
        }
        long saved = Math.Min(timeline.Elapsed(now), tracks.Values.Min(t => t.File.SyncedFrames));
        return new TakeStatus(0, saved, new Dictionary<Guid, string>(issues), metadataWarning ?? spaceWarning);
    });

    private void CloseFiles()
    {
        foreach (var track in tracks.Values)
        {
            try { track.File.Dispose(); }
            catch (Exception ex) { Fail(track, ex); }
        }
    }

    internal Task<RecorderSession?> FinishAsync(long mark, IReadOnlyDictionary<Guid, string> failures) =>
        Send<RecorderSession?>(() =>
        {
            if (session == null) return null;
            try
            {
                Checkpoint(mark, exact: true);
                CloseFiles();
                foreach (var (id, track) in tracks)
                {
                    track.Describe(final: true);
                    track.Item.Issue = issues.GetValueOrDefault(id) ?? failures.GetValueOrDefault(id);
                    if (track.Item.Issue != null) session.Interrupted = true;
                    if (track.Silence is { } problem) AddEvent(0, id, track.Item.Source.Name + " · " + problem);
                }
                session.Finished = true;
                library.Save(session);
                return session;
            }
            finally
            {
                CloseFiles();
                library.Release(session.Id);
                session = null;
            }
        });

    public async ValueTask DisposeAsync()
    {
        lock (ingress)
        {
            if (closed) return;
            closed = true;
            work.Writer.TryComplete();
        }
        try { await worker.ConfigureAwait(false); }
        finally
        {
            history?.Clear();
            CloseFiles();
            if (session != null) library.Release(session.Id);
        }
    }
}
