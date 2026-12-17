using static Fari.RecordingClock;
using static Fari.RecordingPhase;

namespace Fari;

public sealed partial class RecordingEngine
{
    private static SourceLevel Level(RecorderSource source, RecordingInput? input, RecordingPhase phase,
        RecordingMeter meter, bool peerAudible, long mark, out string? notice)
    {
        notice = null;
        Guid id = source.Id;
        if (source.Muted) return new(id, 0, "Выключен", Silent: true);
        if (phase == Paused) return new(id, 0, "Пауза", Silent: true);
        if (input == null) return new(id, 0, "Не подключен", Silent: true);
        if (input.Failure is { } failure)
        {
            notice = source.Name + " · " + failure;
            return new(id, 0, failure, Fault: true, Silent: true);
        }
        double silence = Seconds(mark - (meter.Sound ?? input.Started));
        double gap = Seconds(mark - (meter.Packet ?? input.Started));
        bool microphone = source.Kind == RecorderSourceKind.Microphone;
        bool audible = meter.Sound != null && silence < 1.5;
        float volume = Math.Clamp((20 * MathF.Log10(MathF.Max(meter.Peak, .0001f)) + 60) / 60, 0, 1);
        if (microphone && gap >= 3 && input.FailIfStalled(mark))
        {
            notice = source.Name + " · нет данных. Проверь микрофон и разрешения.";
            return new(id, 0, "Нет данных", Fault: true, Silent: true);
        }
        if (phase == Recording && source.Record && !audible)
        {
            // An idle application may legitimately send no packets. Alert only
            // while another source is audible. A stalled mic is never normal.
            bool stalled = !microphone && peerAudible && gap >= (meter.Sound == null ? 15 : 30);
            bool quiet = gap < 3 && (microphone || peerAudible) &&
                (meter.Sound == null ? silence >= (microphone ? 9 : 15) : peerAudible && silence >= 30);
            if (stalled || quiet)
            {
                notice = source.Name + (stalled
                    ? " · нет данных. Проверь источник и разрешения."
                    : " · поступает тишина. Проверь звук, если здесь должна быть речь.");
                return new(id, volume, stalled ? "Нет данных" : "Тишина", Fault: true, Silent: true);
            }
        }
        string detail = audible ? source.Record && phase == Recording ? "Записывается" : "Звук есть" :
            meter.Packet == null || gap >= 2 ? "Ожидает звук" : "Тишина";
        if (input.Backup)
        {
            notice = "Резервный микрофон · " + input.Source.Name;
            detail = notice;
        }
        return new(id, volume, detail, Silent: !audible);
    }

    private async Task ObserveAsync(Run run, long mark, bool poll)
    {
        if (poll && run.Tape != null)
        {
            run.Disk = await run.Tape.PollAsync(mark).ConfigureAwait(false);
            run.LastPoll = mark;
        }

        var phase = status.Phase;
        var meters = run.Inputs.ToDictionary(p => p.Key, p => p.Value.ReadMeter());
        List<SourceLevel> levels = [];
        string? warning = run.Disk.Warning;
        foreach (var source in run.Profile.Sources)
        {
            var id = source.Id;
            var input = run.Inputs.GetValueOrDefault(id);
            var meter = meters.GetValueOrDefault(id);
            bool peer = meters.Any(p => p.Key != id && p.Value.Sound is long sound && mark - sound < 6 * Rate);
            var item = Level(source, input, phase, meter, peer, mark, out var notice);
            if (run.Disk.Errors.TryGetValue(id, out var diskIssue))
            {
                item = item with { Fault = true, Detail = diskIssue };
                notice = source.Name + " · " + diskIssue;
            }
            if (notice != null)
            {
                if (item.Fault || warning == null) warning = notice;
                if (run.Alerts.GetValueOrDefault(id) != notice)
                {
                    run.Alerts[id] = notice;
                    var kind = source.Record && input?.Failure != null ? RecordingNoticeKind.Fault :
                        input?.Backup == true ? RecordingNoticeKind.Recovery : RecordingNoticeKind.Info;
                    run.Tape?.Note(mark, id, notice, kind);
                }
            }
            else if (run.Alerts.Remove(id) && phase != Paused)
            {
                if (input != null)
                    run.Tape?.Note(mark, id, "Источник снова доступен · " + source.Name, RecordingNoticeKind.Recovery);
                else if (phase == Buffering && source.Record)
                    run.Tape?.Note(mark, id, "Запись отключена · " + source.Name, RecordingNoticeKind.Recovery);
            }

            if (source.Kind == RecorderSourceKind.Microphone && meter.Gaps > run.Gaps.GetValueOrDefault(id))
            {
                run.Gaps[id] = meter.Gaps;
                run.Tape?.Note(mark, id, "Пропуск данных · " + source.Name,
                    source.Record ? RecordingNoticeKind.Gap : RecordingNoticeKind.Info);
            }
            levels.Add(item);
        }

        foreach (var (uid, output) in run.Outputs)
        {
            if (output.Failure is { } problem)
            {
                string message = "Ошибка прослушивания. " + problem;
                warning ??= message;
                if (run.OutputAlerts.GetValueOrDefault(uid) != message)
                {
                    run.OutputAlerts[uid] = message;
                    run.Tape?.Note(mark, null, message, RecordingNoticeKind.Fault, uid);
                }
            }
            else if (run.OutputAlerts.Remove(uid))
                run.Tape?.Note(mark, null, "Прослушивание восстановлено", RecordingNoticeKind.Recovery, uid);
        }

        lock (publication)
        {
            double elapsed = phase == Buffering ? 0 : Seconds(run.Clock.Elapsed(mark));
            status = new(phase, elapsed, Math.Min(elapsed, Seconds(run.Disk.Saved)), Seconds(run.Disk.Buffered),
                levels, status.Bookmarks, warning);
        }
    }
}
