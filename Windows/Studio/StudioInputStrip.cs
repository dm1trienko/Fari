using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

// Keep only recent peak values, not audio. These survive a pause, theme switch,
// or layout rebuild, and are discarded on stop or a change of input device.
internal sealed class StudioPeakHistory
{
    internal float[] Samples { get; } = new float[280];
    internal int Next { get; private set; }
    internal int Revision { get; private set; }
    private SourceLevel? _last;
    private string? _uid;

    internal void Update(RecorderSource input, SourceLevel? level, RecordingPhase phase)
    {
        bool clear = input.Muted || phase is RecordingPhase.Idle or RecordingPhase.Stopping or RecordingPhase.Starting;
        if (_uid != input.Uid || clear)
        {
            _uid = input.Uid;
            if (_last != null)
            {
                _last = null;
                Array.Clear(Samples);
                Next = 0;
                Revision++;
            }
        }
        if (clear || phase == RecordingPhase.Paused || level == null || ReferenceEquals(level, _last)) return;
        _last = level;
        Samples[Next] = float.IsFinite(level.Peak) ? Math.Clamp(level.Peak, 0, 1) : 0;
        Next = (Next + 1) % Samples.Length;
        Revision++;
    }
}

internal sealed class StudioMeter(StudioPeakHistory history) : Control
{
    private int _revision = -1;
    internal void Update()
    {
        if (_revision == history.Revision) return;
        _revision = history.Revision;
        InvalidateVisual();
    }

    public override void Render(DrawingContext dc)
    {
        int n = Math.Min(history.Samples.Length, (int)Bounds.Width / 4);
        var quiet = new Pen(Palette.Border, 2, lineCap: PenLineCap.Round);
        var signal = new Pen(Palette.Accent, 2, lineCap: PenLineCap.Round);
        double y = Bounds.Height / 2;
        for (int i = 0; i < n; i++)
        {
            float level = history.Samples[(history.Next + history.Samples.Length - n + i) % history.Samples.Length];
            double x = (i + 0.5) * Bounds.Width / n;
            double amplitude = Math.Max(0.1, (y - 1) * Math.Sqrt(level));
            dc.DrawLine(level > 0.002 ? signal : quiet, new Point(x, y - amplitude), new Point(x, y + amplitude));
        }
    }
}

internal sealed class StudioInputStrip : Grid
{
    private readonly StudioSession _session;
    private readonly StudioMeter _meter;
    private readonly TextBlock _caption;
    private readonly TextBlock _name;
    private readonly Button _mute;
    private readonly Button? _microphone;
    private readonly Slider _gain;
    private readonly Button _reset;
    private readonly Button _effects;
    private readonly Button? _output;
    private readonly CheckBox? _record;
    private readonly CheckBox? _transcribe;
    private bool _sync;
    private bool? _wasMuted;
    private bool? _wasProcessed;
    private readonly bool _inspector;
    private double _lastGain = -1;
    private string? _lastName;
    internal Guid Id { get; }

    internal static ColumnDefinitions MixerColumns()
    {
        var columns = new ColumnDefinitions("32,2.7*,*,96,48,57,58,99,31,31");
        columns[1].MinWidth = 148;
        columns[1].MaxWidth = 201;
        return columns;
    }

    internal StudioInputStrip(StudioSession session, RecorderSource source, bool mixer = false, bool inspector = false)
    {
        _session = session;
        _inspector = inspector;
        Id = source.Id;
        string key = $"studio.track.{Id:D}";
        ColumnDefinitions = mixer ? MixerColumns() : new ColumnDefinitions("32,194,*,110,52,31,31");
        ColumnSpacing = mixer ? 4 : 7;
        Height = mixer || inspector ? 59 : 57;
        _mute = IconButton(Symbol.Mic, "Выключить в Fari", key + ".mute", () => session.Mute(Id));
        _mute.CornerRadius = new CornerRadius(16);
        this.Put(_mute);
        _name = Txt(source.Name, 13, bold: true);
        _caption = Identify(Txt("", 11.5, Palette.Secondary), key + ".status", "Состояние источника");
        Control identity = _name;
        if (source.Kind == RecorderSourceKind.Microphone)
        {
            var mic = PopupButton("Выбрать микрофон", key + ".input", b => StudioFlyouts.Sources(b, session, Id));
            var label = GridOf("*,17");
            label.Put(_name);
            label.Put(Icon(Symbol.Down, Palette.Secondary, 13), 1);
            _microphone = mic;
            mic.Content = label;
            mic.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            mic.HorizontalAlignment = HorizontalAlignment.Stretch;
            mic.MinHeight = 19;
            mic.Padding = default;
            identity = mic;
        }
        var description = Stack(3, identity, _caption);
        description.VerticalAlignment = VerticalAlignment.Center;
        this.Put(description, 1);
        _meter = this.Put(Identify(new StudioMeter(session.Peaks(Id)) { Height = 30 }, key + ".meter", "Уровень звука " + source.Name), 2);
        _gain = Identify(new Slider
        {
            Minimum = 0, Maximum = 200, SmallChange = 1, LargeChange = 10, TickFrequency = 1,
            IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center
        }, key + ".gain", "Усиление " + source.Name);
        ToolTip.SetTip(_gain, "Громкость на выходах и в обработанной версии. Оригинал сохраняет исходный уровень.");
        _gain.ValueChanged += (_, e) =>
        {
            if (!_sync) session.Edit(Id, s => s.Gain = Math.Round(e.NewValue) / 100);
        };
        this.Put(_gain, 3);
        _reset = ActionButton("", key + ".reset", () => session.Edit(Id, s => s.Gain = 1), quiet: true);
        _reset.Padding = default;
        _reset.FontSize = 12;
        _reset.Foreground = Palette.Secondary;
        AutomationProperties.SetName(_reset, "Вернуть 100 % · " + source.Name);
        ToolTip.SetTip(_reset, "Вернуть 100 %");
        this.Put(_reset, 4);
        if (mixer)
        {
            var ports = StudioRouting.Ports(session.Profile, session.Host.Devices).Take(2).ToArray();
            _record = this.Put(BusToggle(ports[0], source.Name), 5);
            _transcribe = this.Put(BusToggle(ports[1], source.Name), 6);
            _output = this.Put(PopupButton("Выходы", key + ".outputs", b => StudioFlyouts.Outputs(b, session, Id)), 7);
            _output.HorizontalAlignment = HorizontalAlignment.Stretch;
            _output.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        }
        _effects = IconButton(Symbol.Sliders, "Обработка · " + source.Name, key + ".effects", EditEffects);
        this.Put(_effects, mixer ? 8 : 5);
        var more = PopupButton("Действия · " + source.Name, key + ".more", b => StudioFlyouts.SourceActions(b, session, Id));
        more.Content = Icon(Symbol.Menu);
        this.Put(more, mixer ? 9 : 6);
        Update(source);
    }

    private CheckBox BusToggle(StudioPort port, string title)
    {
        var box = Identify(new CheckBox
        {
            MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Center
        }, $"studio.track.{Id:D}.{port.Key}", $"{port.Name} · {title}");
        ToolTip.SetTip(box, port.Description);
        box.IsCheckedChanged += (_, _) =>
        {
            if (!_sync && _session.Source(Id) is { } source && box.IsChecked != port.Connected(source))
                _session.Toggle(Id, port);
        };
        return box;
    }

    private void EditEffects()
    {
        if (_session.Source(Id) is { } source)
            ShowFlyout(_effects, new RecorderEffectsEditor(source.Effects, next => _session.Edit(Id, s => s.Effects = next)));
    }

    internal static Symbol KindIcon(RecorderSource s) => s.Kind switch
    {
        RecorderSourceKind.Microphone => Symbol.Mic, RecorderSourceKind.Application => Symbol.App, _ => Symbol.System
    };

    internal static bool Missing(StudioSession session, RecorderSource input)
    {
        if (input.Muted || session.Status.Phase != RecordingPhase.Idle ||
            (!input.Record && input.OutputUids.Count == 0)) return false;
        var devices = session.Host.Devices;
        if (ReferenceEquals(devices, AudioDevices.Empty)) return false;
        return input.Kind switch
        {
            RecorderSourceKind.Microphone => !devices.Inputs.Any(d =>
                input.Uid == null ? d.IsDefault : StudioRouting.Same(d.Uid, input.Uid)),
            RecorderSourceKind.Application => !devices.Applications.Any(a => StudioRouting.Same(a.Uid, input.Uid)),
            _ => false
        };
    }

    internal static string Detail(StudioSession session, RecorderSource input, SourceLevel? level)
    {
        if (input.Muted) return "Выключен в Fari";
        if (input.Redirect) return "Выбери «Передавать копию»";
        if (session.Status.Phase == RecordingPhase.Paused) return "Пауза";
        if (session.Status.Phase != RecordingPhase.Idle && !string.IsNullOrEmpty(level?.Detail)) return level.Detail;
        if (Missing(session, input))
            return input.Kind == RecorderSourceKind.Application ? "Приложение закрыто" : "Микрофон недоступен";
        if (!input.Record) return input.OutputUids.Count > 0 ? "Только вывод" : "Нет подключений";
        if (input.Kind == RecorderSourceKind.System && session.Profile.Sources.Any(s => s.Kind == RecorderSourceKind.Application))
            return "Без выбранного приложения";
        return input.Transcribe && session.Profile.AutoTranscribe ? "Звук и текст" : "Отдельная дорожка";
    }

    internal void Update(RecorderSource input)
    {
        IsEnabled = !_session.Locked;
        var level = _session.Status.Levels.FirstOrDefault(l => l.Id == Id);
        string info = Detail(_session, input, level);
        string detail = info;
        bool issue = level?.Fault == true || input.Redirect || Missing(_session, input);
        if (_inspector && !input.Muted && !issue &&
            StudioRouting.Summary(input.Effects) is { Length: > 0 } chain)
        {
            detail = chain;
            info = StudioRouting.Summary(input.Effects, compact: true);
        }
        if (_name.Text != input.Name || ToolTip.GetTip(_name) == null)
        {
            _name.Text = input.Name;
            ToolTip.SetTip(_name, input.Name);
        }
        if (_caption.Text != info)
        {
            _caption.Text = info;
            ToolTip.SetTip(_caption, detail);
            AutomationProperties.SetName(_caption, detail);
        }
        _caption.Foreground = issue ? Palette.Error : Palette.Secondary;
        _meter.Update();
        if (_wasMuted != input.Muted || _lastName != input.Name)
        {
            _wasMuted = input.Muted;
            _lastName = input.Name;
            if (_microphone != null)
            {
                AutomationProperties.SetName(_microphone, "Выбрать микрофон · " + input.Name);
                ToolTip.SetTip(_microphone, "Сменить или убрать микрофон · " + input.Name);
            }
            AutomationProperties.SetName(_gain, "Усиление " + input.Name);
            AutomationProperties.SetName(_effects, "Обработка · " + input.Name);
            ToolTip.SetTip(_effects, "Обработка · " + input.Name);
            AutomationProperties.SetName(_meter, "Уровень звука " + input.Name);
            AutomationProperties.SetName(_reset, "Вернуть 100 % · " + input.Name);
            _mute.Background = input.Muted ? Palette.Raised : Palette.Selection;
            _mute.Content = Icon(input.Muted ? Symbol.Muted : KindIcon(input), input.Muted ? Palette.Error : Palette.Accent);
            string action = input.Muted ? "Включить в Fari" : "Выключить в Fari";
            ToolTip.SetTip(_mute, action);
            AutomationProperties.SetName(_mute, action + " · " + input.Name);
        }
        if (_wasProcessed != input.Effects.Enabled)
        {
            _wasProcessed = input.Effects.Enabled;
            _effects.Content = Icon(Symbol.Sliders, input.Effects.Enabled ? Palette.Accent : Palette.Secondary);
            _effects.Background = input.Effects.Enabled ? Palette.Selection : Brushes.Transparent;
        }
        _sync = true;
        try
        {
            if (_lastGain != input.Gain)
            {
                _lastGain = input.Gain;
                _gain.Value = Math.Round(input.Gain * 100);
                _reset.Content = $"{_gain.Value:0} %";
            }
            if (_record != null && _transcribe != null && _output != null)
            {
                _record.IsChecked = input.Record;
                _transcribe.IsChecked = input.Transcribe && input.Record;
                string output = input.OutputUids.Count == 0 ? "Без копии" :
                    _session.Host.Devices.Outputs.FirstOrDefault(o => StudioRouting.Same(o.Uid, input.OutputUids[0]))?.Name
                    ?? "Отключен";
                if (input.OutputUids.Count > 1) output += $" +{input.OutputUids.Count - 1}";
                if (_output.Content is not TextBlock text || text.Text != output)
                {
                    _output.Content = Txt(output, 12, Palette.Accent);
                    ToolTip.SetTip(_output, output);
                }
            }
        }
        finally { _sync = false; }
    }
}
