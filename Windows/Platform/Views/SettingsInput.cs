using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using static Fari.StudioVisuals;

namespace Fari;

public sealed partial class SettingsPage
{
    // Do not replace a dragged slider or a focused button on gain updates.
    private sealed record GeneralState(AppThemeMode Theme, bool Tray, DictationStorage Storage,
        TranscriptStyle Style, string Source, bool Wide);
    private GeneralState? generalState;
    private Window? inputOwner;
    private CancellationTokenSource? inputCheck;
    private Slider? gain;
    private Button? chooseSource, checkButton;
    private TextBlock? checkLabel;
    private ProgressBar? meter;
    private bool readyForLevels, syncingGain;
    private float lastLevel;

    private void OwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (inputCheck == null || inputOwner == null) return;
        if ((e.Property == IsVisibleProperty && !inputOwner.IsVisible) ||
            (e.Property == Window.WindowStateProperty && inputOwner.WindowState == WindowState.Minimized))
            StopInputCheck();
    }

    private Control InputPanel()
    {
        var row = GridOf("*,Auto", space: 14);
        var name = host.DictationSourceName;
        var source = Identify(Txt(name, 13, bold: true), Prefix + "input.name", name);
        ToolTip.SetTip(source, name);
        row.Put(source);
        chooseSource = row.Put(Action("Выбрать", "input.source", host.OpenDictationSource), 1);

        var sensitivity = GridOf("Auto,*,Auto", space: 12);
        sensitivity.Put(Txt("Чувствительность"));
        gain = sensitivity.Put(Identify(new Slider
        {
            Minimum = 0, Maximum = 200, SmallChange = 1, LargeChange = 10, TickFrequency = 1,
            IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center
        }, Prefix + "input.gain", "Чувствительность диктовки в процентах"), 1);
        var percent = sensitivity.Put(ActionButton("", Prefix + "input.reset", () =>
        {
            if (gain != null) gain.Value = 100;
        }, quiet: true), 2);
        percent.Width = 58;
        percent.Padding = default;
        ToolTip.SetTip(percent, "Вернуть 100 %");
        void ShowPercent()
        {
            string value = $"{Math.Round(gain.Value)} %";
            percent.Content = Txt(value, 12, Fari.Theme.Secondary);
            AutomationProperties.SetName(percent, $"Чувствительность {value}. Вернуть 100 %.");
        }
        gain.ValueChanged += (_, e) =>
        {
            ShowPercent();
            if (syncingGain) return;
            try { host.DictationGain = Math.Round(e.NewValue) / 100; }
            catch (Exception ex) { ShowError(ex.Message); SyncGain(); }
        };
        SyncGain();
        ShowPercent();

        var preview = GridOf("*,Auto", space: 14);
        checkLabel = Identify(Note(""), Prefix + "input.state", "Состояние проверки");
        meter = Identify(new ProgressBar
        {
            Minimum = 0, Maximum = 1, Height = 6, Foreground = Fari.Theme.Accent, Background = Fari.Theme.Raised
        }, Prefix + "input.level", "Уровень звука");
        var level = preview.Put(Stack(5, checkLabel, meter));
        level.VerticalAlignment = VerticalAlignment.Center;
        checkButton = preview.Put(ActionButton("", Prefix + "input.check", () =>
        {
            if (inputCheck != null) StopInputCheck();
            else _ = CheckInputAsync();
        }), 1);
        UpdateCheck();
        return Group("Вход диктовки", Stack(8, row, sensitivity, Rule(), preview));
    }

    private void SyncGain()
    {
        if (gain == null) return;
        syncingGain = true;
        try { gain.Value = Math.Round(Math.Clamp(host.DictationGain, 0, 2) * 100); }
        finally { syncingGain = false; }
    }

    private void UpdateCheck()
    {
        if (checkLabel == null || meter == null || checkButton == null || chooseSource == null) return;
        bool active = inputCheck != null;
        bool stopping = inputCheck?.IsCancellationRequested == true;
        string state = !active ? "До 12 секунд, без сохранения" : stopping ? "Останавливаю…"
            : readyForLevels ? "Проверка…" : "Подключаю…";
        checkLabel.Text = state;
        AutomationProperties.SetName(checkLabel, state);
        meter.IsVisible = active && readyForLevels;
        meter.Value = lastLevel;
        chooseSource.IsEnabled = !active;
        string label = active ? "Остановить" : "Проверить звук";
        checkButton.Content = Txt(label);
        checkButton.IsEnabled = !stopping;
        AutomationProperties.SetName(checkButton, label);
    }

    private void StopInputCheck()
    {
        if (inputCheck == null || inputCheck.IsCancellationRequested) return;
        inputCheck.Cancel();
        UpdateCheck();
    }

    private async Task CheckInputAsync()
    {
        if (!attached || section != Section.General || inputCheck != null) return;
        ShowError(null);
        using var session = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        inputCheck = session;
        readyForLevels = false;
        lastLevel = 0;
        UpdateCheck();
        try
        {
            await host.CheckDictationInputAsync(new InputProgress(value =>
            {
                if (session != inputCheck || session.IsCancellationRequested || !attached) return;
                lastLevel = float.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
                if (!readyForLevels)
                {
                    readyForLevels = true;
                    UpdateCheck();
                }
                else if (meter != null) meter.Value = lastLevel;
            }), session.Token);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (Exception ex) { if (attached && !session.IsCancellationRequested) ShowError(ex.Message); }
        finally
        {
            inputCheck = null;
            lastLevel = 0;
            readyForLevels = false;
            UpdateCheck();
        }
    }

    private sealed class InputProgress(Action<float> update) : IProgress<float>
    {
        private int queued;
        private float latest;
        public void Report(float value)
        {
            Volatile.Write(ref latest, value);
            if (Interlocked.Exchange(ref queued, 1) != 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref queued, 0);
                update(Volatile.Read(ref latest));
            }, DispatcherPriority.Background);
        }
    }

    private Control DictationStoragePanel()
    {
        var mode = host.DictationStorage;
        var selector = Segments(Prefix + "audio", ["До расшифровки", "Всегда", "Только текст"],
            (int)mode, index => Perform(() => host.DictationStorage = (DictationStorage)index));
        string detail = mode switch
        {
            DictationStorage.Always => "Аудио останется в истории. При сбое можно заново распознать диктовку.",
            DictationStorage.TextOnly => "В истории останется только текст. При сбое аудио для восстановления не будет.",
            _ => "После сохранения текста Fari удалит временное аудио. При сбое файл останется для восстановления."
        };
        return Group("Аудио диктовок", Stack(9, selector, Note(detail)));
    }
}
