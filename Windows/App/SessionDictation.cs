using Avalonia.Threading;
using static Fari.RecordingPhase;

namespace Fari;

internal sealed partial class SessionHost
{
    internal Dictation? Voice { get; private set; }
    internal bool Dictating => Voice != null;
    internal bool FinishingVoice { get; private set; }
    internal string VoiceLabel { get; private set; } = "";
    private Task? finishVoice;
    private WindowTarget? target;
    private string voiceModel = "";
    private bool skipInsertion, skipRevision;
    internal bool EditingVoice => voiceEditor is { IsCancellationRequested:false };
    internal void UseOriginal() { skipRevision = true; voiceEditor?.Cancel(); }
    private CancellationTokenSource? voiceEditor;
    internal event Action? VoiceChanged;
    internal event Action? DictationSaved;

    internal void OnCommand(PlatformCommand command)
    {
        if (closing) return;
        Guard(async () =>
        {
            switch (command)
            {
                case PlatformCommand.DictateStart: await StartVoiceAsync(true); break;
                case PlatformCommand.DictateStop: await StopVoiceAsync(); break;
                case PlatformCommand.DictateCancel: await StopVoiceAsync(false); break;
                case PlatformCommand.DictateToggle:
                    if (Dictating) await StopVoiceAsync();
                    else await StartVoiceAsync(true);
                    break;
                case PlatformCommand.RecordToggle:
                    if (Status.Phase is Recording or Paused || commandPending) await StopAsync();
                    else await StartAsync();
                    break;
                case PlatformCommand.Pause: await PauseAsync(); break;
                case PlatformCommand.Bookmark: Mark(); break;
                case PlatformCommand.Buffer:
                    if (Status.Phase == Buffering) await StopAsync();
                    else await ArmAsync();
                    break;
                case PlatformCommand.SaveBuffer: await StartAsync(true); break;
                case PlatformCommand.Stop:
                    if (Dictating) await StopVoiceAsync(false);
                    else await StopAsync();
                    break;
                case PlatformCommand.MuteMic:
                    var copy = Profile.DeepCopy();
                    var mics = copy.Sources.Where(s => s.Kind == RecorderSourceKind.Microphone).ToArray();
                    if (mics.Length == 0) { Alert("В этой схеме нет микрофона."); break; }
                    bool mute = mics.Any(m => !m.Muted);
                    foreach (var m in mics) m.Muted = mute;
                    SetProfile(copy);
                    break;
            }
        });
    }

    internal void SetVoiceInputs(IEnumerable<RecorderSource> inputs)
    {
        var next = inputs.Select(p => p.DeepCopy()).ToList();
        if (next.Count is 0 or > 64 || next.Count > 1 && next.Any(p => p.Kind != RecorderSourceKind.Application))
            throw new InvalidOperationException("Выбери один микрофон, звук компьютера или несколько приложений.");
        if (WindowsAudioPlatform.RouteProblem(next,Devices) is { } problem) throw new InvalidOperationException(problem);
        Pref.DictationInputs = next;
        SaveSettings();
    }

    internal async Task StartVoiceAsync(bool insert)
    {
        if (Voice != null) return;
        if (closing || Busy || loading)
        {
            platform?.SetDictationActive(false);
            Alert("Сначала заверши текущую сессию.");
            return;
        }
        try
        {
            target = null;
            skipRevision = false;
            platform?.SetDictationActive(true);
            skipInsertion = !insert;
            voiceModel = Model;
            Player.Pause();
            var take = new Dictation(audio,speech,Paths.Data)
            {
                Gain = DictationGain, TextOnly = DictationStorage == DictationStorage.TextOnly
            };
            Voice = take;
            var sourceName = Pref.DictationInputs.Count == 1 ? DictationSourceName : "Звук приложений";
            VoiceLabel = "Подключаю…";
            take.Faulted += _ => Dispatcher.UIThread.Post(() =>
            {
                if (Voice == take && !FinishingVoice) Guard(() => StopVoiceAsync(false));
            });
            EnsurePulse();
            var start = take.StartAsync(Pref.DictationInputs,voiceModel);
            VoiceChanged?.Invoke();
            Changed?.Invoke();
            await start;
            if (Voice == take && !FinishingVoice) VoiceLabel = sourceName;
        }
        catch (Exception ex)
        {
            platform?.SetDictationActive(false);
            if (Voice != null) await StopVoiceAsync(false);
            else Alert(ex.Message);
        }
    }

    internal Task StopVoiceAsync(bool insert = true)
    {
        if (!insert) { skipInsertion = true; platform?.CancelInsertion(); UseOriginal(); }
        if (FinishingVoice) return finishVoice ?? Task.CompletedTask;
        if (Voice is not { } take) { platform?.SetDictationActive(false); return Task.CompletedTask; }
        if (!skipInsertion) target = platform?.CaptureTarget();
        FinishingVoice = true;
        VoiceLabel = "Распознавание…";
        VoiceChanged?.Invoke();
        return finishVoice = CompleteVoiceAsync(take);
    }

    private async Task CompleteVoiceAsync(Dictation take)
    {
        try
        {
            var result = await take.StopAsync();
            if (result.Error != null || string.IsNullOrWhiteSpace(result.Text))
            {
                if (result.Path != null) Files.AddFailedDictation(result.Path,voiceModel,result.Error ?? "Речь не распознана.");
                if (result.Error != null) Alert(result.Error + (result.Path == null ? "" : " Повтори обработку в «Файлах»."));
                return;
            }
            var saved = Files.AddDictation(result.Text,voiceModel,result.Path);
            string text = result.Text;
            var style = Pref.Style;
            if (!closing && !skipRevision && style.Style != TranscriptStyle.Original && editor.Installed && saved is Guid id)
            {
                VoiceLabel = "Редактирование…";
                voiceEditor = new();
                try
                {
                    var revision = await editor.EditAsync(text,style.Style == TranscriptStyle.Personal ? style.Rules : null,
                        voiceEditor.Token);
                    if (!closing && !skipRevision && !string.IsNullOrWhiteSpace(revision) && revision != text)
                    {
                        await Files.StoreRevisionAsync(id,revision,voiceEditor.Token);
                        if (!skipRevision) text = revision;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception e) { Alert("Сохранен исходный текст. " + e.Message); }
            }
            if (skipInsertion || closing || platform == null)
            {
                if (!closing && saved.HasValue) DictationSaved?.Invoke();
            }
            else
            {
                string? error = await platform.TryInsertAsync(target,text,lifetime.Token);
                if (error != null) Alert(error);
            }
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception ex) { Alert(ex.Message); }
        finally
        {
            platform?.SetDictationActive(false);
            voiceEditor?.Dispose();
            voiceEditor = null;
            await take.DisposeAsync();
            FinishingVoice = false;
            target = null;
            Voice = null;
            VoiceChanged?.Invoke();
            Changed?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (closing) return;
        BeforeChange?.Invoke(null);
        closing = true;
        poll.Stop();
        saveDelay.Stop();
        pulse.Stop();
        platform?.SetDictationActive(false);
        lifetime.Cancel();
        Player.Pause();
        List<Exception> problems = [];
        async Task Drain(Func<Task> work)
        {
            try { await work(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { problems.Add(ex); }
        }
        if (inputCheck != null) await Drain(() => inputCheck);
        if (command != null) await Drain(() => command);
        if (editing != null) await Drain(() => editing);
        if (Status.Phase != Idle) await Drain(() => FinishAsync(false));
        await Drain(() => StopVoiceAsync(false));
        await Drain(Files.ShutdownAsync);
        if (modelWork != null) await Drain(() => modelWork);
        if (libraryWork != null) await Drain(() => libraryWork);
        await Drain(() => Task.WhenAll(jobs.Values.Select(j => j.Work)));
        await Drain(() => Player.DisposeAsync().AsTask());
        await Drain(() => recorder.DisposeAsync().AsTask());
        if (dirty && !readOnlyPreferences) await Drain(() => { store.Save(Pref); return Task.CompletedTask; });
        platform?.Dispose();
        Library.Dispose();
        processor.Dispose();
        speakers.Dispose();
        speech.Dispose();
        editor.Dispose();
        lifetime.Dispose();
        if (problems.Count != 0) throw new IOException(string.Join(Environment.NewLine,problems.Select(p => p.Message)));
    }
}
