using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Styling;

namespace Fari;

internal sealed partial class SessionHost
{
    internal event Action? CleanupRequested;
    private Task? modelWork, libraryWork;
    internal bool Downloading => modelWork is { IsCompleted:false };
    internal Func<string,string,string,Task<bool>>? Confirm { get; set; }
    public AppThemeMode ThemeMode
    {
        get => Pref.Theme;
        set { Pref.Theme = value; ApplyTheme(); SaveSettings(); }
    }
    private void ApplyTheme()
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = Pref.Theme switch
            {
                AppThemeMode.Dark => ThemeVariant.Dark,
                AppThemeMode.Light => ThemeVariant.Light,
                _ => ThemeVariant.Default
            };
            Theme.SetDark(app.ActualThemeVariant == ThemeVariant.Dark);
        }
    }

    public string Model
    {
        get => TranscriptModels.Preferred(Pref.Model);
        set
        {
            if (TranscriptModels.TinyOnly)
            {
                if (value != "tiny") Alert(TranscriptModels.TinyOnlyMessage);
                return;
            }
            if (!AvailableModels.Contains(value)) { Alert("Сначала загрузи модель в настройках."); return; }
            Pref.Model = value;
            SaveSettings();
        }
    }
    internal void SetLanguage(string code)
    {
        speech.Language = code;
        Pref.Language = code;
        SaveSettings();
    }
    internal static string ModelName(string key) => key switch
    {
        "giga" => "GigaAM v4", "gigaMultilingual" => "GigaAM Multi v2", "speakers" => "Разделение голосов", _ => "tinyASR"
    };
    public DictationStorage DictationStorage
    {
        get => Pref.DictationStorage;
        set
        {
            if (Dictating) throw new InvalidOperationException("Сначала заверши диктовку.");
            Pref.DictationStorage = value;
            Files.KeepAudio = value == DictationStorage.Always;
            SaveSettings();
        }
    }
    public double DictationGain
    {
        get => Pref.DictationGain;
        set { Pref.DictationGain = double.IsFinite(value) ? Math.Clamp(value,0,2) : 1; ScheduleSave(); }
    }
    public string DictationSourceName => string.Join(", ",Pref.DictationInputs.Select(s =>
        s.Kind == RecorderSourceKind.Microphone && s.Uid == null
            ? Devices.Inputs.FirstOrDefault(d => d.IsDefault)?.Name ?? s.Name : s.Name));
    internal event Action? VoiceMenuRequested;
    public void OpenDictationSource() => VoiceMenuRequested?.Invoke();
    public bool CloseToTray
    {
        get => Pref.CloseToTray;
        set { Pref.CloseToTray = value; SaveSettings(); }
    }
    public bool AutoSpeakers
    {
        get => !TranscriptModels.TinyOnly && Pref.AutoSpeakers;
        set
        {
            if (TranscriptModels.TinyOnly) return;
            Pref.AutoSpeakers = value && SpeakersInstalled;
            SaveSettings();
        }
    }
    public AutomationSettings Automation => Pref.Automation;
    public StyleProfile Style => Pref.Style;
    public IReadOnlyList<string> AvailableModels { get; private set; } = [];
    public bool SpeakersInstalled { get; private set; }
    public string LibraryPath => Pref.LibraryPath ?? Library.Root;
    public long? LibraryBytes { get; private set; }
    public long? FreeBytes { get; private set; }
    private void SaveSettings() { Persist(); SettingsChanged?.Invoke(); }

    private void RefreshFeatures()
    {
        AvailableModels = speech.AvailableModels;
        SpeakersInstalled = speakers.Installed;
        Files.RecognizeSpeakers = SpeakersInstalled ? (file,model,progress,ct) =>
            Task.Run(() => audioJobs.FileAsync(file,model,progress,ct,true),ct) : null;
        Files.EditText = editor.Installed ? (text,ct) =>
            editor.EditAsync(text,Pref.Style.Style == TranscriptStyle.Personal ? Pref.Style.Rules : null,ct) : null;
    }

    public IReadOnlyList<string> SaveAutomation(AutomationSettings settings)
    {
        var next = settings.DeepCopy();
        var errors = new List<string>();
        if (platform != null)
        {
            errors.AddRange(WindowsPlatform.ApplyRegistration(Automation,next));
            errors.AddRange(platform.Apply(next));
        }
        Pref.Automation = next;
        SaveSettings();
        return errors;
    }

    public void OpenStyles() => Guard(async () =>
    {
        if (Owner == null || TranscriptModels.TinyOnly) return;
        var dialog = new StyleWindow(editor,Pref.Style with {},settings =>
        {
            Pref.Style = settings with {};
            SaveSettings();
        });
        await dialog.ShowDialog(Owner);
        RefreshFeatures();
        SettingsChanged?.Invoke();
    });
    public void OpenAutomation() => Guard(async () =>
    {
        if (Owner == null) return;
        await RefreshDevicesAsync();
        if (!closing) await new AutomationWindow(this).ShowDialog(Owner);
    });

    public Task InstallModelAsync(string model,IProgress<double> progress,CancellationToken ct)
        => RunModel(model,false,progress,ct);
    public Task RemoveModelAsync(string model,CancellationToken ct) => RunModel(model,true,null,ct);
    private Task RunModel(string model,bool remove,IProgress<double>? progress,CancellationToken ct)
    {
        TranscriptModels.RequireOptional();
        if (Downloading || closing) throw new InvalidOperationException("Сначала заверши текущую задачу.");
        if (model is not ("giga" or "gigaMultilingual" or "speakers")) throw new InvalidOperationException("Неизвестный модуль.");
        return modelWork = RunAsync();

        async Task RunAsync()
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,ct);
            if (remove)
            {
                if (Confirm == null || !await Confirm("Удалить «" + ModelName(model) + "»?",
                    "Записи и готовые тексты сохранятся. Модуль можно скачать заново.", "Удалить")) return;
                if (Dictating || Files.Busy || Processing) throw new IOException("Сначала дождись завершения обработки.");
            }
            try
            {
                await Task.Run(async () =>
                {
                    if (model == "speakers")
                    {
                        if (remove) await speakers.RemoveAsync(linked.Token);
                        else await speakers.InstallAsync(progress!,linked.Token);
                    }
                    else if (remove) await speech.RemoveModelAsync(model,linked.Token);
                    else await speech.InstallModelAsync(model,progress,linked.Token);
                },linked.Token);
            }
            finally
            {
                if (!closing)
                {
                    RefreshFeatures();
                    if (!AvailableModels.Contains(Pref.Model)) Pref.Model = "tiny";
                    if (!SpeakersInstalled) Pref.AutoSpeakers = false;
                    SaveSettings();
                }
            }
        }
    }

    internal async Task UpdateStorageAsync()
    {
        var rev = revision;
        var lib = Library;
        if (!LibraryAvailable) { LibraryBytes = FreeBytes = null; return; }
        try
        {
            var stat = await Task.Run(() => (lib.GetFreeBytes(), lib.Sessions.Sum(s => s.Bytes) + lib.TrashItems.Sum(s => s.Bytes)));
            if (rev != revision || closing) return;
            FreeBytes = stat.Item1;
            LibraryBytes = stat.Item2;
            SettingsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            if (rev != revision || closing) return;
            LibraryBytes = FreeBytes = null;
            Warning = ex.Message;
            Changed?.Invoke();
            SettingsChanged?.Invoke();
        }
    }
    public void RevealLibrary() => Reveal(LibraryPath);
    internal void Reveal(string path)
    {
        try
        {
            if (!Directory.Exists(path)) throw new IOException("Папка недоступна. Проверь подключение диска.");
            if (!interactive || !OperatingSystem.IsWindows()) return;
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"))
                { UseShellExecute=false, ArgumentList = { Path.GetFullPath(path) } });
        }
        catch (Exception e) { Alert(e.Message); }
    }

    public void OpenCleanup() => CleanupRequested?.Invoke();
    internal void ForgetFolder(Guid id)
    {
        foreach (var profile in Profiles.Concat(Automation.Calls.Select(r => r.Profile))
                    .Concat(Automation.Schedules.Select(r => r.Profile)))
            if (profile.FolderId==id) profile.FolderId=null;
        if (automatedProfile?.FolderId==id) automatedProfile.FolderId=null;
        SaveSettings();
    }

    public async Task ChooseLibraryAsync(bool copy)
    {
        if (Owner == null || closing) return;
        if (Processing || Busy) throw new IOException("Сначала заверши запись и обработку.");
        if (copy && !LibraryAvailable) throw new IOException("Сначала открой исходную библиотеку.");
        var selected = await Owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false, Title = copy ? "Куда скопировать папку Fari?" : "Открыть папку библиотеки Fari"
        });
        if (selected.FirstOrDefault()?.TryGetLocalPath() is not { } target) return;
        if (!Directory.Exists(target)) throw new IOException("Папка недоступна.");
        if (copy) target = Path.Combine(target,"Fari");
        if (copy && Confirm != null && !await Confirm("Скопировать библиотеку?",
            "После проверки Fari откроет копию в " + target + ". Исходная папка останется на месте.", "Скопировать")) return;
        if (!copy && Confirm != null && !await Confirm("Открыть выбранную библиотеку?",
            "Новые записи будут сохраняться в " + target + ". Записи из предыдущей библиотеки останутся на месте.", "Открыть")) return;
        await SwitchLibraryAsync(target,copy);
    }

    internal Task SwitchLibraryAsync(string path, bool copy)
    {
        if (Processing || Busy || closing || loading) throw new IOException("Дождись завершения текущей работы.");
        if (!copy && !Directory.Exists(path)) throw new IOException("Папка с записями не найдена.");
        if (copy && !LibraryAvailable) throw new IOException("Исходная библиотека недоступна.");
        BeforeChange?.Invoke(null);
        Player.Pause();
        return libraryWork = SwitchAsync();

        async Task SwitchAsync()
        {
            switching = true;
            Changed?.Invoke();
            var old = Library;
            var oldRecorder = recorder;
            RecordingLibrary? next = null;
            var previous = Pref.LibraryPath;
            try
            {
                if (copy)
                {
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    var job = new SessionJob("Копирование библиотеки",cancel);
                    jobs[Guid.Empty] = job;
                    JobUpdated?.Invoke(Guid.Empty);
                    try
                    {
                        var progress = new Progress<double>(p =>
                        {
                            if (closing || Job(null) != job) return;
                            job.Progress = p;
                            JobUpdated?.Invoke(Guid.Empty);
                        });
                        path = await old.CopyToAsync(path, progress, cancel.Token);
                    }
                    finally { jobs.Remove(Guid.Empty); JobUpdated?.Invoke(Guid.Empty); }
                }
                next = new(path);
                await Task.Run(next.Load,lifetime.Token);
                lifetime.Token.ThrowIfCancellationRequested();
                if (readOnlyPreferences && File.Exists(Paths.Settings))
                    File.Move(Paths.Settings, Paths.Settings + "." + Guid.NewGuid().ToString("N") + ".backup");
                Pref.LibraryPath = next.Root;
                try { store.Save(Pref); }
                catch { Pref.LibraryPath = previous; throw; }
                readOnlyPreferences = false;
                var folders = next.Folders.Select(f => f.Id).ToHashSet();
                foreach (var profile in Profiles.Concat(Automation.Calls.Select(r => r.Profile))
                             .Concat(Automation.Schedules.Select(r => r.Profile)))
                    if (profile.FolderId.HasValue && !folders.Contains(profile.FolderId.Value)) profile.FolderId = null;
                Library = next;
                recorder = new(audio,next);
                next = null;
                storageProblem = Warning = null;
                await oldRecorder.DisposeAsync();
                old.Dispose();
                Persist();
                foreach (var message in Library.Notices) Alert(message);
            }
            finally
            {
                next?.Dispose();
                switching = false;
                ReloadCatalog();
            }
        }
    }
}
