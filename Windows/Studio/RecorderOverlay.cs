using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Layout;
using Avalonia.Media;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

/// <summary>The owning window controls visibility on activation and deactivation.</summary>
public sealed class RecorderOverlay : Window
{
    private readonly StudioSession _session;
    private readonly IStudioHost _host;
    private TextBlock _time = null!;
    private TextBlock _state = null!;
    private RecordingPhase? _phase;
    private Button? _start;
    private bool _subscribed;
    private bool _positioned;

    public event Action? RestoreRequested;

    public RecorderOverlay(IStudioHost host)
    {
        _host = host;
        _session = new StudioSession(host);
        _session.Changed += Refresh;
        Title = host.VirtualMicActive ? "Виртуальный микрофон · Fari" : "Запись · Fari";
        Width = 352;
        Height = 62;
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        Opened += (_, _) =>
        {
            if (!_positioned && (Screens.ScreenFromWindow(Owner as Window ?? this) ?? Screens.Primary) is { } display)
            {
                var area = display.WorkingArea;
                Position = new PixelPoint(area.X + (area.Width - (int)(Width * display.Scaling)) / 2,
                    area.Bottom - (int)((Height + 20) * display.Scaling));
                _positioned = true;
            }
            if (!_subscribed)
            {
                _host.Changed += Refresh;
                Palette.Changed += Rebuild;
                _subscribed = true;
            }
            Rebuild();
        };
        Closed += (_, _) =>
        {
            _host.Changed -= Refresh;
            Palette.Changed -= Rebuild;
            _subscribed = false;
        };
        Refresh();
    }

    private void Rebuild() { _phase = null; Refresh(); }

    private void Refresh()
    {
        var current = _host.Status;
        if (_phase != current.Phase)
        {
            _phase = current.Phase;
            _start = null;
            var buttons = Row(5);
            bool writing = _phase is RecordingPhase.Recording or RecordingPhase.Paused;
            if (writing)
            {
                buttons.Children.Add(IconButton(Symbol.Bookmark, "Поставить закладку", "fari.hud.mark",
                    () => _session.Execute(_host.Mark)));
                bool paused = _phase == RecordingPhase.Paused;
                buttons.Children.Add(IconButton(paused ? Symbol.Resume : Symbol.Pause,
                    paused ? "Продолжить" : "Пауза", "fari.hud.pause", () => _ = _session.Run(_host.PauseAsync)));
            }
            else if (!_host.VirtualMicActive && _phase is (RecordingPhase.Buffering or RecordingPhase.Monitoring))
            {
                var record = ActionButton(_phase == RecordingPhase.Buffering ? "Сохранить" : "Записать",
                    "fari.hud.start", () => _ = _session.Run(() => _host.StartAsync()));
                _start = record;
                buttons.Children.Add(record);
            }
            var stop = IconButton(Symbol.Stop, writing ? "Завершить запись" : _host.VirtualMicActive ? "Остановить передачу" : "Остановить",
                "fari.hud.stop", () => _ = _session.Run(_host.StopAsync), Palette.OnAccent);
            stop.Background = Palette.Accent;
            stop.CornerRadius = new CornerRadius(16);
            stop.IsEnabled = _phase is not (RecordingPhase.Idle or RecordingPhase.Stopping);
            buttons.Children.Add(stop);
            var layout = GridOf("31,*,Auto", space: 8);
            layout.Put(IconButton(Symbol.Return, "Вернуться в Fari", "fari.hud.restore", () => RestoreRequested?.Invoke()));
            _time = Identify(Txt("", 17, bold: true), "fari.hud.time", StudioClock.Caption(current.Phase));
            _state = Txt("", 11.5, Palette.Secondary);
            var handle = Stack(1, _time, _state);
            handle.Background = Brushes.Transparent;
            handle.VerticalAlignment = VerticalAlignment.Center;
            handle.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
            };
            layout.Put(handle, 1);
            layout.Put(buttons, 2);
            var border = Surface(layout, 10);
            border.BorderBrush = Palette.Border;
            border.BorderThickness = new Thickness(1);
            Content = border;
        }
        if (_start != null) _start.IsEnabled = string.IsNullOrEmpty(_host.StartProblem);
        _time.Text = Clock(current.Phase == RecordingPhase.Buffering ? current.Buffered : current.Elapsed);
        AutomationProperties.SetName(_time, StudioClock.Caption(current.Phase) + " " + _time.Text);
        string? error = _session.Error ?? StudioRouting.VirtualDeviceIssue(_host) ??
            current.Levels.FirstOrDefault(l => l.Fault)?.Detail ?? _host.Warning ?? current.Warning;
        _state.Text = error ?? current.Phase switch
        {
            RecordingPhase.Recording => "Идет запись", RecordingPhase.Paused => "Пауза",
            RecordingPhase.Buffering => "Буфер включен", RecordingPhase.Monitoring => _host.VirtualMicActive ? "Микрофон · без записи" : "Вывод звука",
            RecordingPhase.Starting => "Подключение", RecordingPhase.Stopping => "Сохранение", _ => "Остановлено"
        };
        _state.Foreground = error != null ? Palette.Error : Palette.Secondary;
        ToolTip.SetTip(_state, _state.Text);
    }
}
