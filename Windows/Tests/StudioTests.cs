using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Fari.Tests;

/// <summary>Headless interactions only. No WASAPI endpoints, real folders or audio files.</summary>
public static class StudioTests
{
    public static async Task Run()
    {
        Dispatcher.UIThread.VerifyAccess();
        bool dark = Theme.Dark;
        try
        {
            Routes();
            Peaks();
            Page();
            Menus();
            VirtualMicrophone();
            Graph();
            Effects();
            Overlay();
            await StudioVirtualHostTests.Run();
        }
        finally { Theme.SetDark(dark); }
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException("Studio UI: " + reason);
    }

    private sealed class Frame : IDisposable
    {
        private readonly Window _window;
        internal Frame(Control content, int width, int height, bool dark = false)
        {
            Theme.SetDark(dark);
            _window = content as Window ?? new Window
            {
                Content = content, Background = Theme.Base, Width = width, Height = height,
                SystemDecorations = SystemDecorations.None
            };
            _window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            _window.Show();
            Flush();
        }

        private Frame(Window opened) { _window = opened; Flush(); }
        internal Frame VirtualDialog() => new(_window.OwnedWindows.OfType<RecorderVirtualMicWindow>().Single());
        internal bool Has(string id) => _window.GetVisualDescendants().OfType<Control>()
            .Any(c => c.IsEffectivelyVisible && AutomationProperties.GetAutomationId(c) == id);
        public void Dispose() { if (_window.IsVisible) _window.Close(); Dispatcher.UIThread.RunJobs(); }

        internal void Flush()
        {
            Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        }

        internal void Resize(int width, int height, bool dark)
        {
            _window.Width = width;
            _window.Height = height;
            Theme.SetDark(dark);
            _window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Flush();
        }

        internal void Snapshot(string name)
        {
            string? directory = Environment.GetEnvironmentVariable("FARI_STUDIO_SNAPSHOTS");
            if (string.IsNullOrWhiteSpace(directory)) return;
            Directory.CreateDirectory(directory);
            Flush();
            using var frame = _window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No Skia frame.");
            frame.Save(Path.Combine(directory, name + ".png"));
        }

        internal Control Find(string id) =>
            Lookup(id) ?? throw new InvalidOperationException("Missing studio control: " + id);

        internal Control? Lookup(string id)
        {
            var controls = _window.GetVisualDescendants().OfType<Control>();
            var result = controls.FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == id);
            if (result != null) return result;
            foreach (var anchor in controls)
                if (FlyoutBase.GetAttachedFlyout(anchor) is Flyout { IsOpen: true, Content: Control body } &&
                    body.GetVisualDescendants().OfType<Control>()
                        .FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == id) is { } child)
                    return child;
            return null;
        }

        private Point Center(string id, TopLevel root)
        {
            var control = Find(id);
            var position = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root);
            Check(position.HasValue && control.IsEffectivelyVisible && control.Bounds.Width > 0 && control.Bounds.Height > 0 &&
                  new Rect(root.ClientSize).Contains(position.Value), "Control outside viewport: " + id);
            return position!.Value;
        }

        internal void Click(string id)
        {
            var root = TopLevel.GetTopLevel(Find(id)) ?? throw new InvalidOperationException("Detached: " + id);
            var point = Center(id, root);
            root.MouseMove(point);
            root.MouseDown(point, MouseButton.Left);
            root.MouseUp(point, MouseButton.Left);
            Flush();
        }

        internal void CheckMixerDialog()
        {
            Click("fari.record.mixer");
            var editor = _window.OwnedWindows.Single(w => w.Content is RecorderMixer);
            var done = editor.GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetAutomationId(b) == "fari.mixer.done");
            done.Focus();
            editor.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            (editor.IsVisible ? editor : _window).KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Flush();
            Check(!_window.OwnedWindows.Contains(editor), "Mixer dialog did not close on Escape");
        }

        internal void Drag(string from, string to)
        {
            var a = Center(from, _window);
            var b = Center(to, _window);
            _window.MouseMove(a);
            _window.MouseDown(a, MouseButton.Left);
            _window.MouseMove(new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2), RawInputModifiers.LeftMouseButton);
            _window.MouseMove(b, RawInputModifiers.LeftMouseButton);
            _window.MouseUp(b, MouseButton.Left);
            Flush();
        }

        internal void Key(string id, PhysicalKey key)
        {
            var control = Find(id);
            Check(!string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)), "Missing accessible label: " + id);
            Check(control.Focus(), "Cannot focus " + id);
            _window.KeyPressQwerty(key, RawInputModifiers.None);
            _window.KeyReleaseQwerty(key, RawInputModifiers.None);
            Flush();
        }
    }

    private static void Routes()
    {
        var host = new StudioFixture();
        var profile = host.Profile;
        var devices = host.Devices;
        var mic = profile.Sources[0];
        var app = profile.Sources[1];
        var cable = StudioRouting.Ports(profile, devices).Single(p => p.IsVirtual);
        var phones = StudioRouting.Ports(profile, devices).Single(p => p.Key == StudioFixture.Phones.Uid);
        Check(StudioRouting.CanAdd(profile, devices, RecorderSource.Mic()) != null, "Default microphone duplicated");
        Check(StudioRouting.CanAdd(profile, devices, RecorderSource.App("CALL.EXE", "Duplicate")) != null,
            "Same Windows app added twice");
        Check(StudioRouting.CanAdd(profile, devices, RecorderSource.System) == null, "System + one app rejected");
        Check(phones.Confirmation(mic) != null && cable.Confirmation(app) != null,
            "Feedback risks require confirmation");
        var system = RecorderSource.System;
        profile.Sources.Add(system);
        Check(StudioRouting.CanAdd(profile, devices, RecorderSource.App("other", "Other")) != null,
            "System + two applications can double-count sound");
        Check(StudioRouting.CanToggle(profile, devices, mic.Id, phones) != null,
            "System + one application must not monitor");
        profile.Sources.Remove(app);
        Check(StudioRouting.CanToggle(profile, devices, mic.Id, phones) == null, "Safe monitoring prohibited");
        var legacy = devices with { ProcessLoopback = false };
        Check(StudioRouting.CanToggle(profile, legacy, mic.Id, phones) != null &&
            StudioRouting.CanAdd(profile, legacy, app) != null, "Unsupported app capture enabled");
        mic.Uid = StudioFixture.VirtualMic.Uid;
        Check(StudioRouting.CanToggle(profile, devices, mic.Id, cable) != null, "Cable loop enabled");
        mic.OutputUids.Add("vanished");
        var missing = StudioRouting.Ports(profile, devices).Single(p => p.Missing);
        Check(StudioRouting.CanToggle(profile, devices, system.Id, missing) != null &&
            StudioRouting.CanToggle(profile, devices, mic.Id, missing) == null, "Disconnected output cannot be removed");
        missing.Toggle(mic);
        Check(mic.OutputUids.Count == 0, "Disconnected output removal failed");
    }

    private static void Peaks()
    {
        var input = RecorderSource.Mic();
        var history = new StudioPeakHistory();
        var level = new SourceLevel(input.Id, .75f, "Звук есть");
        history.Update(input, level, RecordingPhase.Recording);
        history.Update(input, level, RecordingPhase.Recording);
        history.Update(input, null, RecordingPhase.Paused);
        Check(history.Next == 1 && history.Samples[0] == .75f, "Paused or repeated meter sample");
        history.Update(input with { Uid = "replacement" }, level with { Peak = .5f }, RecordingPhase.Recording);
        Check(history.Next == 1 && history.Samples[0] == .5f, "Replacement input inherited old meter history");
        history.Update(input, null, RecordingPhase.Idle);
        Check(history.Next == 0 && history.Samples.All(s => s == 0), "Old meter history retained");
    }

    private static void Page()
    {
        var host = new StudioFixture();
        using var frame = new Frame(new RecorderPage(host), 1052, 668);
        frame.Snapshot("record");
        frame.Click("fari.record.recent." + host.Recent[0].Id);
        frame.Click("fari.record.automation");
        Check(host.LastOpened == host.Recent[0].Id && host.AutomationOpened, "Recent or automation navigation");
        frame.Click("fari.record.mode.0");
        frame.Snapshot("record-voice");
        Check(host.Profile.Mode == RecorderMode.Voice && host.Profile.Sources.Count == 1, "Voice mode");
        frame.Key("fari.record.mode.0", PhysicalKey.ArrowRight);
        Check(host.Profile.Mode == RecorderMode.Conversation && frame.Find("fari.record.mode.1").IsFocused,
            "Keyboard selection and focus restoration");
        frame.Resize(752, 498, true);
        frame.Snapshot("record-compact");
        frame.Click("fari.record.library");
        Check(host.LibraryOpened, "Compact history shortcut");
        host.StartProblem = "Выбери источник";
        host.Notify();
        Check(!frame.Find("fari.record.start").IsEnabled, "Invalid profile can record");
        host.StartProblem = null;
        host.Notify();
        frame.Click("fari.record.start");
        Check(host.Status.Phase == RecordingPhase.Recording, "Recording not started");
        string track = $"studio.track.{host.Profile.Sources[0].Id}.";
        var gain = (Slider)frame.Find(track + "gain");
        gain.Value = 78;
        Check(host.Profile.Sources[0].Gain == .78, "Gain not applied");
        int edits = host.Edits;
        for (int i = 1; i <= 160; i++) host.Advance(i / 12d);
        Check(ReferenceEquals(gain, frame.Find(track + "gain")) && host.Edits == edits,
            "Meter ticks rebuilt the active slider or edited the profile");
        frame.Click(track + "reset");
        frame.Click(track + "mute");
        Check(host.Profile.Sources[0].Gain == 1 && host.Profile.Sources[0].Muted, "Mute or gain reset");
        frame.Click(track + "mute");
        frame.CheckMixerDialog();
        frame.Click("fari.record.mark");
        frame.Click("fari.record.pause");
        Check(host.Status.Phase == RecordingPhase.Paused && host.Status.Bookmarks.Count == 1, "Pause or bookmark");
        frame.Snapshot("record-paused");
        frame.Click("fari.record.pause");
        host.Warning = "Микрофон не отвечает. Проверь подключение и разрешения Windows, затем переподключи источник.";
        host.Advance(100, true);
        frame.Flush();
        frame.Snapshot("record-compact-error");
        frame.Click("fari.record.dismiss");
        Check(host.Warning == null && host.Status.Phase == RecordingPhase.Recording, "Dismissal interrupted recording");
        frame.Resize(1392, 808, false);
        for (int i = 0; i < 160; i++) host.Advance(128 + i / 12d);
        frame.Snapshot("record-live");
        frame.Resize(2512, 1348, true);
        for (int i = 0; i < 260; i++) host.Advance(144 + i / 12d);
        frame.Snapshot("record-wide");
        host.Advance(200, true);
        frame.Click("fari.record.finish");
        Check(host.Status.Phase == RecordingPhase.Idle, "Recording not stopped");
        host.ArmAsync().GetAwaiter().GetResult();
        Check(!frame.Find("fari.record.clip").IsEnabled, "Empty clip can be saved");
        host.Advance(12);
        frame.Flush();
        frame.Click("fari.record.clip");
        Check(host.Clip, "Retrospective clip not saved");
    }

    private static void Menus()
    {
        var host = new StudioFixture();
        using var frame = new Frame(new RecorderPage(host), 1052, 668);
        Guid mic = host.Profile.Sources[0].Id;
        string input = $"studio.track.{mic}.input";
        frame.Click(input);
        frame.Click("studio.source.Microphone.");
        Check(host.Profile.Sources[0].Id == mic && host.Profile.Sources[0].Uid == null, "Replaced mic lost its identity");
        var currentDevices = host.Devices;
        host.Devices = currentDevices with { Inputs = [] };
        host.Notify();
        frame.Flush();
        var state = (TextBlock)frame.Find($"studio.track.{mic}.status");
        Check(state.Text == "Микрофон недоступен" && ReferenceEquals(state.Foreground, Theme.Error),
            "Disconnected system microphone appeared available");
        host.StartProblem = "Подключи микрофон или выбери другой в источниках.";
        host.Notify();
        frame.Snapshot("record-no-mic");
        host.StartProblem = null;
        host.Devices = currentDevices;
        host.Notify();
        Check(state.Text != "Микрофон недоступен", "Reconnected mic remained offline");
        frame.Click("fari.record.options");
        frame.Click("studio.settings.fallback");
        frame.Click("studio.virtual");
        using (var dialog = frame.VirtualDialog()) dialog.Click("studio.virtual.cancel");
        Check(!host.VirtualMicActive && host.Profile.Sources[0].OutputUids.Count == 0, "Cancel rewired a saved profile");
        frame.Click($"studio.track.{mic}.more");
        frame.Click("studio.outputs");
        frame.Click($"studio.output.{StudioFixture.Cable.Uid}");
        Check(host.Profile.FallbackMic && host.Profile.Sources[0].OutputUids.Count == 1, "Fallback and virtual mic");
        frame.Click(input);
        Check(!frame.Find("studio.source.Microphone." + StudioFixture.VirtualMic.Uid).IsEnabled,
            "Replacing a routed mic with the opposite end of the cable must be blocked");
        frame.Click("studio.input.remove");
        Check(host.Profile.Sources.Count == 1, "Cannot remove mic from input picker");
        host.Devices = currentDevices with { ProcessLoopback = false };
        frame.Click("fari.record.add");
        var search = (TextBox)frame.Find("studio.source.search");
        Check(search.Watermark == "Микрофон или звук компьютера" &&
            frame.Lookup("studio.source.Application." + StudioFixture.App.Uid) == null, "Offered application capture without WASAPI support");
        host.Devices = currentDevices;
        frame.Click("studio.refresh");
        Check(search.Watermark == "Микрофон или приложение" &&
            frame.Find("studio.source.Application." + StudioFixture.App.Uid) is Button, "Did not refresh application capture availability");
        search.Text = "ноут";
        frame.Flush();
        frame.Click("studio.source.Microphone." + StudioFixture.Mic.Uid);
        Check(host.Profile.Sources.Count == 2 && host.Profile.Sources[1].Id != mic, "Microphone insertion");
        host.Devices = currentDevices with { Inputs = [new AudioEndpoint("backup", "Встроенный", IsDefault: true)] };
        host.Notify();
        var hint = (TextBlock)frame.Find("fari.record.hint");
        Check(hint.Text?.Contains("попробует") == true, "Opt-in fallback missing");
        host.Devices = currentDevices with { Inputs = [StudioFixture.VirtualMic with { IsDefault = true }] };
        host.Notify();
        Check(hint.Text?.Contains("попробует") == false, "A virtual endpoint must not be suggested as fallback");
        host.Devices = currentDevices;
        host.Notify();
        frame.Click("fari.record.quality");
        frame.Click("studio.quality.Speech");
        Check(host.Profile.Quality == RecorderQuality.Speech, "Quality change");
        frame.Click("fari.record.folder");
        frame.Click("studio.folder.new");
        ((TextBox)frame.Find("studio.name")).Text = "Проект";
        frame.Flush();
        frame.Click("studio.submit");
        Check(host.Profile.FolderId == host.Folders.Last().Id, "New folder selection");
        frame.Click("fari.record.folder");
        frame.Click("studio.folder.child");
        ((TextBox)frame.Find("studio.name")).Text = "Встречи";
        frame.Flush();
        frame.Click("studio.submit");
        Check(host.Folders.Last().Path == "Проект / Встречи" && host.Profile.FolderId == host.Folders.Last().Id,
            "Nested folder selection");
        frame.Click("fari.record.presets");
        frame.Click("studio.preset.save");
        ((TextBox)frame.Find("studio.name")).Text = "Интервью";
        frame.Flush();
        frame.Click("studio.submit");
        Check(host.Presets.Single().Name == "Интервью", "Preset save");
        frame.Click("fari.record.buffer");
        ((ComboBox)frame.Find("studio.buffer.duration")).SelectedIndex = 1;
        frame.Click("studio.buffer.enable");
        Check(host.Status.Phase == RecordingPhase.Buffering && host.Profile.BufferSeconds == 120,
            "Retrospective recording duration");
    }

    private static void VirtualMicrophone()
    {
        var host = new StudioFixture();
        host.UseMode(RecorderMode.Custom);
        var original = host.Profile;
        original.Sources[0].OutputUids.Add(StudioFixture.Phones.Uid);
        var otherMic = new AudioEndpoint("usb", "USB-микрофон");
        var otherCable = new AudioEndpoint("vb.b", "CABLE-B Input", IsVirtual: true);
        var devices = host.Devices with
        {
            Inputs = [StudioFixture.Mic, StudioFixture.VirtualMic, otherMic, new("vb.b.in", "CABLE-B Output", IsVirtual: true)],
            Outputs = [StudioFixture.Phones, StudioFixture.Cable, otherCable]
        };
        host.Devices = devices;
        using var frame = new Frame(new RecorderPage(host), 1052, 668);
        int edits = host.Edits;
        frame.Click("fari.record.presets");
        frame.Click("studio.preset.virtual");
        using (var dialog = frame.VirtualDialog())
        {
            var input = (ComboBox)dialog.Find("studio.virtual.input");
            var output = (ComboBox)dialog.Find("studio.virtual.output");
            Check(input.ItemCount == 2 && output.ItemCount == 2, "Wrong device types offered by virtual mic");
            input.SelectedIndex = 1;
            output.SelectedIndex = 1;
            dialog.Flush();
            Check(((TextBlock)dialog.Find("studio.virtual.help")).Text?.Contains("CABLE-B Output") == true,
                "Specific paired cable not shown");
            dialog.Snapshot("record-virtual");
            dialog.Click("studio.virtual.start");
        }
        Check(host.VirtualMicActive && host.Status.Phase == RecordingPhase.Monitoring, "Virtual monitoring failed");
        var active = host.Profile.Sources.Single();
        Check(active.Uid == otherMic.Uid && active.OutputUids.SequenceEqual([otherCable.Uid]) &&
            active.Effects.Enabled && active.Effects.Compression && !active.Record && !active.Transcribe &&
            host.Edits == edits, "Unexpected virtual source or profile edit");
        for (int i = 0; i < 140; i++) host.Advance(i / 12d);
        frame.Flush();
        frame.Snapshot("record-virtual-live");
        frame.Resize(752, 498, true);
        frame.Snapshot("record-virtual-compact");
        Check(AutomationProperties.GetName(frame.Find("fari.record.time"))?.StartsWith("Время передачи") == true,
            "Screen reader announced a recording while only monitoring");
        Check(!frame.Has("fari.record.start") && !frame.Has("fari.record.mixer") &&
            !frame.Has("fari.record.add") && frame.Has("studio.virtual.meter"), "Temporary route can be rewired");
        using (var overlay = new Frame(new RecorderOverlay(host), 352, 62, true))
        {
            Check(!overlay.Has("fari.hud.start") && overlay.Has("fari.hud.stop"), "Overlay can accidentally record");
            overlay.Snapshot("record-virtual-overlay");
        }
        frame.Click("fari.record.stop");
        Check(ReferenceEquals(host.Profile, original) && original.Sources.Count == 2 &&
            original.Sources[0].OutputUids.SequenceEqual([StudioFixture.Phones.Uid]), "Custom profile lost");
        frame.Click("fari.record.mode.0");
        var voice = host.Profile;
        frame.Click("fari.record.presets");
        frame.Click("studio.preset.virtual");
        using (var dialog = frame.VirtualDialog())
        {
            var output = (ComboBox)dialog.Find("studio.virtual.output");
            var start = dialog.Find("studio.virtual.start");
            dialog.Snapshot("record-virtual-dark");
            host.Devices = devices with { Outputs = [StudioFixture.Phones] };
            host.Notify();
            dialog.Flush();
            Check(output.ItemCount == 0 && !start.IsEnabled, "Physical speakers offered without virtual cable");
            dialog.Snapshot("record-virtual-empty");
            host.Devices = devices with { Outputs = [otherCable, otherCable] };
            host.Notify();
            Check(output.ItemCount == 0 && !start.IsEnabled, "Ambiguous cable UID accepted");
            host.Devices = devices with { Outputs = [otherCable, StudioFixture.Phones] };
            host.Notify();
            Check(output.SelectedIndex == -1 && !start.IsEnabled, "Disconnected cable silently replaced");
            output.SelectedIndex = 0;
            host.Devices = host.Devices with { Inputs = [StudioFixture.VirtualMic] };
            host.Notify();
            Check(!start.IsEnabled, "Virtual input substituted for a physical microphone");
            host.Devices = devices;
            host.Notify();
            dialog.Flush();
            host.OnRefresh = () => host.Devices = devices with { Outputs = [otherCable with { IsVirtual = false }] };
            dialog.Click("studio.virtual.start");
            Check(!host.VirtualMicActive && host.VirtualStarts == 1, "Stale request reached a physical output");
            host.OnRefresh = null;
            host.Devices = devices;
            host.Notify();
            dialog.Click("studio.virtual.clean");
            dialog.Click("studio.virtual.start");
        }
        Check(host.VirtualMicActive && !host.Profile.Sources.Single().Effects.Enabled, "Clean speech toggle ignored");
        frame.Click("fari.record.stop");
        Check(ReferenceEquals(host.Profile, voice) && voice.Sources.Single().Uid == null &&
            voice.Sources.Single().OutputUids.Count == 0, "Voice recorder profile changed");

        // A user can close a native window while the audio engine is opening.
        var pending = new TaskCompletionSource();
        host.PendingVirtual = pending.Task;
        frame.Click("fari.record.presets");
        frame.Click("studio.preset.virtual");
        using (var dialog = frame.VirtualDialog()) dialog.Click("studio.virtual.start");
        pending.SetResult();
        frame.Flush();
        Check(!host.VirtualMicActive && host.Status.Phase == RecordingPhase.Idle && ReferenceEquals(host.Profile, voice),
            "Closing the dialog during startup left a microphone active");
    }

    private static void Graph()
    {
        var host = new StudioFixture();
        var original = host.Profile;
        Guid mic = original.Sources[0].Id, app = original.Sources[1].Id;
        var mixer = new RecorderMixer(host, true);
        bool closed = false;
        mixer.CloseRequested += () => closed = true;
        using var frame = new Frame(mixer, 845, 556, true);
        string cable = "fari.mixer.output." + StudioFixture.Cable.Uid;
        frame.Drag($"fari.mixer.grip.{mic}", cable);
        Check(host.Profile.Sources[0].OutputUids.SequenceEqual([StudioFixture.Cable.Uid]) &&
              original.Sources[0].OutputUids.Count == 0, "Graph drag or snapshot isolation");
        frame.Key($"fari.mixer.input.{app}", PhysicalKey.Enter);
        frame.Key("fari.mixer.output.record", PhysicalKey.Space);
        Check(!host.Profile.Sources[1].Record && !host.Profile.Sources[1].Transcribe, "Record off must disable text");
        frame.Click("fari.mixer.output.text");
        Check(host.Profile.Sources[1].Record && host.Profile.Sources[1].Transcribe, "Text on must enable record");
        frame.Click($"fari.mixer.input.{mic}");
        frame.Snapshot("record-graph");
        frame.Click("fari.mixer.mode.0");
        frame.Click($"studio.track.{mic}.text");
        Check(host.Profile.Sources[0].Record && !host.Profile.Sources[0].Transcribe, "Table out of sync");
        frame.Resize(735, 480, false);
        frame.Click("fari.mixer.autoText");
        Check(!host.Profile.AutoTranscribe && host.Profile.Sources[1].Transcribe, "Auto-text erased track selection");
        frame.Click("fari.mixer.autoText");
        frame.Snapshot("record-mixer-narrow");
        frame.Resize(784, 520, false);
        frame.Snapshot("record-mixer");
        frame.Click("fari.mixer.mode.1");
        frame.Click(cable);
        Check(host.Profile.Sources[0].OutputUids.Count == 0, "Cannot disconnect output");
        frame.Click("fari.mixer.output." + StudioFixture.Phones.Uid);
        Check(host.Profile.Sources[0].OutputUids.Count == 0, "Physical microphone monitoring without warning");
        frame.Click("studio.cancel");
        frame.Click("fari.mixer.output." + StudioFixture.Phones.Uid);
        frame.Click("studio.confirm");
        Check(host.Profile.Sources[0].OutputUids.Contains(StudioFixture.Phones.Uid), "Confirmed monitoring");
        frame.Click("fari.mixer.done");
        Check(closed, "Mixer cannot close");
    }

    private static void Effects()
    {
        var current = RecorderEffects.Voice;
        using var frame = new Frame(new RecorderEffectsEditor(current, next => current = next), 355, 365);
        frame.Drag("effects.stage.Compression.grip", "effects.stage.HighPass.grip");
        Check(current.Stages[0] == RecorderStage.Compression, "Effect drag failed");
        frame.Key("effects.stage.Compression.grip", PhysicalKey.ArrowDown);
        Check(current.Stages[1] == RecorderStage.Compression, "Keyboard effect reordering");
        ((Slider)frame.Find("effects.bass")).Value = 5;
        frame.Click("effects.order");
        Check(current.Order == null && current.Bass == 5 && current.Enabled, "Order reset erased effects");
        frame.Snapshot("record-effects");
        frame.Click("effects.reset");
        Check(!current.Enabled && current.Bass == 0, "Reset did not bypass processing");
        frame.Click("effects.voice");
        Check(current.Enabled && current.Compression && current.Order == null, "Voice processing profile");
    }

    private static void Overlay()
    {
        var host = new StudioFixture();
        host.StartAsync().GetAwaiter().GetResult();
        host.Advance(165);
        var overlay = new RecorderOverlay(host);
        bool restored = false;
        overlay.RestoreRequested += () => restored = true;
        using var frame = new Frame(overlay, 352, 62, true);
        frame.Snapshot("record-overlay");
        frame.Click("fari.hud.mark");
        frame.Click("fari.hud.pause");
        frame.Click("fari.hud.restore");
        Check(restored && host.Status.Bookmarks.Count == 1 && host.Status.Phase == RecordingPhase.Paused,
            "Overlay controls");
        frame.Click("fari.hud.stop");
        Check(host.Status.Phase == RecordingPhase.Idle, "Overlay cannot stop recording");
    }
}
