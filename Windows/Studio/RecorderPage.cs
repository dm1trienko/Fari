using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

public sealed partial class RecorderPage : UserControl
{
    private readonly StudioSession _session;
    private readonly IStudioHost _host;
    private readonly Dictionary<Guid, StudioInputStrip> _tracks = new();
    private Grid _workspace = null!;
    private Grid _sidebar = null!;
    private Grid _notice = null!;
    private TextBlock _error = null!;
    private TextBlock _hint = null!;
    private TextBlock _state = null!;
    private StudioClock _clock = null!;
    private StudioMeter? _virtualMeter;
    private ScrollViewer _sources = null!;
    private Button? _start;
    private Button? _clip;
    private string? _structure;
    private bool _wide;
    private bool _compact;
    private bool _roomy;
    private RecorderProfile Profile => _host.Profile;
    private RecordingStatus Status => _host.Status;
    private RecordingPhase Phase => Status.Phase;

    public RecorderPage(IStudioHost host)
    {
        _host = host;
        _session = new(host);
        _session.Changed += Refresh;
        AttachedToVisualTree += (_, _) =>
        {
            _host.Changed += Refresh;
            Palette.Changed += Rebuild;
            Rebuild();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _host.Changed -= Refresh;
            Palette.Changed -= Rebuild;
        };
        SizeChanged += (_, _) => Refresh();
        Refresh();
    }

    private void Rebuild() { _structure = null; Refresh(); }

    // Only structural changes replace controls. Level ticks, gain and mute changes
    // must not steal focus or interrupt a slider or an open effects editor.
    private void Refresh()
    {
        _session.UpdatePeaks();
        _wide = Bounds.Width >= 976 && Bounds.Height >= 475;
        _compact = Bounds.Height < 550;
        _roomy = Bounds.Width >= 1330 && Bounds.Height >= 660;
        string key = $"{_host.VirtualMicActive}/{_wide}/{_compact}/{_roomy}/{Profile.Mode}/{Profile.Name}/{Phase}/{Profile.FolderId}/" +
            $"{Profile.Quality}/{Profile.AutoTranscribe}/{Status.Bookmarks.Count}/{_host.Devices.ProcessLoopback}/" +
            (_host.VirtualMicActive ? string.Join(',', _host.Devices.Outputs.Concat(_host.Devices.Inputs)
                .Select(d => (d.Uid, d.Name, d.IsVirtual))) : "") +
            string.Join(',', Profile.Sources.Select(s => s.Id)) + "/" +
            string.Join(',', _host.Recent.Take(8).Select(i => (i.Id, i.Title))) + "/" +
            _host.Folders.FirstOrDefault(f => f.Id == Profile.FolderId)?.Path;
        if (_structure != key)
        {
            var previous = _tracks.Keys.ToArray();
            _structure = key;
            Build();
            if (previous.Length > 0 && _tracks.Count > previous.Length)
                Dispatcher.UIThread.Post(() => _sources.ScrollToEnd(), DispatcherPriority.Loaded);
        }
        foreach (var source in Profile.Sources)
            if (_tracks.TryGetValue(source.Id, out var track)) track.Update(source);
        string? warning = _session.Warning;
        _notice.IsVisible = !string.IsNullOrWhiteSpace(warning);
        _error.Text = warning ?? "";
        _clock.Update(Phase == RecordingPhase.Buffering ? Status.Buffered : Status.Elapsed, Phase != RecordingPhase.Idle);
        string? routeIssue = StudioRouting.VirtualDeviceIssue(_host);
        _state.Text = routeIssue ?? StateText();
        _state.IsVisible = !string.IsNullOrEmpty(_state.Text);
        _state.Foreground = routeIssue != null || Status.Levels.Any(l => l.Fault) ||
            _host.VirtualMicActive && Status.Warning != null ? Palette.Error : Palette.Secondary;
        ToolTip.SetTip(_state, _state.Text);
        if (_host.VirtualMicActive)
        {
            _virtualMeter?.Update();
            return;
        }
        string? problem = _host.StartProblem;
        if (_start != null) _start.IsEnabled = string.IsNullOrEmpty(problem);
        if (_clip != null) _clip.IsEnabled = string.IsNullOrEmpty(problem) && Status.Buffered > 0.1;
        bool directMic = Profile.Sources.Any(s => s.Kind == RecorderSourceKind.Microphone && !s.Muted && s.Record);
        bool hasCall = Profile.Mode == RecorderMode.Conversation || Profile.Sources.Any(s => s.Kind != RecorderSourceKind.Microphone);
        string help = hasCall && directMic
            ? "Выключение микрофона в звонке не выключает его в Fari."
            : _wide ? "" : "Звук остается в библиотеке после расшифровки.";
        string? hint = _start != null ? problem : null;
        if (string.IsNullOrWhiteSpace(hint) && Phase == RecordingPhase.Idle &&
            Profile.Sources.FirstOrDefault(s => s.Kind == RecorderSourceKind.Microphone && s.Record &&
                StudioInputStrip.Missing(_session, s)) is { } missing)
        {
            bool fallback = Profile.FallbackMic && missing.Uid != null &&
                _host.Devices.Inputs.Any(d => d.IsDefault && !d.IsVirtual) &&
                Profile.Sources.Count(s => s.Kind == RecorderSourceKind.Microphone && !s.Muted) == 1;
            hint = fallback ? "Выбранный микрофон недоступен. Fari попробует системный микрофон."
                : "Подключи микрофон или выбери другой в источниках.";
        }
        if (string.IsNullOrWhiteSpace(hint) && Profile.AutoTranscribe && !Profile.Sources.Any(s => s.Record && s.Transcribe && !s.Muted))
            hint = "Для расшифровки выбери дорожку в микшере.";
        _hint.Text = string.IsNullOrWhiteSpace(hint) ? help : hint;
        _hint.Foreground = string.IsNullOrWhiteSpace(hint) ? Palette.Secondary : Palette.Error;
        ToolTip.SetTip(_hint, _hint.Text);
        AutomationProperties.SetName(_hint, _hint.Text);
        ResizeContent();
    }

    private void ResizeContent()
    {
        if (_host.VirtualMicActive) return;
        if (_wide) _sidebar.Width = Math.Clamp(Bounds.Width * 0.31, 321, 595);
        double height = _workspace.Bounds.Height > 0 ? _workspace.Bounds.Height : Bounds.Height - 54;
        double reserve = _wide ? 315 : _compact ? 270 : 307;
        _sources.MaxHeight = Math.Max(1, Math.Floor((height - reserve) / 58)) * 58;
    }

    private string StateText()
    {
        if (_host.VirtualMicActive)
        {
            if (Phase == RecordingPhase.Stopping) return "Останавливаю передачу…";
            if (Phase != RecordingPhase.Monitoring) return "Подключаю микрофон…";
            var state = Status.Levels.FirstOrDefault();
            if (state?.Fault == true) return state.Detail;
            if (Status.Warning != null) return "Проверь передачу звука";
            return state?.Silent == true ? "Ожидает звук · без записи" : "Передача голоса без записи";
        }
        if (Phase == RecordingPhase.Recording)
        {
            int total = Profile.Sources.Count(s => s.Record && !s.Muted);
            int healthy = Profile.Sources.Count(s => s.Record && !s.Muted && Status.Levels.Any(l => l.Id == s.Id && !l.Fault && !l.Silent));
            return $"Идет запись   ·   Со звуком {healthy} из {total}   ·   Сохранено {Clock(Status.Saved)}";
        }
        return Phase switch
        {
            RecordingPhase.Buffering => $"Буфер в памяти   ·   последние {Clock(Profile.BufferSeconds)}",
            RecordingPhase.Paused => "Запись приостановлена",
            RecordingPhase.Monitoring => "Передача звука без записи на диск",
            _ => ""
        };
    }

    private Grid RecordingHeader()
    {
        var header = GridOf("Auto,Auto,*,Auto,Auto,Auto", space: 10);
        header.Put(Txt("Запись", 28, bold: true));
        if (Phase == RecordingPhase.Idle)
            header.Put(PopupButton("Схемы", "fari.record.presets", Presets, Symbol.App, Palette.Secondary), 1);
        header.Put(ActionButton("Микшер", "fari.record.mixer", OpenMixer, Symbol.Mix, quiet: true), 3)
            .IsEnabled = !_session.Locked;
        header.Put(ActionButton("Автоматизация", "fari.record.automation",
            () => _session.Execute(_host.OpenAutomation), Symbol.Clock, quiet: true), 4);
        var options = PopupButton("Параметры записи", "fari.record.options", Settings);
        options.Content = Icon(Symbol.Menu);
        ToolTip.SetTip(options, "Параметры записи");
        header.Put(options, 5);
        return header;
    }

    private void Build()
    {
        _tracks.Clear();
        _virtualMeter = null;
        _start = null;
        _clip = null;
        Background = Palette.Base;
        Foreground = Palette.Ink;
        var root = GridOf("*", "Auto,Auto,*");
        root.Put(_host.VirtualMicActive ? (Control)Txt("Виртуальный микрофон", 28, bold: true) : RecordingHeader());
        _notice = root.Put(GridOf("20,*,32", space: 7), row: 1);
        _notice.Margin = new Thickness(0, 7, 0, 0);
        _notice.Put(Icon(Symbol.Warning, Palette.Error));
        _error = _notice.Put(Note(""), 1);
        _error.MaxLines = 2;
        _notice.Put(IconButton(Symbol.Close, "Скрыть сообщение", "fari.record.dismiss", _session.Dismiss), 2);

        if (_host.VirtualMicActive)
        {
            _workspace = root.Put(VirtualRoute(), row: 2);
            Content = root;
            return;
        }
        _workspace = root.Put(GridOf("*,Auto"), row: 2);
        _workspace.Margin = new Thickness(0, _compact ? 8 : 15, 0, 0);
        _workspace.SizeChanged += (_, _) => ResizeContent();
        var primary = _workspace.Put(GridOf("*", "*,Auto,Auto", _compact ? 8 : 13));
        primary.MaxWidth = 1330;
        primary.MaxHeight = Math.Max(875, 765 + Profile.Sources.Count * 58);
        if (_wide)
        {
            double gap = _roomy ? 34 : 23;
            primary.Margin = new Thickness(0, 0, gap, 0);
            _sidebar = _workspace.Put(GridOf("1,*", space: gap), 1);
            _sidebar.Put(new Border { Background = Palette.Border });
            _sidebar.Put(Scroll(Sidebar()), 1);
        }

        var transport = primary.Put(GridOf("*", "Auto,*,Auto,Auto", _compact ? 5 : 12));
        transport.MaxHeight = 709;
        if (Phase == RecordingPhase.Idle)
        {
            var modes = Enum.GetValues<RecorderMode>();
            var picker = Segments("fari.record.mode", modes.Select(StudioRouting.Label).ToArray(),
                Array.IndexOf(modes, Profile.Mode), i => _session.Execute(() => _host.UseMode(modes[i])));
            picker.Width = 332;
            transport.Put(picker);
        }
        else
        {
            var mode = Txt(string.IsNullOrWhiteSpace(Profile.Name) ? StudioRouting.Label(Profile.Mode) : Profile.Name,
                13, Palette.Secondary, true);
            mode.HorizontalAlignment = HorizontalAlignment.Center;
            transport.Put(mode);
        }
        _clock = transport.Put(new StudioClock(Phase), row: 1);
        _state = transport.Put(Txt("", 12, Palette.Secondary, true), row: 2);
        _state.HorizontalAlignment = HorizontalAlignment.Center;
        transport.Put(TransportButtons(), row: 3);

        var inputs = GridOf("*", "Auto,Auto,Auto", _compact ? 3 : 7);
        var title = inputs.Put(GridOf("*,Auto,Auto",space:8));
        title.Put(Txt("Источники", 16, bold: true));
        if (Phase == RecordingPhase.Idle && Profile.Sources.Count > 0)
            title.Put(ActionButton("Проверить звук","fari.record.check",() =>
            {
                if (TopLevel.GetTopLevel(this) is Window parent)
                    _ = _session.Run(() => new SourceCheckWindow(_host).ShowDialog(parent));
            },Symbol.Wave,quiet:true,tint:Palette.Secondary),1);
        var add = title.Put(PopupButton("Добавить источник", "fari.record.add",
            b => StudioFlyouts.Sources(b, _session), Symbol.Add, Palette.Accent), 2);
        add.IsEnabled = !_session.Locked;
        var list = Stack(0);
        foreach (var input in Profile.Sources)
        {
            if (list.Children.Count > 0) list.Children.Add(Rule());
            var strip = new StudioInputStrip(_session, input);
            _tracks[input.Id] = strip;
            list.Children.Add(strip);
        }
        bool apps = _host.Devices.ProcessLoopback;
        if (Profile.Sources.Count == 0)
            list.Children.Add(Note(apps ? "Выбери микрофон, приложение или звук компьютера."
                : "Выбери микрофон или звук компьютера."));
        else if (Profile.Mode == RecorderMode.Conversation && Profile.Sources.All(s => s.Kind == RecorderSourceKind.Microphone))
        {
            var missing = PopupButton(apps ? "Выбрать приложение разговора" : "Выбрать звук компьютера",
                "fari.record.chooseApp", b => StudioFlyouts.Sources(b, _session),
                apps ? Symbol.App : Symbol.Speaker, Palette.Accent);
            missing.HorizontalAlignment = HorizontalAlignment.Center;
            list.Children.Add(missing);
        }
        _sources = inputs.Put(Scroll(list), row: 1);
        if (!_wide) inputs.Put(CompactOptions(), row: 2);
        primary.Put(Surface(inputs, _compact ? 11 : 16), row: 1);
        var bottom = primary.Put(GridOf("*,Auto", space: 6), row: 2);
        _hint = bottom.Put(Identify(Txt("", 12, Palette.Secondary), "fari.record.hint", "Состояние записи"));
        if (!_wide) bottom.Put(Browse(), 1);
        Content = root;
    }

    // A temporary monitor has no recording destinations, recording shortcuts,
    // input substitutions or arbitrary device routing while the call is live.
    private Grid VirtualRoute()
    {
        var grid = GridOf("*", "*,Auto,Auto,Auto,Auto", _compact ? 8 : 13);
        grid.Margin = new Thickness(0, 15, 0, 0);
        grid.MaxWidth = 825;
        grid.MaxHeight = 760;
        _clock = grid.Put(new StudioClock(RecordingPhase.Monitoring));
        _state = grid.Put(Txt("", 13, Palette.Secondary, true), row: 1);
        _state.HorizontalAlignment = HorizontalAlignment.Center;
        var stop = grid.Put(ActionButton("Остановить передачу", "fari.record.stop",
            () => _ = _session.Run(_host.StopAsync), Symbol.Stop, primary: true), row: 2);
        stop.HorizontalAlignment = HorizontalAlignment.Center;
        stop.IsEnabled = Phase != RecordingPhase.Stopping;
        string help = "В звонке выбери парный вход кабеля. После остановки Fari вернет прежнюю схему.";
        var mic = Profile.Sources.FirstOrDefault();
        if (mic != null)
        {
            var destination = _host.Devices.Outputs.FirstOrDefault(d => d.IsVirtual &&
                StudioRouting.Same(mic.OutputUids.FirstOrDefault(), d.Uid));
            help = RecorderVirtualMicWindow.Instructions(_host.Devices, destination);
            var path = GridOf("*,Auto,*,Auto,*", space: 14);
            void Step(Symbol symbol, string label, int column)
            {
                var cell = GridOf("18,*", space: 8);
                cell.Put(Icon(symbol, Palette.Accent));
                var text = cell.Put(Txt(label, 13, bold: true), 1);
                ToolTip.SetTip(text, label);
                path.Put(cell, column);
            }
            Step(Symbol.Mic, mic.Name, 0);
            path.Put(Txt("→", 16, Palette.Muted), 1);
            Step(Symbol.Sliders, mic.Effects.Enabled ? "Чистая речь" : "Без обработки", 2);
            path.Put(Txt("→", 16, Palette.Muted), 3);
            Step(Symbol.Cable, destination?.Name ?? "Кабель отключен", 4);
            _virtualMeter = Identify(new StudioMeter(_session.Peaks(mic.Id)) { Height = 34 },
                "studio.virtual.meter", "Уровень микрофона");
            grid.Put(Surface(Stack(12, path, _virtualMeter)), row: 3);
        }
        _hint = grid.Put(Note(help), row: 4);
        _hint.HorizontalAlignment = HorizontalAlignment.Center;
        return grid;
    }

    private StackPanel TransportButtons()
    {
        var buttons = Row(13);
        buttons.HorizontalAlignment = HorizontalAlignment.Center;
        if (Phase is RecordingPhase.Recording or RecordingPhase.Paused)
        {
            string mark = Status.Bookmarks.Count == 0 ? "Закладка" : $"Закладки · {Status.Bookmarks.Count}";
            var left = new Border { Width = 152, Child = ActionButton(mark, "fari.record.mark",
                () => _session.Execute(_host.Mark), Symbol.Bookmark) };
            left.Child!.HorizontalAlignment = HorizontalAlignment.Right;
            buttons.Children.Add(left);
            buttons.Children.Add(ActionButton("Завершить", "fari.record.finish",
                () => _ = _session.Run(_host.StopAsync), Symbol.Stop, primary: true));
            buttons.Children.Add(new Border { Width = 152, Child = ActionButton(Phase == RecordingPhase.Paused
                ? "Продолжить" : "Пауза", "fari.record.pause", () => _ = _session.Run(_host.PauseAsync),
                Phase == RecordingPhase.Paused ? Symbol.Resume : Symbol.Pause) });
        }
        else if (_session.Locked)
        {
            buttons.Children.Add(Txt(Phase == RecordingPhase.Starting ? "Подключение источников…" : "Сохранение записи…"));
            if (Phase == RecordingPhase.Starting) buttons.Children.Add(ActionButton("Отмена", "fari.record.cancel",
                () => _ = _session.Run(_host.StopAsync)));
        }
        else
        {
            bool buffer = Phase == RecordingPhase.Buffering;
            if (Phase != RecordingPhase.Idle) buttons.Children.Add(ActionButton(buffer ? "Выключить буфер" : "Остановить вывод",
                "fari.record.stop", () => _ = _session.Run(_host.StopAsync)));
            _start = ActionButton(buffer ? "Сохранить и продолжить" : "Начать запись", "fari.record.start",
                () => _ = _session.Run(() => _host.StartAsync()), Symbol.Record, primary: true);
            if (_roomy) { _start.MinWidth = 190; _start.MinHeight = 44; }
            buttons.Children.Add(_start);
            if (buffer)
            {
                _clip = ActionButton("Сохранить отрывок", "fari.record.clip", () => _ = _session.Run(() => _host.StartAsync(true)));
                buttons.Children.Add(_clip);
            }
        }
        return buttons;
    }

    private void OpenMixer()
    {
        if (TopLevel.GetTopLevel(this) is not Window parent) return;
        _ = _session.Run(_host.RefreshDevicesAsync);
        var editor = new RecorderMixer(_host);
        var window = new Window
        {
            Title = "Микшер · Fari", Content = editor, Width = 858, Height = 550, MinWidth = 735, MinHeight = 435,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Palette.Base, ShowInTaskbar = false
        };
        editor.CloseRequested += window.Close;
        _ = _session.Run(() => window.ShowDialog(parent));
    }
}

internal sealed class StudioClock : Decorator
{
    private readonly TextBlock _label = Txt("00:00");
    private readonly string _caption;
    private int _second = -1;

    internal static string Caption(RecordingPhase phase) => phase switch
    {
        RecordingPhase.Monitoring => "Время передачи",
        RecordingPhase.Buffering => "Длительность буфера",
        _ => "Время записи"
    };

    internal StudioClock(RecordingPhase phase)
    {
        _caption = Caption(phase);
        _label.FontWeight = FontWeight.Light;
        _label.HorizontalAlignment = HorizontalAlignment.Center;
        _label.VerticalAlignment = VerticalAlignment.Center;
        _label.TextTrimming = TextTrimming.None;
        Child = _label;
        Identify(this, "fari.record.time", _caption);
        SizeChanged += (_, _) => ScaleLabel();
    }

    private double Diameter => Math.Min(500, Math.Min(Bounds.Height - 6, Bounds.Width * 0.52));

    internal void Update(double seconds, bool live)
    {
        string stamp = Clock(seconds);
        if (_label.Text != stamp)
        {
            _label.Text = stamp;
            AutomationProperties.SetName(this, _caption + " " + stamp);
            ScaleLabel();
        }
        int next = live && double.IsFinite(seconds) ? (int)(seconds % 60) : -1;
        if (_second != next) { _second = next; InvalidateVisual(); }
    }

    private void ScaleLabel()
    {
        double size = Diameter >= 185 ? Diameter * 0.22 : Math.Clamp(Bounds.Height * 0.63, 31, 68);
        _label.FontSize = size * Math.Min(1, 5.2 / (_label.Text?.Length ?? 5));
    }

    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        double r = Diameter / 2;
        if (r < 92.5) return;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var normal = new Pen(Palette.Border, 1.45, lineCap: PenLineCap.Round);
        var major = new Pen(Palette.Muted, 1.8, lineCap: PenLineCap.Round);
        var now = new Pen(Palette.Accent, 3, lineCap: PenLineCap.Round);
        for (int i = 0; i < 60; i++)
        {
            double angle = i * Math.PI / 30;
            var direction = new Vector(Math.Sin(angle), -Math.Cos(angle));
            bool longMark = i == _second || i % 5 == 0;
            double length = Math.Clamp(r * 0.09, 8, 18) * (longMark ? 1 : 0.52);
            dc.DrawLine(i == _second ? now : longMark ? major : normal, center + direction * r,
                center + direction * (r - length));
        }
    }
}
