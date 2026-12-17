using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Fari.Tests;

public static class SettingsTests
{
    internal sealed class Host : ISettingsHost
    {
        public AppThemeMode ThemeMode { get; set; }
        public string Model { get; set; } = "tiny";
        public DictationStorage DictationStorage { get; set; }
        public string DictationSourceName { get; private set; } = "Системный микрофон";
        public double DictationGain
        {
            get => sensitivity;
            set { sensitivity = value; SettingsChanged?.Invoke(); }
        }
        private double sensitivity = 1;
        public void OpenDictationSource()
        {
            Actions.Add("source");
            DictationSourceName = "Тестовое приложение";
            SettingsChanged?.Invoke();
        }
        internal IProgress<float>? Sample;
        internal CancellationToken CheckToken;
        internal bool FailCheck;
        public Task CheckDictationInputAsync(IProgress<float> level, CancellationToken ct)
        {
            Actions.Add("test");
            if (FailCheck) throw new InvalidOperationException("Тестовый вход недоступен.");
            Sample = level;
            CheckToken = ct;
            var ended = new TaskCompletionSource();
            ct.Register(() => ended.TrySetCanceled(ct));
            return ended.Task;
        }
        public bool CloseToTray { get; set; } = true;
        public bool AutoSpeakers { get; set; }
        public AutomationSettings Automation { get; } = new();
        public StyleProfile Style { get; } = new();
        private readonly List<string> available = ["tiny"];
        public IReadOnlyList<string> AvailableModels => available;
        public bool SpeakersInstalled { get; private set; }
        public string LibraryPath => @"C:\Music\Fari\Мои записи";
        public long? LibraryBytes => 1_546_021_804;
        public long? FreeBytes => 101_910_129_077;
        public event Action? SettingsChanged;
        internal readonly List<string> Actions = [];
        internal bool Delay, Cancelled;
        public async Task InstallModelAsync(string model, IProgress<double> progress, CancellationToken ct)
        {
            Actions.Add("install." + model);
            progress.Report(.5);
            if (Delay)
            {
                ct.Register(() => Cancelled = true);
                await Task.Delay(-1, ct);
            }
            if (model == "speakers") SpeakersInstalled = true; else available.Add(model);
            progress.Report(1);
            SettingsChanged?.Invoke();
        }
        public Task RemoveModelAsync(string model, CancellationToken ct)
        {
            Actions.Add("remove." + model);
            if (model == "speakers") { SpeakersInstalled = false; AutoSpeakers = false; }
            else available.Remove(model);
            if (model == Model) Model = "tiny";
            SettingsChanged?.Invoke();
            return Task.CompletedTask;
        }
        public Task ChooseLibraryAsync(bool copy)
        {
            Actions.Add(copy ? "copy" : "choose");
            return Task.CompletedTask;
        }
        public void RevealLibrary() => Actions.Add("reveal");
        public void OpenCleanup() => Actions.Add("cleanup");
        public void OpenStyles() => Actions.Add("styles");
        public void OpenAutomation() => Actions.Add("rules");
    }

    private static void Check(bool success, string issue)
    {
        if (!success) throw new InvalidOperationException("Settings: " + issue);
    }

    public static void Run()
    {
        var host = new Host();
        var page = new SettingsPage(host);
        var window = new Window { Content = page, Width = 760, Height = 475 };
        window.Show();
        void Flush()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
        T Find<T>(string id) where T : Control => page.GetVisualDescendants().OfType<T>()
            .Single(x => AutomationProperties.GetAutomationId(x) == "fari.settings." + id);
        void Click(string id)
        {
            var b = Find<Button>(id);
            Check(b.IsEffectivelyEnabled, "disabled " + id);
            b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush();
        }
        void Toggle(string id, bool value)
        {
            Find<ToggleSwitch>(id).IsChecked = value;
            Flush();
        }
        try
        {
            Flush();
            Check(host.Actions.Count == 0, "passive startup");
            Check(Find<TextBlock>("version").Text == "Fari  " + typeof(SettingsPage).Assembly.GetName().Version?.ToString(3),
                "version from app assembly");
            Check(Find<TextBlock>("input.name").Text == host.DictationSourceName, "selected source");
            Click("input.source");
            Check(Find<TextBlock>("input.name").Text == "Тестовое приложение", "source refresh");
            var slider = Find<Slider>("input.gain");
            Check(slider.Value == 100, "unity gain");
            slider.Value = 220;
            Flush();
            Check(host.DictationGain == 2 && ReferenceEquals(slider, Find<Slider>("input.gain")), "clamp and keep dragged slider");
            slider.Value = -1;
            Flush();
            Check(host.DictationGain == 0, "gain minimum");
            Click("input.reset");
            Check(host.DictationGain == 1, "reset gain");
            Check(host.Actions.SequenceEqual(["source"]), "manual gain edits never start input");
            Click("input.check");
            Check(host.CheckToken.CanBeCanceled && Find<TextBlock>("input.state").Text == "Подключаю…" &&
                !Find<Button>("input.source").IsEnabled, "explicit check and connecting");
            var late = host.Sample!;
            late.Report(.75f);
            Flush();
            Check(Find<TextBlock>("input.state").Text == "Проверка…" && Find<ProgressBar>("input.level").Value == .75,
                "active level");
            late.Report(2f);
            Flush();
            Check(Find<ProgressBar>("input.level").Value == 1, "clamp meter");
            Click("input.check");
            Check(host.CheckToken.IsCancellationRequested && !Find<ProgressBar>("input.level").IsVisible, "stop input");
            Click("input.check");
            late.Report(.9f);
            Flush();
            Check(Find<TextBlock>("input.state").Text == "Подключаю…", "ignore old samples");
            Click("nav.Storage");
            Check(host.CheckToken.IsCancellationRequested, "stop on navigation");
            Click("nav.General");
            host.FailCheck = true;
            Click("input.check");
            Check(Find<TextBlock>("notice").Text == "Тестовый вход недоступен." &&
                Find<Button>("input.source").IsEnabled, "failed input cleanup");
            host.FailCheck = false;
            host.Actions.Clear();
            Click("theme.2");
            Click("audio.2");
            Check(host.DictationStorage == DictationStorage.TextOnly, "text-only");
            Click("audio.0");
            Check(host.DictationStorage == DictationStorage.UntilTranscript, "until successful transcript");
            Click("audio.1");
            Toggle("tray", false);
            Check(host.ThemeMode == AppThemeMode.Dark && host.DictationStorage == DictationStorage.Always && !host.CloseToTray, "preferences");
            if (TranscriptModels.TinyOnly)
                Check(!page.GetVisualDescendants().OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "fari.settings.styles"),
                    "x86 exposed the editor download");
            else Click("styles");
            Click("nav.Automation");
            Click("rules");
            Click("nav.Storage");
            Check(Find<SelectableTextBlock>("path").Text == host.LibraryPath, "library path");
            foreach (var id in new[] { "reveal", "choose", "copy", "cleanup" }) Click(id);
            Check(host.Actions.SequenceEqual(TranscriptModels.TinyOnly
                ? ["rules", "reveal", "choose", "copy", "cleanup"]
                : ["styles", "rules", "reveal", "choose", "copy", "cleanup"]), "host-only operations");
            Check(SettingsPage.SizeText(null) == "Уточняется" && SettingsPage.SizeText(0) == "0 Б" &&
                SettingsPage.SizeText(1_000_000_000) == "1 ГБ", "storage sizes");
            page.OpenRecognition();
            Flush();
            if (TranscriptModels.TinyOnly)
            {
                foreach (var width in new[] { 760, 2600 })
                {
                    window.Width = width;
                    Flush();
                    var ids = page.GetVisualDescendants().OfType<Control>()
                        .Select(c => AutomationProperties.GetAutomationId(c) ?? "");
                    Check(!ids.Any(id => id.StartsWith("fari.settings.install.") || id.StartsWith("fari.settings.remove.") ||
                        id is "fari.settings.speakers.auto" or "fari.settings.visualCpp"), "x64 controls on x86");
                    var text = page.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "");
                    Check(text.Any(t => t.Contains("tinyASR")) && !text.Any(t => t.Contains("GigaAM") || t.Contains("голосов")),
                        "x86 model panel did not show only tinyASR");
                }
                Click("nav.General");
            }
            else
            {
                Check(!Find<ToggleSwitch>("speakers.auto").IsEnabled, "no diarization without model");
                Click("install.giga");
                Click("select.giga");
                Check(host.Model == "giga", "selected downloaded model");
                Click("remove.giga");
                Check(host.Model == "tiny", "host confirmed removal");
                Click("install.speakers");
                Toggle("speakers.auto", true);
                Check(host.AutoSpeakers, "speaker opt-in");
                window.Width = 2600;
                window.Height = 855;
                Flush();
                Click("remove.speakers");
                Check(!host.AutoSpeakers, "speaker removal");
                host.Delay = true;
                Click("install.gigaMultilingual");
                Check(Find<ProgressBar>("progress").Value == .5, "download progress");
                Click("nav.General");
                Click("cancel");
                Check(host.Cancelled && !host.AvailableModels.Contains("gigaMultilingual"), "cancel while navigating");
            }
            Click("input.check");
            window.Hide();
            Flush();
            Check(host.CheckToken.IsCancellationRequested, "stop when window goes to tray");
            window.Show();
            Flush();
            Click("input.check");
            Check(!host.CheckToken.IsCancellationRequested, "new explicit check after restoring window");
            window.Content = null;
            Flush();
            Check(host.CheckToken.IsCancellationRequested, "stop when settings leave the window");
        }
        finally { window.Close(); }
    }
}
