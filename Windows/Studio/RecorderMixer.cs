using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

public sealed class RecorderMixer : UserControl
{
    private readonly StudioSession _session;
    private readonly List<StudioInputStrip> _rows = [];
    private readonly IStudioHost _host;
    private bool _diagram;
    private Guid _selected;
    private string? _structure;
    private StudioRoutingGraph? _graph;
    private Border? _inspector;
    private StudioInputStrip? _selectedStrip;
    private TextBlock _message = null!;
    private TextBlock _footer = null!;
    private Grid _warning = null!;
    private ScrollViewer? _scroll;
    public event Action? CloseRequested;

    public RecorderMixer(IStudioHost host, bool diagram = false)
    {
        _host = host;
        _session = new(host);
        _session.Changed += Refresh;
        _diagram = diagram;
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
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !e.Handled) { e.Handled = true; CloseRequested?.Invoke(); }
        };
        Refresh();
    }

    private void Rebuild() { _structure = null; Refresh(); }

    private void Refresh()
    {
        _session.UpdatePeaks();
        var sources = _session.Profile.Sources;
        if (!sources.Any(s => s.Id == _selected)) _selected = sources.FirstOrDefault()?.Id ?? default;
        var ports = StudioRouting.Ports(_session.Profile, _host.Devices).ToArray();
        string key = $"{_diagram}/{_session.Locked}/{_session.Profile.AutoTranscribe}/" +
            string.Join(',', sources.Select(s => s.Id)) + "/" +
            string.Join(',', ports.Select(p => (p.Key, p.Name, p.Missing, p.IsVirtual)));
        if (_structure != key)
        {
            _structure = key;
            Build(ports);
        }
        foreach (var row in _rows)
            if (_session.Source(row.Id) is { } source) row.Update(source);
        if (_selectedStrip != null && _session.Source(_selected) is { } active) _selectedStrip.Update(active);
        _graph?.Update(_selected);
        string? message = _session.Warning;
        _warning.IsVisible = !string.IsNullOrWhiteSpace(message);
        _message.Text = message;
        ToolTip.SetTip(_message, message);
        bool noText = _session.Profile.AutoTranscribe && !_session.Profile.Sources.Any(s => s.Record && s.Transcribe && !s.Muted);
        _footer.Text = noText
            ? "Выбери дорожку для расшифровки или выключи «Текст после записи»."
            : "Микрофон Fari работает независимо от звонка. Выходы получают копию. Не возвращай приложению звук звонка через его виртуальный микрофон.";
        _footer.Foreground = noText ? Palette.Error : Palette.Secondary;
    }

    private void Build(StudioPort[] ports)
    {
        var offset = _scroll?.Offset ?? default;
        _rows.Clear();
        _graph = null;
        _selectedStrip = null;
        _inspector = null;
        Background = Palette.Base;
        Foreground = Palette.Ink;
        var root = GridOf("*", "Auto,Auto,Auto,*,Auto", 10);
        root.Margin = new Thickness(20, 17);
        var header = root.Put(GridOf("*,Auto,Auto,195", space: 11));
        header.Put(Txt("Маршрутизация", 23, bold: true));
        var text = Identify(new CheckBox
        {
            Content = "Текст после записи", FontSize = 12.5, IsChecked = _session.Profile.AutoTranscribe,
            IsEnabled = !_session.Locked, VerticalAlignment = VerticalAlignment.Center
        }, "fari.mixer.autoText", "Расшифровать выбранные дорожки после записи");
        text.IsCheckedChanged += (_, _) => _session.Edit(p => p.AutoTranscribe = text.IsChecked == true);
        ToolTip.SetTip(text, "Если выключить, выбор дорожек сохранится для ручной расшифровки.");
        header.Put(text, 1);
        header.Put(PopupButton("Источник", "fari.mixer.add", b => StudioFlyouts.Sources(b, _session), Symbol.Add, Palette.Accent), 2)
            .IsEnabled = !_session.Locked;
        header.Put(Segments("fari.mixer.mode", ["Микшер", "Схема"], _diagram ? 1 : 0, index =>
        {
            if (_diagram == (index == 1)) return;
            _diagram = index == 1;
            _scroll = null;
            Refresh();
        }), 3);
        root.Put(Note(_diagram
            ? "Выбери источник и выход или протяни линию между ними. Повтори действие, чтобы отключить."
            : "Каждый источник сохраняется отдельно. На выбранные выходы передается копия звука.", 13), row: 1);

        _warning = root.Put(GridOf("21,*,31", space: 5), row: 2);
        _warning.Put(Icon(Symbol.Warning, Palette.Error));
        _message = _warning.Put(Note(""), 1);
        _message.MaxLines = 2;
        _warning.Put(IconButton(Symbol.Close, "Скрыть сообщение", "fari.mixer.dismiss", _session.Dismiss), 2);

        var center = GridOf("*", "*,Auto");
        if (_session.Profile.Sources.Count == 0)
        {
            var choose = PopupButton("Выбрать источник звука", "fari.mixer.choose",
                b => StudioFlyouts.Sources(b, _session), Symbol.Add, Palette.Accent);
            choose.HorizontalAlignment = HorizontalAlignment.Center;
            center.Put(choose);
        }
        else if (_diagram)
        {
            _graph = new StudioRoutingGraph(_session, ports, Select);
            _scroll = center.Put(Scroll(_graph));
            _inspector = center.Put(new Border
            {
                Padding = new Thickness(5, 6, 5, 0), BorderThickness = new Thickness(0, 1, 0, 0),
                BorderBrush = Palette.Border
            }, row: 1);
            Select(_selected);
        }
        else
        {
            var list = Stack(0);
            var labels = new Grid { ColumnDefinitions = StudioInputStrip.MixerColumns(), ColumnSpacing = 4 };
            labels.Height = 36;
            labels.Put(Txt("Источник", 12, Palette.Secondary, true), span: 2);
            labels.Put(Txt("Уровень", 12, Palette.Secondary, true), 3, span: 2);
            labels.Put(Txt("Запись", 12, Palette.Secondary, true), 5);
            labels.Put(Txt("Текст", 12, Palette.Secondary, true), 6);
            labels.Put(Txt("Выходы", 12, Palette.Secondary, true), 7);
            list.Children.Add(labels);
            foreach (var source in _session.Profile.Sources)
            {
                list.Children.Add(Rule());
                var row = new StudioInputStrip(_session, source, mixer: true);
                _rows.Add(row);
                list.Children.Add(row);
            }
            _scroll = center.Put(Scroll(list));
        }
        if (_scroll is { } scroll && offset.Y > 0) Dispatcher.UIThread.Post(() => scroll.Offset = offset, DispatcherPriority.Loaded);
        root.Put(Surface(center, 12), row: 3);
        var footer = root.Put(GridOf("*,Auto", space: 14), row: 4);
        _footer = footer.Put(Note(""));
        footer.Put(ActionButton("Готово", "fari.mixer.done", () => CloseRequested?.Invoke(), primary: true), 1);
        Content = root;
    }

    private void Select(Guid id)
    {
        if (_session.Source(id) is not { } source) return;
        _selected = id;
        if (_inspector != null && _selectedStrip?.Id != id)
        {
            _selectedStrip = new StudioInputStrip(_session, source, inspector: true);
            _inspector.Child = _selectedStrip;
        }
        _graph?.Update(id);
    }
}
