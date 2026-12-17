using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Styling;
using static Fari.StudioVisuals;

namespace Fari;

internal static class Ui
{
    internal static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    internal static string Size(long bytes) => bytes switch
    {
        >= 1_073_741_824 => (bytes/1073741824d).ToString("0.#", Russian) + " ГБ",
        >= 1_048_576 => (bytes/1048576d).ToString("0.#", Russian) + " МБ",
        >= 1024 => (bytes/1024d).ToString("0.#", Russian) + " КБ",
        _ => bytes + " Б"
    };
    internal static string Day(DateTimeOffset date)
    {
        var local = date.LocalDateTime.Date;
        if (local == DateTime.Today) return "Сегодня";
        if (local == DateTime.Today.AddDays(-1)) return "Вчера";
        return local.ToString(local.Year == DateTime.Today.Year ? "d MMMM" : "d MMMM yyyy", Russian);
    }

    internal static string RecordingTitle(RecorderSession recording)
    {
        if (recording.ManuallyNamed || !recording.Title.Contains(" · ",StringComparison.Ordinal)) return recording.Title;
        var date = recording.Date.ToLocalTime();
        foreach (var format in new[] { "d MMM HH:mm", "d MMM, HH:mm" })
        {
            string suffix = " · " + date.ToString(format,Russian);
            if (recording.Title.Length > suffix.Length && recording.Title.EndsWith(suffix,StringComparison.Ordinal))
                return recording.Title[..^suffix.Length];
        }
        return recording.Title;
    }

    internal static string CountText(int count,string one,string few,string many) =>
        count + " " + (count % 100 is 11 or 12 or 13 or 14 ? many : (count % 10) switch { 1 => one, 2 or 3 or 4 => few, _ => many });

    internal static Border Divider() => new() { Background = Theme.Border, Width = 1 };
    internal static void PlainSelection(ListBox box)
    {
        foreach (var state in new[] {"Low","Medium","High"})
        {
            box.Resources["SystemControlHighlightListAccent"+state+"Brush"]=Brushes.Transparent;
            box.Resources["SystemControlHighlightList"+state+"Brush"]=Brushes.Transparent;
        }
        box.Styles.Add(ListStyle());
    }
    internal static Style ListStyle() => new(s=>s.OfType<ListBoxItem>())
    {
        Setters = {
            new Setter(TemplatedControl.PaddingProperty,new Thickness(0)),
            new Setter(Layoutable.MarginProperty,new Thickness(0)),
            new Setter(ContentControl.HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch),
            new Setter(TemplatedControl.BackgroundProperty,Brushes.Transparent),
            new Setter(TemplatedControl.CornerRadiusProperty,new CornerRadius(10)),
            new Setter(Layoutable.MinHeightProperty,0d)
        }
    };
    internal static TextBlock Heading(string title, double size = 27) => Txt(title,size,Theme.Ink,true);
    internal static TextBox Entry(string id,string hint,string value = "") =>
        Identify(new TextBox
        {
            Text = value, Watermark = hint, FontSize = 13, MinHeight = 33,
            Padding = new Thickness(10,6), CornerRadius = new CornerRadius(9),
            VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent, Background = Theme.Surface, Foreground = Theme.Ink,
            SelectionBrush = Theme.Selection, SelectionForegroundBrush = Theme.Ink
        },id,hint);

    internal static Button Glyph(string id,string description,string key,Action action,IBrush? color=null,double size=17)
    {
        var button = ActionButton(description,id,action,quiet:true);
        button.Width=32;
        button.Height=32;
        button.Padding=new Thickness(4);
        button.Content = Drawing(key,color,size);
        ToolTip.SetTip(button,description);
        return button;
    }

    internal static Control Drawing(string key,IBrush? brush=null,double size=17)
    {
        var shape = key switch
        {
            "pin" => "M6,3 L18,3 M8,3 L8,10 Q3,12 4,15 L20,15 Q21,12 16,10 L16,3 M12,15 L12,22",
            "play" => "M7,4 L20,12 L7,20 Z",
            "pause" => "M7,5 L7,19 M17,5 L17,19",
            "folder" => "M3,7 L3,5 Q3,4 5,4 L10,4 L12,7 L19,7 Q21,7 21,9 L21,18 Q21,20 19,20 L5,20 Q3,20 3,18 Z M3,10 L21,10",
            "folderPlus" => "M3,8 L3,5 L10,5 L12,8 L21,8 L21,19 L3,19 Z M9,13 L15,13 M12,10 L12,16",
            "inbox" => "M2,13 L6,5 L18,5 L22,13 L22,19 L2,19 Z M2,13 H8 L10,16 H14 L16,13 H22",
            "back" => "M15,5 L8,12 L15,19",
            "forward" => "M9,5 L16,12 L9,19",
            "panel" => "M3,5 L21,5 L21,19 L3,19 Z M10,5 L10,19 M5,8 L7,8 M5,11 L7,11",
            "next" => "M4,5 L14,12 L4,19 Z M18,5 L18,19",
            "upload" => "M5,10 L4,10 L4,21 L20,21 L20,10 L19,10 M12,15 L12,3 M7,8 L12,3 L17,8",
            "download" => "M3,14 L3,20 L21,20 L21,14 M12,3 L12,15 M7,10 L12,15 L17,10",
            "copy" => "M8,8 L21,8 L21,21 L8,21 Z M4,16 L3,16 L3,3 L16,3 L16,4",
            "trash" => "M3,6 L21,6 M9,3 L15,3 M5,6 L7,21 L17,21 L19,6 M10,10 L10,17 M14,10 L14,17",
            "cut" => "M9,7 A3,3 0 1 1 3,7 A3,3 0 1 1 9,7 M9,17 A3,3 0 1 1 3,17 A3,3 0 1 1 9,17 M8,9 L20,19 M8,15 L20,5",
            "search" => "M17,10 A7,7 0 1 1 3,10 A7,7 0 1 1 17,10 M15,15 L21,21",
            "file" => "M5,3 L14,3 L19,8 L19,21 L5,21 Z M14,3 L14,9 L19,9",
            "clock" => "M5,9 A8,8 0 1 1 5,16 M2,6 L5,10 L9,7 M12,7 L12,12 L15,15",
            "disk" => "M2,15 L6,5 L18,5 L22,15 L22,19 L2,19 Z M2,14 L22,14 M16,16.5 L18,16.5",
            "link" => "M9,15 L15,9 M8,11 L5,14 Q1,18 5,21 Q8,23 11,20 L14,17 M10,7 L13,4 Q17,0 20,4 Q23,7 20,10 L17,13",
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        var line = brush ?? Theme.Secondary;
        return new Avalonia.Controls.Shapes.Path
        {
            Data=Geometry.Parse(shape), Width=size, Height=size,
            VerticalAlignment=VerticalAlignment.Center, HorizontalAlignment=HorizontalAlignment.Center,
            Stretch=Stretch.Uniform, Stroke=line, StrokeThickness=key=="pause" ? 3.5 : 1.55,
            StrokeJoin=PenLineJoin.Round, StrokeLineCap=PenLineCap.Round,
            Fill=key=="play" ? line : null, IsHitTestVisible=false
        };
    }

    internal static Button Tool(string id,string title,Action<Button> show,Symbol? symbol=null, bool pill=false)
    {
        var button = ActionButton(title,id,()=>{},quiet:!pill);
        button.CornerRadius = new CornerRadius(pill ? 17 : 9);
        button.Padding = new Thickness(pill ? 12 : 7,5);
        var label = Txt(title,13,Theme.Ink,pill);
        var content = Row(6,label,Icon(Symbol.Down,Theme.Secondary,13));
        if (symbol.HasValue) content.Children.Insert(0,Icon(symbol.Value,Theme.Secondary,16));
        button.Content = content;
        button.Click += (_,_) => show(button);
        return button;
    }

    internal static Button Option(string id,string title,Action choose,bool selected=false,string? detail=null,
        IBrush? color=null,Symbol? icon=null)
    {
        var fg = color ?? (selected ? Theme.Accent : Theme.Ink);
        var line = GridOf("20,*,Auto",space:8);
        if (icon.HasValue) line.Put(Icon(icon.Value,fg,17));
        else if (selected) line.Put(Icon(Symbol.Check,fg,16));
        line.Put(Txt(title,13,fg,selected),1);
        if (detail != null) line.Put(Txt(detail,11,Theme.Secondary),2);
        else if (icon.HasValue && selected) line.Put(Icon(Symbol.Check,fg,16),2);
        var b = ActionButton(title,id,choose,quiet:true);
        b.HorizontalAlignment = HorizontalAlignment.Stretch;
        b.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        b.Background = selected ? Theme.Selection : Brushes.Transparent;
        b.MinHeight = 33;
        b.Content = line;
        ToolTip.SetTip(b,title);
        return b;
    }

    internal static void Menu(Control anchor, Action<StackPanel,Action> build, double width = 270)
    {
        var panel = Stack(3);
        panel.Width = width;
        Flyout? flyout = null;
        build(panel,() => flyout?.Hide());
        var scroll = Scroll(panel);
        scroll.MaxHeight = 420;
        flyout = ShowFlyout(anchor,scroll);
    }

    internal static async Task<string?> Ask(Window parent,string title,string? message,string accept,string? initial = null)
    {
        var dialog = new Window
        {
            Title="Fari", SizeToContent=SizeToContent.Height, Width=435, MinHeight=160,
            CanResize=false, Background=Theme.Base, ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.CenterOwner
        };
        var stack = Stack(16,Heading(title,19));
        stack.Margin = new Thickness(24);
        if (!string.IsNullOrWhiteSpace(message)) stack.Children.Add(Note(message,14));
        var input = initial == null ? null : Entry("fari.prompt.input","Название",initial);
        if (input != null)
        {
            input.MaxLength = 180;
            stack.Children.Add(input);
            dialog.Opened += (_,_) => Dispatcher.UIThread.Post(() => { input.Focus(); input.SelectAll(); });
        }
        var cancel = ActionButton("Отмена","fari.prompt.cancel",() => dialog.Close(null),quiet:true);
        cancel.IsCancel=true;
        var ok = ActionButton(accept,"fari.prompt.accept",() => dialog.Close(input?.Text?.Trim() ?? "ok"),primary:true);
        if (input != null)
        {
            void Validate() => ok.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
            input.TextChanged += (_,_) => Validate();
            Validate();
            ok.IsDefault=true;
        }
        var actions = Row(12,cancel,ok);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        stack.Children.Add(actions);
        dialog.Content=stack;
        return await dialog.ShowDialog<string?>(parent);
    }

    internal static void Label(Control control,string name) => AutomationProperties.SetName(control,name);
    internal static async Task CopyAsync(Control control,string value)
    {
        if (TopLevel.GetTopLevel(control)?.Clipboard is not { } clipboard) throw new IOException("Буфер обмена недоступен.");
        await clipboard.SetTextAsync(value);
    }
}
