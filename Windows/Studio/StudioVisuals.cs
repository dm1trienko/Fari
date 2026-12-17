using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Fari;

internal static class StudioVisuals
{
    internal static string Clock(double seconds) => RecorderSession.Clock(seconds);

    internal static T Identify<T>(T control, string id, string label) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, label);
        return control;
    }

    internal static TextBlock Txt(string text, double size = 13, IBrush? color = null, bool bold = false) => new()
    {
        Text = text, FontSize = size, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        Foreground = color ?? Theme.Ink, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
    };

    internal static TextBlock Note(string text, double size = 12)
    {
        var label = Txt(text, size, Theme.Secondary);
        label.TextWrapping = TextWrapping.Wrap;
        label.MaxLines = 0;
        return label;
    }

    internal static Grid GridOf(string columns, string rows = "*", double space = 0) => new()
    {
        ColumnDefinitions = new ColumnDefinitions(columns), RowDefinitions = new RowDefinitions(rows),
        ColumnSpacing = space, RowSpacing = space
    };

    internal static T Put<T>(this Grid panel, T control, int column = 0, int row = 0, int span = 1) where T : Control
    {
        Grid.SetColumn(control, column);
        Grid.SetRow(control, row);
        Grid.SetColumnSpan(control, span);
        panel.Children.Add(control);
        return control;
    }

    internal static StackPanel Stack(double gap, params Control[] children)
    {
        var panel = new StackPanel { Spacing = gap };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    internal static StackPanel Row(double gap, params Control[] children)
    {
        var panel = Stack(gap, children);
        panel.Orientation = Orientation.Horizontal;
        panel.VerticalAlignment = VerticalAlignment.Center;
        return panel;
    }

    internal static Border Rule() => new() { Height = 1, Background = Theme.Border };

    internal static Border Surface(Control content, double inset = 16) => new()
    {
        Child = content, Background = Theme.Surface, Padding = new Thickness(inset), CornerRadius = new CornerRadius(17)
    };

    internal static ScrollViewer Scroll(Control content) => new()
    {
        Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    internal static Button ActionButton(string title, string id, Action action,
        Symbol? icon = null, bool primary = false, bool quiet = false, IBrush? tint = null)
    {
        var fg = primary ? Theme.OnAccent : tint ?? Theme.Ink;
        var label = Txt(title, primary ? 14 : 13, fg, primary);
        var button = new Button
        {
            Content = icon.HasValue ? Row(7, Icon(icon.Value, fg, primary ? 18 : 16), label) : label,
            Padding = primary ? new Thickness(20, 7) : new Thickness(quiet ? 6 : 12, 4),
            Foreground = fg, BorderThickness = new Thickness(0),
            Background = primary ? Theme.Accent : quiet ? Brushes.Transparent : Theme.Raised,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            MinHeight = primary ? 40 : 31, CornerRadius = new CornerRadius(primary ? 18 : 9)
        };
        // Fluent's neutral hover and disabled fills can hide an inverted
        // foreground. Keep the accent under the label for every button state.
        if (primary || ReferenceEquals(tint, Theme.OnAccent))
        {
            button.Resources["ButtonBackgroundPointerOver"] = Theme.Accent;
            button.Resources["ButtonBackgroundPressed"] = Theme.Accent;
            button.Resources["ButtonBackgroundDisabled"] = Theme.Accent;
            button.Styles.Add(new Style(s => s.OfType<Button>().Class(":pointerover"))
                { Setters = { new Setter(Visual.OpacityProperty, .90) } });
            button.Styles.Add(new Style(s => s.OfType<Button>().Class(":pressed"))
                { Setters = { new Setter(Visual.OpacityProperty, .75) } });
        }
        else
        {
            button.Resources["ButtonBackgroundDisabled"] = quiet ? Brushes.Transparent : Theme.Raised;
            button.Resources["ButtonBackgroundPointerOver"] = Theme.Hover;
            button.Resources["ButtonBackgroundPressed"] = Theme.Selection;
        }
        button.Styles.Add(new Style(s => s.OfType<Button>().Class(":disabled"))
            { Setters = { new Setter(Visual.OpacityProperty, .48) } });
        button.Click += (_, _) => action();
        return Identify(button, id, title);
    }

    internal static Button IconButton(Symbol icon, string label, string id, Action action, IBrush? tint = null)
    {
        var button = ActionButton(label, id, action, quiet: true, tint: tint);
        button.Content = Icon(icon, tint ?? Theme.Secondary);
        button.Padding = new Thickness(5);
        button.Width = 31;
        ToolTip.SetTip(button, label);
        return button;
    }

    internal static StudioIcon Icon(Symbol symbol, IBrush? color = null, double size = 17) =>
        new(symbol, color ?? Theme.Secondary, size);

    internal static Border Segments(string id, IReadOnlyList<string> labels, int selected, Action<int> select)
    {
        var panel = GridOf(string.Join(",", labels.Select(_ => "*")), space: 2);
        for (int i = 0; i < labels.Count; i++)
        {
            int index = i;
            var button = ActionButton(labels[i], $"{id}.{i}", () => select(index), quiet: true);
            button.Content = Txt(labels[i], 12, i == selected ? Theme.Ink : Theme.Secondary, i == selected);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(5, 1);
            button.MinHeight = 26;
            button.CornerRadius = new CornerRadius(7);
            button.Background = i == selected ? Theme.Surface : Brushes.Transparent;
            AutomationProperties.SetName(button, labels[i] + (i == selected ? ", выбрано" : ""));
            button.KeyDown += (_, e) =>
            {
                int next = index + (e.Key == Avalonia.Input.Key.Left ? -1 : e.Key == Avalonia.Input.Key.Right ? 1 : 0);
                if (next == index || next < 0 || next >= labels.Count) return;
                e.Handled = true;
                var host = TopLevel.GetTopLevel(button);
                select(next);
                Dispatcher.UIThread.Post(() => host?.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == $"{id}.{next}")?.Focus(),
                    DispatcherPriority.Loaded);
            };
            panel.Put(button, i);
        }
        var result = new Border
        {
            Background = Theme.Raised, Padding = new Thickness(3), CornerRadius = new CornerRadius(10),
            VerticalAlignment = VerticalAlignment.Center, Child = panel
        };
        AutomationProperties.SetAutomationId(result, id);
        return result;
    }

    internal static Flyout ShowFlyout(Control anchor, Control content)
    {
        var flyout = new Flyout { Content = content, Placement = PlacementMode.Bottom };
        if (TopLevel.GetTopLevel(anchor) == null) return flyout;
        FlyoutBase.SetAttachedFlyout(anchor, flyout);
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(FlyoutBase.GetAttachedFlyout(anchor), flyout))
                FlyoutBase.SetAttachedFlyout(anchor, null);
        };
        flyout.ShowAt(anchor);
        return flyout;
    }

    internal static Button PopupButton(string title, string id, Action<Button> show,
        Symbol? icon = null, IBrush? tint = null)
    {
        Button? button = null;
        button = ActionButton(title, id, () => show(button!), icon, quiet: true, tint: tint);
        return button;
    }
}

internal enum Symbol
{
    Record, Stop, Pause, Resume, Bookmark, Mic, Muted, App, Speaker, System, Cable,
    Add, Sliders, Mix, Clock, Folder, Menu, Check, Close, Up, Down, Reset, Text, Wave, Warning, Return
}

/// <summary>Small vector symbols avoid platform-specific icon fonts.</summary>
internal sealed class StudioIcon : Control
{
    private readonly Symbol _symbol;
    private readonly IBrush _ink;
    private static readonly Dictionary<Symbol, Geometry> Shapes = new()
    {
        [Symbol.Bookmark] = Geometry.Parse("M5 18V4Q5 2 7 2H13Q15 2 15 4V18L10 14Z"),
        [Symbol.Resume] = Geometry.Parse("M5 3V17L16 10Z"),
        [Symbol.Pause] = Geometry.Parse("M5 3H8V17H5Z M12 3H15V17H12Z"),
        [Symbol.Mic] = Geometry.Parse("M7 5A3 3 0 0 1 13 5V9A3 3 0 0 1 7 9Z M4 8V9A6 6 0 0 0 16 9V8 M10 15V18M7 18H13"),
        [Symbol.Muted] = Geometry.Parse("M2 7H5L10 3V17L5 13H2Z M14 8L18 12 M18 8L14 12"),
        [Symbol.App] = Geometry.Parse("M4 3H16Q18 3 18 5V15Q18 17 16 17H4Q2 17 2 15V5Q2 3 4 3 M2 7H18 M5 5H5.4M8 5H8.4"),
        [Symbol.Speaker] = Geometry.Parse("M2 7H5L10 3V17L5 13H2Z M13 7Q16 10 13 13 M16 4Q21 10 16 16"),
        [Symbol.System] = Geometry.Parse("M2 4H18V14H2Z M10 14V17M6 17H14"),
        [Symbol.Cable] = Geometry.Parse("M2 9H8V4H2Z M12 16H18V11H12Z M8 6.5H12Q17 6.5 17 10V11 M12 13.5H7Q3 13.5 3 10V9"),
        [Symbol.Add] = Geometry.Parse("M3 10H17 M10 3V17"),
        [Symbol.Mix] = Geometry.Parse("M5 2V8M5 12V18M10 2V12M10 16V18M15 2V4M15 8V18 M3 8H7V12H3Z M8 12H12V16H8Z M13 4H17V8H13Z"),
        [Symbol.Sliders] = Geometry.Parse("M2 5H5M9 5H18 M2 10H12M16 10H18 M2 15H7M11 15H18 M5 4H9V6H5Z M12 9H16V11H12Z M7 14H11V16H7Z"),
        [Symbol.Clock] = Geometry.Parse("M10 5V10L13 12"),
        [Symbol.Folder] = Geometry.Parse("M2 5Q2 3 4 3H8L10 5H16Q18 5 18 7V15Q18 17 16 17H4Q2 17 2 15Z M2 8H18"),
        [Symbol.Check] = Geometry.Parse("M3 10L8 15L17 4"),
        [Symbol.Close] = Geometry.Parse("M5 5L15 15 M5 15L15 5"),
        [Symbol.Up] = Geometry.Parse("M4 13L10 7L16 13"),
        [Symbol.Down] = Geometry.Parse("M4 7L10 13L16 7"),
        [Symbol.Reset] = Geometry.Parse("M3 3V8H8 M3 8A7 7 0 1 1 4 14"),
        [Symbol.Text] = Geometry.Parse("M2 5H18 M2 10H15 M2 15H11"),
        [Symbol.Wave] = Geometry.Parse("M2 9V11 M6 6V14 M10 2V18 M14 4V16 M18 8V12"),
        [Symbol.Warning] = Geometry.Parse("M10 2L19 18H1Z M10 8V12 M10 15V15.2"),
        [Symbol.Return] = Geometry.Parse("M3 4H17V16H3Z M3 7H17")
    };

    internal StudioIcon(Symbol symbol, IBrush ink, double size)
    {
        _symbol = symbol;
        _ink = ink;
        Width = Height = size;
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
    }

    public override void Render(DrawingContext dc)
    {
        using var scale = dc.PushTransform(Matrix.CreateScale(Bounds.Width / 20, Bounds.Height / 20));
        var pen = new Pen(_ink, 1.65, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        switch (_symbol)
        {
            case Symbol.Menu:
                for (int i = 0; i < 3; i++) dc.DrawEllipse(_ink, null, new Point(4 + 6 * i, 10), 1.6, 1.6);
                break;
            case Symbol.Stop:
                dc.DrawRectangle(_ink, null, new Rect(3, 3, 14, 14), 2, 2);
                break;
            case Symbol.Record:
                dc.DrawEllipse(null, pen, new Point(10, 10), 8, 8);
                dc.DrawEllipse(_ink, null, new Point(10, 10), 4, 4);
                break;
            default:
                if (_symbol == Symbol.Clock) dc.DrawEllipse(null, pen, new Point(10, 10), 8, 8);
                dc.DrawGeometry(_symbol is Symbol.Pause or Symbol.Resume ? _ink : null, pen, Shapes[_symbol]);
                break;
        }
    }
}
