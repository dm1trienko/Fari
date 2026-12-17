using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Fari.Tests;

// Run only inside the Avalonia.Headless test host. No Windows services, keyboard
// registrations, external windows or persisted preferences participate.
public static class PlatformViewTests
{
    private sealed class Fixture : IAutomationHost
    {
        public AutomationSettings Automation { get; private set; } = new();
        public IReadOnlyList<RecorderProfile> Profiles { get; } = [new RecorderProfile
        {
            Name = "Созвоны", Mode = RecorderMode.Conversation,
            Sources = [RecorderSource.Mic(), RecorderSource.System]
        }];
        public AudioDevices Devices => AudioDevices.Empty with
        {
            Applications = [new AudioApplication("demo", "Пример", 12)], ProcessLoopback = true
        };
        public IReadOnlyList<string> SaveAutomation(AutomationSettings settings)
        {
            Automation = settings;
            return [];
        }
    }

    public static void Run()
    {
        var host = new Fixture();
        var window = new AutomationWindow(host);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        T Control<T>(string id) where T : Avalonia.Controls.Control => window.GetVisualDescendants().OfType<T>()
            .Single(x => AutomationProperties.GetAutomationId(x) == "automation." + id);
        void Click(string id)
        {
            Control<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        try
        {
            Click("mode.1");
            Control<ComboBox>("mods.Bookmark").SelectedIndex = 1;
            Click("tabs.1");
            Click("addCall");
            Control<ComboBox>("call.app").SelectedIndex = 0;
            Click("save");
            Click("tabs.2");
            Click("addSchedule");
            Control<NumericUpDown>("minutes").Value = 15;
            Click("save");
            Click("tabs.3");
            Control<CheckBox>("login").IsChecked = true;
            if (host.Automation.Calls.Count != 0 || host.Automation.LaunchAtLogin)
                throw new InvalidOperationException("The automation draft leaked before Save.");
            Click("save");
            var result = host.Automation;
            if (result.Calls.Single().Automatic || result.Calls.Single().Profile.Sources.Last().Uid != "demo" ||
                result.Calls.Single().Profile.Sources.Any(s => s.Kind == RecorderSourceKind.System) || !result.LaunchAtLogin || result.RegisterProtocol ||
                result.HoldToDictate || !result.Hotkeys.ContainsKey(PlatformCommand.Bookmark) ||
                result.Schedules.Single().Minutes != 15 || result.Schedules.Single().Profile.Sources.Count != 2)
                throw new InvalidOperationException("Automation settings did not survive the editor.");
        }
        finally { if (window.IsVisible) window.Close(); }
    }
}
