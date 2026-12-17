using Palette = Fari.Theme;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;

namespace Fari;

public sealed class RecorderEffectsEditor : UserControl
{
    private RecorderEffects _effects;
    private readonly Action<RecorderEffects> _commit;
    private const double Pitch = 37;

    public RecorderEffectsEditor(RecorderEffects current, Action<RecorderEffects> commit)
    {
        _effects = current.DeepCopy();
        _commit = commit;
        Width = 330;
        Build();
    }

    private void Apply(RecorderEffects next)
    {
        _effects = next;
        _commit(next.DeepCopy());
    }

    private void Build(RecorderStage? focus = null)
    {
        var active = Identify(new CheckBox { Content = "Обработка", IsChecked = _effects.Enabled }, "effects.enabled", "Обработка");
        var fields = Stack(7);
        fields.IsEnabled = _effects.Enabled;
        active.IsCheckedChanged += (_, _) =>
        {
            fields.IsEnabled = active.IsChecked == true;
            Apply(_effects with { Enabled = fields.IsEnabled });
        };
        var first = GridOf("*,Auto,Auto", space: 6);
        first.Put(active);
        first.Put(ActionButton("Для речи", "effects.voice", () => { Apply(RecorderEffects.Voice); Build(); }), 1);
        first.Put(IconButton(Symbol.Reset, "Сбросить обработку", "effects.reset", () => { Apply(new()); Build(); }), 2);

        var header = GridOf("*,Auto");
        header.Put(Txt("Порядок эффектов", 13, bold: true));
        var order = ActionButton("По умолчанию", "effects.order", () => { Apply(_effects with { Order = null }); Build(); },
            quiet: true, tint: Palette.Accent);
        order.IsEnabled = !_effects.Stages.SequenceEqual(Enum.GetValues<RecorderStage>());
        ToolTip.SetTip(order, "Вернуть порядок, сохранив настройки");
        header.Put(order, 1);
        fields.Children.Add(header);
        var stages = Stack(0);
        foreach (var stage in _effects.Stages) stages.Children.Add(StageRow(stage, focus));
        fields.Children.Add(stages);
        fields.Children.Add(Rule());
        fields.Children.Add(Tone("Басы", "bass", _effects.Bass, v => Apply(_effects with { Bass = v })));
        fields.Children.Add(Tone("Высокие", "treble", _effects.Treble, v => Apply(_effects with { Treble = v })));
        Content = Stack(10, first, fields, Note("Эффекты слышны в обработанной версии и на выбранных выходах. Оригинал сохраняется отдельно."));
    }

    private Control StageRow(RecorderStage stage, RecorderStage? focus)
    {
        string key = $"effects.stage.{stage}";
        var settings = _effects.Stages;
        int index = settings.ToList().IndexOf(stage);
        var grid = GridOf("28,*,31,31");
        grid.Height = Pitch;
        string title = StudioRouting.Label(stage);
        void Move(int change)
        {
            var next = StudioRouting.Move(_effects, stage, change);
            if (ReferenceEquals(next, _effects)) return;
            Apply(next);
            Build(stage);
        }
        var grip = Identify(new Border
        {
            Background = Brushes.Transparent, Focusable = true, Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
            Child = Icon(Symbol.Menu, Palette.Secondary, 15), CornerRadius = new CornerRadius(6)
        }, key + ".grip", $"{title}, позиция {index + 1} из {settings.Count}");
        ToolTip.SetTip(grip, "Перетащи строку или используй клавиши вверх и вниз");
        grip.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down) { e.Handled = true; Move(e.Key == Key.Up ? -1 : 1); }
        };
        Point? start = null;
        double offset = 0;
        var shift = new TranslateTransform();
        void Clear()
        {
            start = null;
            grid.ZIndex = 0;
            grid.Background = null;
            shift.Y = 0;
        }
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(this);
            offset = 0;
            grip.Focus();
            e.Pointer.Capture(grip);
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (start is not { } origin) return;
            offset = Math.Clamp(e.GetPosition(this).Y - origin.Y, -index * Pitch, (settings.Count - 1 - index) * Pitch);
            grid.ZIndex = 1;
            grid.Background = Palette.Selection;
            grid.RenderTransform = shift;
            shift.Y = offset;
        };
        grip.PointerReleased += (_, e) =>
        {
            if (!start.HasValue) return;
            int delta = (int)Math.Round(offset / Pitch, MidpointRounding.AwayFromZero);
            Clear();
            e.Pointer.Capture(null);
            e.Handled = true;
            Move(delta);
        };
        grip.PointerCaptureLost += (_, _) => Clear();
        grid.Put(grip);
        if (focus == stage) Dispatcher.UIThread.Post(() => grip.Focus(), DispatcherPriority.Loaded);
        if (stage == RecorderStage.Tone)
        {
            grid.Put(Row(6, Icon(Symbol.Sliders), Txt(title)), 1);
        }
        else
        {
            bool value = stage switch
            {
                RecorderStage.HighPass => _effects.HighPass, RecorderStage.NoiseReduction => _effects.NoiseReduction,
                _ => _effects.Compression
            };
            var toggle = Identify(new CheckBox { Content = title, IsChecked = value, FontSize = 13 }, key, title);
            toggle.IsCheckedChanged += (_, _) =>
            {
                bool on = toggle.IsChecked == true;
                Apply(stage switch
                {
                    RecorderStage.HighPass => _effects with { HighPass = on },
                    RecorderStage.NoiseReduction => _effects with { NoiseReduction = on },
                    _ => _effects with { Compression = on }
                });
            };
            grid.Put(toggle, 1);
        }
        grid.Put(IconButton(Symbol.Up, "Поднять · " + title, key + ".up", () => Move(-1)), 2).IsEnabled = index > 0;
        grid.Put(IconButton(Symbol.Down, "Опустить · " + title, key + ".down", () => Move(1)), 3)
            .IsEnabled = index < settings.Count - 1;
        return grid;
    }

    private static Grid Tone(string title, string name, double value, Action<double> change)
    {
        var line = GridOf("66,*,48", space: 6);
        line.Put(Txt(title));
        var slider = Identify(new Slider
        {
            Minimum = -12, Maximum = 12, Value = Math.Clamp(value, -12, 12), TickFrequency = 1,
            IsSnapToTickEnabled = true, SmallChange = 1, LargeChange = 3, Height = 30
        }, "effects." + name, title);
        var readout = Txt($"{value:+0;-0;0} дБ", 12, Palette.Secondary);
        readout.HorizontalAlignment = HorizontalAlignment.Right;
        slider.ValueChanged += (_, e) =>
        {
            double next = Math.Round(e.NewValue);
            change(next);
            readout.Text = $"{next:+0;-0;0} дБ";
        };
        line.Put(slider, 1);
        line.Put(readout, 2);
        return line;
    }
}
