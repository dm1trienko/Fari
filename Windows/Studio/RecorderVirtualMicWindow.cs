using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Styling;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

/// <summary>A temporary microphone-only route, independent of all saved profiles.</summary>
public sealed class RecorderVirtualMicWindow : Window
{
    private readonly IStudioHost _host;
    private readonly ComboBox _input;
    private readonly ComboBox _cable;
    private readonly ToggleSwitch _clean;
    private readonly Button _reload;
    private readonly Button _start;
    private readonly Button _cancel;
    private readonly TextBlock _instructions;
    private readonly TextBlock _warning;
    private AudioEndpoint[] _microphones = [];
    private AudioEndpoint[] _outputs = [];
    private string? _selectedInput;
    private string? _selectedOutput;
    private string? _error;
    private bool _sync;
    private bool _busy;
    private bool _open;
    private bool _starting;

    public RecorderVirtualMicWindow(IStudioHost host)
    {
        _host = host;
        Title = "Виртуальный микрофон · Fari";
        Width = 516;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SyncTheme();
        Background = Palette.Base;
        Foreground = Palette.Ink;
        var header = GridOf("*,31");
        header.Put(Txt("Виртуальный микрофон", 21, bold: true));
        _reload = header.Put(IconButton(Symbol.Reset, "Обновить устройства", "studio.virtual.refresh",
            () => _ = ReloadAsync()), 1);

        _input = Picker("input", "Физический микрофон", "Выбери микрофон");
        _cable = Picker("output", "Виртуальный выход", "Выбери кабель");
        _clean = Identify(new ToggleSwitch
        {
            IsChecked = true, OnContent = "", OffContent = "", MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center
        }, "studio.virtual.clean", "Чистая речь");
        var process = GridOf("*,Auto", space: 6);
        process.Put(Stack(2, Txt("Чистая речь"), Txt("Убирает гул и выравнивает громкость", 12, Palette.Secondary)));
        process.Put(_clean, 1);
        var routes = Stack(11, Field(Symbol.Mic, "Микрофон", _input), Field(Symbol.Cable, "Кабель", _cable),
            Rule(), process);
        _instructions = Identify(Note("", 13), "studio.virtual.help", "Подключение в звонке");
        _warning = Identify(Note("", 12), "studio.virtual.warning", "Предупреждение");
        _warning.Foreground = Palette.Error;
        _warning.MaxLines = 3;
        var actions = GridOf("Auto,*,Auto");
        _cancel = actions.Put(ActionButton("Отмена", "studio.virtual.cancel", Close));
        _start = actions.Put(ActionButton("Передавать без записи", "studio.virtual.start",
            () => _ = StartAsync(), primary: true), 2);
        var content = Stack(15, header, Surface(routes, 15), _instructions,
            Note("Чтобы избежать эха, оставь звук собеседников в наушниках. Настройки звука Windows не изменятся."),
            _warning, actions);
        content.Margin = new Thickness(22, 18, 22, 21);
        Content = content;

        _input.SelectionChanged += (_, _) =>
        {
            if (_sync) return;
            _selectedInput = _microphones.ElementAtOrDefault(_input.SelectedIndex)?.Uid;
            _error = null;
            UpdateState();
        };
        _cable.SelectionChanged += (_, _) =>
        {
            if (_sync) return;
            _selectedOutput = _outputs.ElementAtOrDefault(_cable.SelectedIndex)?.Uid;
            _error = null;
            UpdateState();
        };
        KeyDown += (_, e) =>
        {
            if (!e.Handled && e.Key == Key.Escape && !_starting && !_input.IsDropDownOpen && !_cable.IsDropDownOpen)
            { e.Handled = true; Close(); }
        };
        Opened += (_, _) =>
        {
            _open = true;
            _host.Changed += UpdateDevices;
            Palette.Changed += SyncTheme;
            UpdateDevices();
            _ = ReloadAsync();
        };
        Closed += (_, _) =>
        {
            _open = false;
            _host.Changed -= UpdateDevices;
            Palette.Changed -= SyncTheme;
        };
    }

    private void SyncTheme() =>
        RequestedThemeVariant = Palette.Dark ? ThemeVariant.Dark : ThemeVariant.Light;

    private static ComboBox Picker(string key, string name, string placeholder) =>
        Identify(new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center,
            PlaceholderText = placeholder, FontSize = 13, MaxDropDownHeight = 235,
            Foreground = Palette.Ink, Background = Palette.Base, BorderBrush = Palette.Border,
            CornerRadius = new CornerRadius(8)
        }, "studio.virtual." + key, name);

    private static Grid Field(Symbol symbol, string label, Control field)
    {
        var row = GridOf("19,91,*", space: 8);
        row.Put(StudioVisuals.Icon(symbol, Palette.Secondary));
        row.Put(Txt(label), 1);
        row.Put(field, 2);
        return row;
    }

    private async Task ReloadAsync()
    {
        if (_busy) return;
        _busy = true;
        _error = null;
        UpdateState();
        try { await _host.RefreshDevicesAsync(); }
        catch (Exception ex) { _error = ex.Message; }
        finally { _busy = false; if (_open) UpdateDevices(); }
    }

    private static AudioEndpoint[] Available(IReadOnlyList<AudioEndpoint> values, bool isVirtual) =>
        values.Where(e => !string.IsNullOrWhiteSpace(e.Uid))
            .GroupBy(e => e.Uid, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
            .Select(g => g.Single()).Where(e => e.IsVirtual == isVirtual).ToArray();

    private void UpdateDevices()
    {
        var devices = _host.Devices;
        var inputs = Available(devices.Inputs, isVirtual: false);
        var outputs = Available(devices.Outputs, isVirtual: true);
        if (!_microphones.SequenceEqual(inputs) || !_outputs.SequenceEqual(outputs))
        {
            // Use the current input as a hint only once. If a selected endpoint
            // disappears, require an explicit choice before selecting a different UID.
            if (_selectedInput == null && _microphones.Length == 0)
            {
                string? current = _host.Profile.Sources.FirstOrDefault(s => s.Kind == RecorderSourceKind.Microphone)?.Uid;
                _selectedInput = (inputs.FirstOrDefault(e => StudioRouting.Same(e.Uid, current)) ??
                    inputs.FirstOrDefault(e => e.IsDefault) ?? inputs.FirstOrDefault())?.Uid;
            }
            if (_selectedOutput == null && _outputs.Length == 0) _selectedOutput = outputs.FirstOrDefault()?.Uid;
            _microphones = inputs;
            _outputs = outputs;
            _sync = true;
            try
            {
                Populate(_input, inputs, _selectedInput);
                Populate(_cable, outputs, _selectedOutput);
            }
            finally { _sync = false; }
        }
        UpdateState();
    }

    private static void Populate(ComboBox picker, AudioEndpoint[] choices, string? selected)
    {
        picker.ItemsSource = choices.Select((d, index) =>
            choices.Count(c => c.Name == d.Name) > 1 ? $"{d.Name} · {index + 1}" : d.Name).ToArray();
        picker.SelectedIndex = Array.FindIndex(choices, e => StudioRouting.Same(e.Uid, selected));
    }

    // A render endpoint and its capture side usually have unrelated IDs.
    // Only name a known cable pair when Windows actually lists both sides.
    internal static string Instructions(AudioDevices devices, AudioEndpoint? output)
    {
        if (output != null)
        {
            foreach (var stem in new[] { "CABLE", "CABLE-A", "CABLE-B", "CABLE-C", "CABLE-D" })
            {
                if (!output.Name.StartsWith(stem + " Input", StringComparison.OrdinalIgnoreCase)) continue;
                string other = stem + " Output";
                if (devices.Inputs.Any(d => d.IsVirtual && d.Name.StartsWith(other, StringComparison.OrdinalIgnoreCase)))
                    return $"В приложении для звонков выбери микрофон «{other}». Fari передаст только звук выбранного микрофона.";
            }
        }
        return "В приложении для звонков выбери парный вход кабеля в качестве микрофона. Fari передаст только звук выбранного микрофона.";
    }

    private void UpdateState()
    {
        var input = _microphones.FirstOrDefault(e => StudioRouting.Same(e.Uid, _selectedInput));
        var output = _outputs.FirstOrDefault(e => StudioRouting.Same(e.Uid, _selectedOutput));
        bool idle = _host.Status.Phase == RecordingPhase.Idle && !_host.VirtualMicActive;
        _reload.IsEnabled = !_busy;
        _input.IsEnabled = !_busy && _microphones.Length != 0;
        _cable.IsEnabled = !_busy && _outputs.Length != 0;
        _clean.IsEnabled = !_busy;
        _cancel.IsEnabled = !_starting;
        _start.IsEnabled = idle && !_busy && input != null && output != null && !StudioRouting.Same(input.Uid, output.Uid);
        ToolTip.SetTip(_input, input?.Name);
        ToolTip.SetTip(_cable, output?.Name);
        _instructions.Text = _outputs.Length == 0
            ? "Виртуальный кабель не найден. Нужен установленный в Windows виртуальный аудиокабель. После подключения обнови список."
            : _microphones.Length == 0
                ? "Подключи физический микрофон и обнови список. Виртуальный вход здесь использовать нельзя."
                : Instructions(_host.Devices, output);
        string? warning = _error;
        if (warning == null && !_starting)
        {
            if (!idle) warning = "Сначала заверши текущую сессию.";
            else if (input == null && _microphones.Length > 0) warning = "Микрофон отключен. Выбери другой.";
            else if (output == null && _outputs.Length > 0) warning = "Кабель отключен. Выбери другой.";
            else if (input != null && output != null && StudioRouting.Same(input.Uid, output.Uid))
                warning = "Вход и выход должны быть разными устройствами.";
        }
        _warning.Text = warning ?? "";
        _warning.IsVisible = warning != null;
        ToolTip.SetTip(_warning, warning);
        AutomationProperties.SetName(_warning, _warning.Text);
        AutomationProperties.SetName(_instructions, _instructions.Text);
    }

    private async Task StartAsync()
    {
        if (_busy || !_start.IsEnabled || _selectedInput is not { } micId || _selectedOutput is not { } outputId) return;
        _busy = true;
        _error = null;
        UpdateState();
        try
        {
            await _host.RefreshDevicesAsync();
            if (!_open) return;
            var input = Available(_host.Devices.Inputs, isVirtual: false).FirstOrDefault(e => StudioRouting.Same(micId, e.Uid));
            var output = Available(_host.Devices.Outputs, isVirtual: true).FirstOrDefault(e => StudioRouting.Same(outputId, e.Uid));
            if (input == null || output == null || StudioRouting.Same(micId, outputId))
            {
                _error = "Список устройств изменился. Проверь микрофон и кабель.";
                return;
            }
            if (_host.Status.Phase != RecordingPhase.Idle || _host.VirtualMicActive) return;
            var mic = RecorderSource.Mic(input.Uid, input.Name) with
            {
                Record = false, Transcribe = false, Redirect = false, OutputUids = [output.Uid],
                Effects = _clean.IsChecked == true ? RecorderEffects.Voice : new RecorderEffects()
            };
            _starting = true;
            UpdateState();
            await _host.StartVirtualMicAsync(mic, output);
            if (!_open)
            {
                // A native close may race a device opening. Do not leave this
                // request transmitting after the user has dismissed its dialog.
                if (_host.VirtualMicActive && _host.Profile.Sources.Any(s => s.Id == mic.Id))
                    await _host.StopAsync();
                return;
            }
            if (_host.VirtualMicActive) Close();
            else _error = _host.Warning ?? "Передача не началась. Проверь выбранные устройства.";
        }
        catch (Exception ex) { _error = ex.Message; }
        finally
        {
            _busy = false;
            _starting = false;
            if (_open) UpdateDevices();
        }
    }
}
