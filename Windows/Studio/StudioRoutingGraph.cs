using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed class StudioRoutingGraph : Canvas
{
    private const double Pitch = 58;
    private const double NodeHeight = 46;
    private const double HorizontalInset = 7;
    private readonly StudioSession _session;
    private readonly StudioPort[] _ports;
    private readonly Guid[] _inputs;
    private readonly Action<Guid> _select;
    private readonly Cables _cables;
    private readonly List<Node> _left = [];
    private readonly List<Node> _right = [];
    private double _width;
    private Guid _selected;
    private Point? _drag;
    private ScrollViewer? _scroller;
    private readonly DispatcherTimer _pan = new() { Interval = TimeSpan.FromMilliseconds(34) };
    private int _hover = -1;
    private string? _links;
    private RecorderProfile? _validatedProfile;
    private AudioDevices? _validatedDevices;
    private readonly string?[] _routeProblems;

    private sealed record Node(Button Button, Border Pin, TextBlock Title, TextBlock Subtitle, TextBlock State);

    internal StudioRoutingGraph(StudioSession session, StudioPort[] ports, Action<Guid> select)
    {
        _session = session;
        _ports = ports;
        _routeProblems = new string?[ports.Length];
        _select = select;
        _inputs = session.Profile.Sources.Select(s => s.Id).ToArray();
        Height = Math.Max(ports.Length, _inputs.Length) * Pitch + 8;
        _cables = new(this) { IsHitTestVisible = false, Height = Height };
        Children.Add(_cables);
        foreach (var source in session.Profile.Sources)
        {
            var node = MakeNode(StudioInputStrip.KindIcon(source), source.Name, $"fari.mixer.input.{source.Id}",
                () => _select(source.Id));
            Identify(node.Pin, $"fari.mixer.grip.{source.Id}", "Провести линию · " + source.Name);
            MakeDraggable(node.Pin, source.Id);
            _left.Add(node);
        }
        foreach (var port in ports)
        {
            Symbol kind = port.Bus switch
            {
                StudioBus.Recording => Symbol.Wave, StudioBus.Text => Symbol.Text,
                _ => port.IsVirtual ? Symbol.Cable : Symbol.Speaker
            };
            _right.Add(MakeNode(kind, port.Name, $"fari.mixer.output.{port.Key}", () => Connect(port)));
        }
        SizeChanged += (_, _) => PositionNodes();
        _pan.Tick += (_, _) => Pan();
        DetachedFromVisualTree += (_, _) => EndDrag();
    }

    private Node MakeNode(Symbol icon, string label, string id, Action click)
    {
        var title = Txt(label, 13, bold: true);
        var subtitle = Txt("", 11.5, Palette.Secondary);
        var state = Txt("", 15, Palette.Accent);
        var body = GridOf("21,*,16", space: 7);
        body.Put(Icon(icon, Palette.Secondary));
        body.Put(Stack(1, title, subtitle), 1);
        body.Put(state, 2);
        var button = ActionButton(label, id, click, quiet: true);
        button.Padding = new Thickness(14, 4, 12, 4);
        button.Content = body;
        button.BorderThickness = new Thickness(1);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Height = NodeHeight;
        button.CornerRadius = new CornerRadius(10);
        var pin = new Border
        {
            Width = 24, Height = 25, Background = Brushes.Transparent, IsHitTestVisible = false,
            Child = new Border
            {
                Width = 12, Height = 12, BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(6), IsHitTestVisible = false
            }
        };
        Children.Add(button);
        Children.Add(pin);
        return new(button, pin, title, subtitle, state);
    }

    private static double Center(int index, int count, int otherCount) =>
        4 + Pitch * (index + 0.5 + Math.Min(1, Math.Max(0, otherCount - count) / 2d));

    private Point From(int index) => new(HorizontalInset + _width, Center(index, _left.Count, _right.Count));
    private Point To(int index) => new(Bounds.Width - HorizontalInset - _width, Center(index, _right.Count, _left.Count));

    private void PositionNodes()
    {
        _width = Math.Min(263, Bounds.Width * 0.35);
        _cables.Width = Bounds.Width;
        void Set(Node node, Point point, bool left)
        {
            node.Button.Width = _width;
            SetTop(node.Button, point.Y - NodeHeight / 2);
            SetLeft(node.Button, left ? HorizontalInset : point.X);
            SetTop(node.Pin, point.Y - node.Pin.Height / 2);
            SetLeft(node.Pin, point.X - node.Pin.Width / 2);
        }
        for (int i = 0; i < _left.Count; i++) Set(_left[i], From(i), true);
        for (int i = 0; i < _right.Count; i++) Set(_right[i], To(i), false);
        _cables.InvalidateVisual();
    }

    private int Destination(Point point)
    {
        for (int i = 0; i < _ports.Length; i++)
        {
            var anchor = To(i);
            if (point.X >= anchor.X - 15 && point.X <= Bounds.Width && Math.Abs(point.Y - anchor.Y) <= NodeHeight / 2)
                return i;
        }
        return -1;
    }

    private void Connect(StudioPort port)
    {
        int i = Array.IndexOf(_ports, port);
        StudioFlyouts.Connect(_right[i].Button, _session, _selected, port);
    }

    // Scroll a long graph while the pointer holds a cable near an edge. A
    // release elsewhere cancels it, without modifying the existing routes.
    private void Preview(Point point)
    {
        _drag = point;
        int next = Destination(point);
        if (next != _hover) { _hover = next; Update(_selected); }
        _cables.InvalidateVisual();
    }

    private double PanStep()
    {
        if (_drag is not { } point || _scroller == null || point.X < 0 || point.X > Bounds.Width) return 0;
        var scroll = _scroller;
        double y = point.Y - scroll.Offset.Y;
        var maximum = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        double edge = Math.Min(30, scroll.Viewport.Height / 4);
        double dy = y < edge ? -12 : y > scroll.Viewport.Height - edge ? 12 : 0;
        return Math.Clamp(scroll.Offset.Y + dy, 0, maximum) - scroll.Offset.Y;
    }

    private void Pan()
    {
        double dy = PanStep();
        if (dy == 0 || _drag is not { } point || _scroller == null) { _pan.Stop(); return; }
        _scroller.Offset += new Vector(0, dy);
        Preview(point + new Vector(0, dy));
    }

    private void EndDrag()
    {
        _pan.Stop();
        _scroller = null;
        if (_drag == null) return;
        _drag = null;
        _hover = -1;
        Update(_selected);
        _cables.InvalidateVisual();
    }

    private void MakeDraggable(Border pin, Guid id)
    {
        pin.IsHitTestVisible = true;
        pin.Cursor = new Cursor(StandardCursorType.Cross);
        ToolTip.SetTip(pin, "Протяни линию к выходу или выбери источник и выход кнопками");
        pin.PointerPressed += (_, e) =>
        {
            if (_session.Locked || !e.GetCurrentPoint(pin).Properties.IsLeftButtonPressed) return;
            _select(id);
            _scroller = this.FindAncestorOfType<ScrollViewer>();
            _drag = e.GetPosition(this);
            e.Pointer.Capture(pin);
            e.Handled = true;
        };
        pin.PointerMoved += (_, e) =>
        {
            if (_drag == null || e.Pointer.Captured != pin) return;
            Preview(e.GetPosition(this));
            if (PanStep() == 0) _pan.Stop();
            else if (!_pan.IsEnabled) _pan.Start();
        };
        pin.PointerReleased += (_, e) =>
        {
            if (_drag == null || e.Pointer.Captured != pin) return;
            int destination = Destination(e.GetPosition(this));
            e.Pointer.Capture(null);
            e.Handled = true;
            if (destination >= 0 && id == _selected) Connect(_ports[destination]);
        };
        pin.PointerCaptureLost += (_, _) => EndDrag();
    }

    private static void Style(Node node, bool highlighted, bool connected)
    {
        node.Button.Background = highlighted ? Palette.Selection : Palette.Base;
        node.Button.BorderBrush = highlighted ? Palette.Accent : Palette.Border;
        if (node.Pin.Child is Border dot)
        {
            dot.Background = connected ? Palette.Accent : Palette.Surface;
            dot.BorderBrush = connected ? Palette.Accent : Palette.Muted;
        }
    }

    internal void Update(Guid id)
    {
        if (_session.Source(id) is not { } selected) return;
        // The host publishes a new immutable profile or device snapshot on
        // changes. Meter events alone never need to validate the entire graph.
        if (id != _selected || !ReferenceEquals(_validatedProfile, _session.Profile) ||
            !ReferenceEquals(_validatedDevices, _session.Host.Devices))
        {
            _validatedProfile = _session.Profile;
            _validatedDevices = _session.Host.Devices;
            for (int i = 0; i < _ports.Length; i++)
                _routeProblems[i] = StudioRouting.CanToggle(_validatedProfile, _validatedDevices, id, _ports[i]);
        }
        _selected = id;
        for (int i = 0; i < _inputs.Length; i++)
        {
            if (_session.Source(_inputs[i]) is not { } source) continue;
            var node = _left[i];
            var level = _session.Status.Levels.FirstOrDefault(l => l.Id == source.Id);
            string caption = StudioInputStrip.Detail(_session, source, level);
            bool issue = level?.Fault == true || source.Redirect || StudioInputStrip.Missing(_session, source);
            if (!source.Muted && !issue && _session.Status.Phase == RecordingPhase.Idle)
                caption = $"{source.Gain * 100:0} % · {caption}";
            node.Title.Text = source.Name;
            node.Subtitle.Text = caption;
            node.Subtitle.Foreground = issue ? Palette.Error : Palette.Secondary;
            node.Button.IsEnabled = !_session.Locked;
            Style(node, source.Id == id, source.Id == id);
            AutomationProperties.SetName(node.Button, $"Источник {source.Name}, {caption}");
        }
        for (int i = 0; i < _ports.Length; i++)
        {
            var node = _right[i];
            var port = _ports[i];
            bool connected = port.Connected(selected);
            var reason = _routeProblems[i];
            node.Button.IsEnabled = !_session.Locked && reason == null;
            node.Subtitle.Text = reason == null ? port.Description : "Выход недоступен";
            node.Subtitle.Foreground = reason != null || port.Missing ? Palette.Error : Palette.Secondary;
            node.State.Text = connected ? "✓" : "+";
            node.State.Foreground = connected ? Palette.Accent : Palette.Secondary;
            Style(node, _hover == i, connected);
            string label = $"{(connected ? "Отключить" : "Подключить")} · {selected.Name} → {port.Name}";
            AutomationProperties.SetName(node.Button, reason == null ? label : $"{label}. {reason}");
            ToolTip.SetTip(node.Button, reason ?? label);
        }
        string links = _selected + string.Join(";", _session.Profile.Sources.Select(s =>
            $"{s.Record}:{s.Transcribe}:{s.Muted}:{string.Join(',', s.OutputUids)}"));
        if (links != _links) { _links = links; _cables.InvalidateVisual(); }
    }

    private sealed class Cables(StudioRoutingGraph graph) : Control
    {
        public override void Render(DrawingContext dc)
        {
            var normal = new Pen(Palette.Border, 1.4);
            var emphasis = new Pen(Palette.Accent, 2);
            var muted = new Pen(Palette.Muted, 1, DashStyle.Dash);
            void Link(Point a, Point b, Pen pen)
            {
                var curve = new StreamGeometry();
                using (var path = curve.Open())
                {
                    path.BeginFigure(a, false);
                    double mid = a.X + (b.X - a.X) / 2;
                    path.CubicBezierTo(new Point(mid, a.Y), new Point(mid, b.Y), b);
                    path.EndFigure(false);
                }
                dc.DrawGeometry(null, pen, curve);
            }
            foreach (int i in Enumerable.Range(0, graph._inputs.Length).OrderBy(n => graph._inputs[n] == graph._selected))
            {
                if (graph._session.Source(graph._inputs[i]) is not { } input) continue;
                bool selected = input.Id == graph._selected;
                for (int j = 0; j < graph._ports.Length; j++)
                {
                    if (graph._ports[j].Connected(input))
                        Link(graph.From(i), graph.To(j), input.Muted ? muted : selected ? emphasis : normal);
                }
                if (selected && graph._drag is { } drag)
                    Link(graph.From(i), graph._hover >= 0 ? graph.To(graph._hover) : drag, emphasis);
            }
        }
    }
}
