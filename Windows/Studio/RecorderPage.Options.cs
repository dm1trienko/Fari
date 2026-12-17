using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

public sealed partial class RecorderPage
{
    private Button Browse() => ActionButton("Все записи", "fari.record.library",
        () => _session.Execute(_host.OpenLibrary), quiet: true, tint: Palette.Accent);

    private Button Folder()
    {
        string path = _host.Folders.FirstOrDefault(f => f.Id == Profile.FolderId)?.Path ?? "Без папки";
        string label = path.Length > 22 ? path.Split(" / ").Last() : path;
        var button = PopupButton(label, "fari.record.folder", Folders, Symbol.Folder, Palette.Accent);
        ((StackPanel)button.Content!).Children[1].MaxWidth = _wide ? 160 : 150;
        ToolTip.SetTip(button, path);
        button.IsEnabled = !_session.Locked;
        return button;
    }

    private Button Buffer()
    {
        var button = PopupButton("Буфер", "fari.record.buffer", BufferSetup, Symbol.Clock, Palette.Accent);
        ToolTip.SetTip(button, "Запись задним числом");
        return button;
    }

    private ToggleSwitch Transcription()
    {
        var toggle = Identify(new ToggleSwitch
        {
            IsChecked = Profile.AutoTranscribe, OnContent = "", OffContent = "", MinWidth = 0,
            IsEnabled = !_session.Locked, VerticalAlignment = VerticalAlignment.Center
        }, "fari.record.text", "Расшифровать после остановки");
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (toggle.IsChecked != Profile.AutoTranscribe)
                _session.Edit(p => p.AutoTranscribe = toggle.IsChecked == true);
        };
        ToolTip.SetTip(toggle, "Сохранить звук и создать текст после остановки");
        return toggle;
    }

    private Control CompactOptions()
    {
        var row = GridOf("*,Auto,*");
        row.Put(Folder());
        if (Phase == RecordingPhase.Idle) row.Put(Buffer(), 1);
        var text = Row(9, Txt("Расшифровать", 12, Palette.Secondary), Transcription());
        text.HorizontalAlignment = HorizontalAlignment.Right;
        row.Put(text, 2);
        return Stack(5, Rule(), row);
    }

    private Control Sidebar()
    {
        var side = Stack(_roomy ? 20 : 13);
        side.Margin = new Thickness(0, 4, 4, 0);
        void Header(string title) => side.Children.Add(Txt(title, 16, bold: true));
        Grid Setting(string name, Control action)
        {
            var line = GridOf("*,Auto", space: 5);
            line.Put(Txt(name));
            line.Put(action, 1);
            return line;
        }
        Header("Параметры");
        var qualityName = StudioRouting.Label(Profile.Quality);
        Control quality = Phase == RecordingPhase.Idle
            ? PopupButton(qualityName, "fari.record.quality", Quality, tint: Palette.Accent)
            : Identify(Txt(qualityName, 13, Palette.Secondary), "fari.record.quality", "Качество · " + qualityName);
        quality.MinHeight = 31;
        var settings = Stack(_roomy ? 9 : 4, Setting("Папка", Folder()), Setting("Качество", quality),
            Setting("Расшифровать", Transcription()));
        if (Phase == RecordingPhase.Idle) settings.Children.Add(Setting("Запись задним числом", Buffer()));
        side.Children.Add(settings);
        side.Children.Add(Rule());
        if (Phase is RecordingPhase.Recording or RecordingPhase.Paused && Status.Bookmarks.Count > 0)
        {
            Header("Закладки");
            foreach (var mark in Status.Bookmarks.TakeLast(4).Reverse())
            {
                var line = GridOf("19,*,Auto", space: 8);
                line.Put(Icon(Symbol.Bookmark, Palette.Accent));
                line.Put(Txt(string.IsNullOrWhiteSpace(mark.Title) ? "Закладка" : mark.Title), 1);
                line.Put(Txt(Clock(mark.Time), 12, Palette.Secondary), 2);
                side.Children.Add(line);
            }
            side.Children.Add(Rule());
        }
        var heading = GridOf("*,Auto");
        heading.Put(Txt("Последние записи", 16, bold: true));
        heading.Put(Browse(), 1);
        side.Children.Add(heading);
        if (_host.Recent.Count == 0) side.Children.Add(Note("Здесь появятся сохраненные записи."));
        var list = Stack(0);
        foreach (var recent in _host.Recent.Take(_roomy ? 8 : 5))
        {
            string stamp = LocalTime(recent.Date);
            string duration = Clock(recent.Duration);
            var button = ActionButton(recent.Title, $"fari.record.recent.{recent.Id}",
                () => _session.Execute(() => _host.OpenRecording(recent.Id)), quiet: true);
            var row = GridOf("*,Auto", space: 10);
            row.Put(Stack(4, Txt(recent.Title, 13, bold: true), Txt(stamp, 12, Palette.Secondary)));
            row.Put(Txt(duration, 12, Palette.Secondary), 1);
            button.Content = row;
            button.MinHeight = _roomy ? 65 : 56;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            ToolTip.SetTip(button, $"Открыть запись «{recent.Title}»");
            if (list.Children.Count > 0) list.Children.Add(Rule());
            list.Children.Add(button);
        }
        side.Children.Add(list);
        return side;
    }

    private static string LocalTime(DateTimeOffset date)
    {
        var value = date.LocalDateTime;
        var today = DateTime.Today;
        string day = value.Date == today ? "Сегодня" : value.Date == today.AddDays(-1) ? "Вчера"
            : value.ToString(value.Year == today.Year ? "d MMMM" : "d MMMM yyyy", CultureInfo.GetCultureInfo("ru-RU"));
        return $"{day}, {value:HH:mm}";
    }

    private void Presets(Button anchor)
    {
        Flyout? dialog = null;
        var choices = Stack(2);
        foreach (var preset in _host.Presets)
        {
            var row = GridOf("*,31");
            row.Put(StudioFlyouts.Option(preset.Name, $"studio.preset.{preset.Id}", () =>
            {
                dialog?.Hide();
                if (Phase == RecordingPhase.Idle) _session.Execute(() => _host.SetProfile(preset.DeepCopy()));
            }));
            row.Put(IconButton(Symbol.Close, "Удалить схему «" + preset.Name + "»", $"studio.preset.delete.{preset.Id}", () =>
            {
                dialog?.Hide();
                Dispatcher.UIThread.Post(() => StudioFlyouts.Confirm(anchor, "Удалить схему?", preset.Name, "Удалить",
                    () => _session.Execute(() => _host.DeletePreset(preset.Id))));
            }), 1);
            choices.Children.Add(row);
        }
        if (choices.Children.Count > 0) choices.Children.Add(Rule());
        choices.Children.Add(StudioFlyouts.Option("Сохранить схему…", "studio.preset.save", () =>
        {
            dialog?.Hide();
            Dispatcher.UIThread.Post(() => StudioFlyouts.Prompt(anchor, "Название схемы", "Сохранить",
                name => _session.Execute(() => _host.SavePreset(name))));
        }));
        choices.Children.Add(StudioFlyouts.Option("Виртуальный микрофон…", "studio.preset.virtual", () =>
        {
            dialog?.Hide();
            Dispatcher.UIThread.Post(OpenVirtualMic);
        }));
        var scroll = Scroll(choices);
        scroll.Width = 280;
        scroll.MaxHeight = 340;
        dialog = ShowFlyout(anchor, scroll);
    }

    private void Folders(Button anchor)
    {
        Flyout? dialog = null;
        var choices = Stack(2);
        void Add(Guid? folder, string name) => choices.Children.Add(StudioFlyouts.Option(name, $"studio.folder.{folder}", () =>
        {
            dialog?.Hide();
            _session.Edit(p => p.FolderId = folder);
        }, folder == Profile.FolderId));
        Add(null, "Без папки");
        foreach (var folder in _host.Folders) Add(folder.Id, folder.Path);
        var scroll = Scroll(choices);
        scroll.MaxHeight = 260;
        Button Create(string label, string id, Guid? parent) => StudioFlyouts.Option(label, id, () =>
        {
            dialog?.Hide();
            Dispatcher.UIThread.Post(() => StudioFlyouts.Prompt(anchor, "Название папки", "Создать",
                name => _ = _session.Run(() => _host.AddFolderAsync(name, parent))));
        });
        var content = Stack(6, scroll, Rule(), Create("Новая папка…", "studio.folder.new", null));
        if (Profile.FolderId is Guid parent && _host.Folders.FirstOrDefault(f => f.Id == parent) is { } current)
            content.Children.Add(Create($"Новая папка в «{current.Path.Split(" / ").Last()}»…", "studio.folder.child", parent));
        content.Width = 300;
        dialog = ShowFlyout(anchor, content);
    }

    private void Quality(Button anchor)
    {
        Flyout? dialog = null;
        var choices = Stack(2);
        choices.Width = 240;
        foreach (var q in Enum.GetValues<RecorderQuality>())
            choices.Children.Add(StudioFlyouts.Option(StudioRouting.Label(q), $"studio.quality.{q}", () =>
            {
                dialog?.Hide();
                if (Phase == RecordingPhase.Idle) _session.Edit(p => p.Quality = q);
            }, q == Profile.Quality));
        dialog = ShowFlyout(anchor, choices);
    }

    private void BufferSetup(Button anchor)
    {
        Flyout? dialog = null;
        var durations = new[] { 30, 120, 300, Math.Clamp(Profile.BufferSeconds, 1, 300) }.Distinct().Order().ToArray();
        var duration = Identify(new ComboBox
        {
            ItemsSource = durations.Select(d => d switch
            {
                30 => "30 секунд", 120 => "2 минуты", 300 => "5 минут", _ => Clock(d)
            }).ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(durations, Profile.BufferSeconds)),
            HorizontalAlignment = HorizontalAlignment.Stretch
        }, "studio.buffer.duration", "Длина буфера");
        duration.SelectionChanged += (_, _) =>
        {
            if (duration.SelectedIndex >= 0) _session.Edit(p => p.BufferSeconds = durations[duration.SelectedIndex]);
        };
        var enable = ActionButton("Включить буфер", "studio.buffer.enable", () =>
        {
            dialog?.Hide();
            if (Phase == RecordingPhase.Idle)
            {
                if (!durations.Contains(Profile.BufferSeconds) && duration.SelectedIndex >= 0)
                    _session.Edit(p => p.BufferSeconds = durations[duration.SelectedIndex]);
                _ = _session.Run(_host.ArmAsync);
            }
        }, primary: true);
        enable.IsEnabled = string.IsNullOrEmpty(_host.StartProblem);
        var content = Stack(12, Txt("Запись задним числом", 16, bold: true),
            Note("После включения Fari держит последний отрывок в памяти. На диск он попадет только при сохранении. При отключении буфер очищается."),
            duration, enable);
        content.Width = 300;
        dialog = ShowFlyout(anchor, content);
    }

    private void Settings(Button anchor)
    {
        Flyout? popup = null;
        var quality = Identify(new ComboBox
        {
            ItemsSource = Enum.GetValues<RecorderQuality>().Select(StudioRouting.Label).ToArray(),
            SelectedIndex = (int)Profile.Quality, IsEnabled = Phase == RecordingPhase.Idle,
            HorizontalAlignment = HorizontalAlignment.Stretch
        }, "studio.settings.quality", "Качество записи");
        quality.SelectionChanged += (_, _) =>
        {
            if (quality.SelectedIndex >= 0 && Phase == RecordingPhase.Idle)
                _session.Edit(p => p.Quality = (RecorderQuality)quality.SelectedIndex);
        };
        var smart = Identify(new CheckBox
        {
            Content = "Название по тексту", IsChecked = Profile.SmartName, IsEnabled = Profile.AutoTranscribe && !_session.Locked
        }, "studio.settings.smart", "Название по тексту");
        smart.IsCheckedChanged += (_, _) => _session.Edit(p => p.SmartName = smart.IsChecked == true);
        var fallback = Identify(new CheckBox
        {
            Content = "Запасной системный микрофон", IsChecked = Profile.FallbackMic, IsEnabled = !_session.Locked
        }, "studio.settings.fallback", "Запасной системный микрофон");
        fallback.IsCheckedChanged += (_, _) => _session.Edit(p => p.FallbackMic = fallback.IsChecked == true);
        var monitor = ActionButton("Передавать звук без записи", "studio.monitor", () =>
        {
            popup?.Hide();
            if (Phase == RecordingPhase.Idle) _ = _session.Run(_host.MonitorAsync);
        });
        monitor.IsEnabled = Phase == RecordingPhase.Idle && Profile.Sources.Any(s => !s.Muted && s.OutputUids.Count > 0);
        var content = Stack(9, Txt("Параметры записи", 16, bold: true), quality,
            Note("Каждый источник сохраняется отдельно. Во время записи на час звука одной дорожки нужно примерно 346 МБ."),
            smart, fallback, Note("При отключении внешнего микрофона Fari попробует перейти на микрофон по умолчанию."),
            Rule(), monitor, ActionButton("Виртуальный микрофон…", "studio.virtual", () =>
            {
                popup?.Hide();
                Dispatcher.UIThread.Post(OpenVirtualMic);
            }, Symbol.Cable));
        content.Width = 328;
        popup = ShowFlyout(anchor, content);
    }

    private void OpenVirtualMic()
    {
        if (TopLevel.GetTopLevel(this) is not Window parent || _host.VirtualMicActive) return;
        var dialog = new RecorderVirtualMicWindow(_host);
        _ = _session.Run(() => dialog.ShowDialog(parent));
    }
}
