using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Fari.Tests;

public static class StorageTests
{
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("Storage: " + message);
    }

    public static void Run()
    {
        Dispatcher.UIThread.VerifyAccess();
        string root = Directory.CreateTempSubdirectory("fari-storage-").FullName;
        try
        {
            using var library = new RecordingLibrary(root) { MinimumFreeBytes = 0 };
            library.Load();
            Exercise(library);
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("PASS: storage preview, age and volume, pins, confirmation, partial move, reveal, restore");
    }

    private static void Exercise(RecordingLibrary library)
    {
        Guid Sample(string title, int days, int mb, bool pinned = false)
        {
            var mic = RecorderSource.Mic("test", "Микрофон");
            var item = new RecorderSession
            {
                Title = title, Date = DateTimeOffset.UtcNow.AddDays(-days), Pinned = pinned,
                Finished = true, Duration = mb * 10,
                Tracks = [new RecorderTrack { Source = mic, File = mic.Filename, Duration = mb * 10, Bytes = mb * 1_000_000 }]
            };
            library.Create(item);
            library.Release(item.Id);
            return item.Id;
        }
        var pinned = Sample("Закрепленная", 380, 31, true);
        var first = Sample("Встреча редакции", 320, 28);
        var second = Sample("Разговор о новых проектах", 170, 41);
        Sample("Интервью с архитектором", 95, 12);
        Sample("Заметки к лекции", 33, 9);
        Sample("Запись за прошлую неделю", 8, 22);
        int calls = 0;
        bool partial = true, failReveal = true;
        string? path = null;
        void Move(Guid[] ids, bool restore)
        {
            Dispatcher.UIThread.VerifyAccess();
            calls++;
            foreach (var id in ids)
            {
                if (restore) library.Restore(id);
                else library.Trash(id);
                if (partial) { partial = false; throw new IOException("Сбой переноса"); }
            }
        }
        var window = new StorageWindow(library, Move, folder =>
        {
            if (failReveal) throw new IOException("Сбой открытия");
            path = folder;
        });
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        T Find<T>(string id) where T : Control => window.GetVisualDescendants().OfType<T>()
            .FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == "fari.storage." + id)
            ?? throw new InvalidOperationException("Missing storage control " + id);
        void Click(string key)
        {
            Button button = Find<Button>(key);
            Check(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, "Inaccessible button " + key);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout();
        }
        void Snapshot(string name)
        {
            Layout();
            string? directory = Environment.GetEnvironmentVariable("FARI_FILE_SNAPSHOTS");
            if (string.IsNullOrEmpty(directory)) return;
            Directory.CreateDirectory(directory);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Layout();
            using var image = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame");
            image.Save(Path.Combine(directory, name + ".png"));
        }
        bool dark = Theme.Dark;
        window.Show();
        try
        {
            Layout();
            var list = Find<ListBox>("list");
            var error = Find<TextBlock>("error");
            Guid[] Shown() => list.Items.Cast<RecorderSession>().Select(item => item.Id).ToArray();
            Check(Shown().Length == 4 && !Shown().Contains(pinned), "Wrong first preview");
            Check(!Find<Button>("review").IsEnabled, "An action was ready without selection");
            list.Focus();
            window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.Control);
            Layout();
            Check(list.SelectedItems?.Count == 4, "Ctrl+A did not select the visible candidates");
            list.UnselectAll();
            list.SelectedIndex = 0;
            Layout();
            Check(Find<Grid>("row." + first).GetVisualDescendants().OfType<CheckBox>().Single().IsChecked == true,
                "The visual checkmark did not mirror the list selection");
            Snapshot("storage");
            Click("review");
            Check(calls == 0 && !list.IsVisible && Find<Grid>("pending." + first).IsEffectivelyVisible,
                "Missing explicit preview");
            Snapshot("storage-confirm");
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Layout();
            Check(window.IsVisible && list.IsVisible && list.SelectedIndex == 0 && calls == 0, "Escape did not undo the preview");
            Click("review");
            library.Update(first, x => x.Pinned = true);
            Click("confirm");
            Check(error.IsVisible && calls == 0 && !Shown().Contains(first), "A newly pinned item was moved");
            library.Update(first, x => x.Pinned = false);
            Find<ComboBox>("age").SelectedIndex = 0;
            Layout();
            Check(Shown().Length == 5 && !Shown().Contains(pinned), "No age restriction should allow manual selection");
            Find<ComboBox>("limit").SelectedIndex = 1;
            Layout();
            Check(Shown().SequenceEqual(new[] { first, second }), "Size does not match the library policy");
            Click("all");
            Check(list.SelectedItems!.Count == 2, "Select all");
            Click("all");
            Check(!Find<Button>("review").IsEnabled, "Clear selection");
            Click("all");
            Click("review");
            Click("cancel");
            Check(list.SelectedItems.Count == 2 && calls == 0, "Back lost selection");
            Click("review");
            Click("confirm");
            Check(error.IsVisible && error.Text == "Сбой переноса" && library.TrashItems.Count == 1 &&
                  calls == 1 && Shown().Length == 1 && list.SelectedItems.Count == 0, "Partial failure lost or retried");
            Click("all");
            Click("review");
            Click("confirm");
            Check(!error.IsVisible && calls == 2 && library.TrashItems.Count == 2 && !list.IsVisible, "Capacity target");
            Click("tab.1");
            Check(Shown().Length == 2 && !Find<ComboBox>("age").IsEffectivelyVisible, "Trash uses age filter");
            Click("reveal." + first);
            Check(error.IsVisible && error.Text == "Сбой открытия", "Explorer error not shown");
            failReveal = false;
            Click("reveal." + first);
            Check(path == library.TrashDirectoryFor(first) && Directory.Exists(path) && !error.IsVisible,
                "Revealed an unexpected directory");
            window.Width = window.MinWidth; window.Height = window.MinHeight;
            Theme.SetDark(true);
            window.RequestedThemeVariant = ThemeVariant.Dark;
            Layout();
            Click("all");
            Snapshot("storage-trash");
            Click("review");
            Check(calls == 2, "Restored without confirmation");
            Click("confirm");
            Check(calls == 3 && library.TrashItems.Count == 0 && library.Sessions.Count == 6 &&
                library.Session(pinned)?.Pinned == true && File.Exists(Path.Combine(library.DirectoryFor(first), "session.json")),
                "Restoration lost content");
        }
        finally
        {
            Theme.SetDark(dark);
            window.Close();
        }
    }
}
