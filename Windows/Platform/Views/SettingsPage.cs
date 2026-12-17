using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;

namespace Fari;

// SettingsChanged notifies the page of updated snapshots, including library
// sizes calculated by the host off the UI thread. "speakers" uses SpeakerService.
public interface ISettingsHost
{
    AppThemeMode ThemeMode { get; set; }
    string Model { get; set; }
    DictationStorage DictationStorage { get; set; }
    string DictationSourceName { get; }
    double DictationGain { get; set; }
    void OpenDictationSource();
    // The host opens the source only on request, never stores samples and
    // reports the first level (including silence) when the source is ready.
    Task CheckDictationInputAsync(IProgress<float> level, CancellationToken ct);
    bool CloseToTray { get; set; }
    bool AutoSpeakers { get; set; }
    AutomationSettings Automation { get; }
    StyleProfile Style { get; }
    IReadOnlyList<string> AvailableModels { get; }
    bool SpeakersInstalled { get; }
    string LibraryPath { get; }
    long? LibraryBytes { get; }
    long? FreeBytes { get; }
    event Action? SettingsChanged;

    Task InstallModelAsync(string model, IProgress<double> progress, CancellationToken ct);
    Task RemoveModelAsync(string model, CancellationToken ct);
    Task ChooseLibraryAsync(bool copy);
    void RevealLibrary();
    void OpenCleanup();
    void OpenStyles();
    void OpenAutomation();
}

public sealed partial class SettingsPage : UserControl
{
    private enum Section { General, Recognition, Automation, Storage }
    private static readonly (Section Section, string Name, Symbol Icon)[] Categories =
    [
        (Section.General, "Основные", Symbol.Sliders),
        (Section.Recognition, "Распознавание", Symbol.Wave),
        (Section.Automation, "Автоматизация", Symbol.Clock),
        (Section.Storage, "Хранение", Symbol.Folder)
    ];

    private const string Prefix = "fari.settings.";
    private readonly ISettingsHost host;
    private readonly Grid panes = GridOf("184,1,*", space: 20);
    private readonly StackPanel menu = Stack(5);
    private readonly ScrollViewer scroll = Scroll(new Border());
    private readonly TextBlock notice = Note("", 13);
    private readonly ProgressBar bar = new() { Height = 4, Minimum = 0, Maximum = 1, Foreground = Fari.Theme.Accent };
    private readonly TextBlock activity = Txt("", 12, Fari.Theme.Secondary);
    private readonly Button stop;
    private readonly Border status;
    private readonly Grid alert;
    private Section section;
    private bool compact;
    private bool multipleColumns;
    private bool attached;
    private bool copying;
    private bool removing;
    private string? pending;
    private CancellationTokenSource? operation;
    private double fraction;
    private int refreshPending;

    public SettingsPage(ISettingsHost host)
    {
        this.host = host;
        Background = Fari.Theme.Base;
        Foreground = Fari.Theme.Ink;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        var root = GridOf("*", "Auto,Auto,*");
        var header = root.Put(GridOf("*,Auto", space: 16));
        header.Margin = new Thickness(0, 0, 0, 16);
        header.Put(Txt("Настройки", 28, bold: true));
        string version = "Fari  " + typeof(SettingsPage).Assembly.GetName().Version?.ToString(3);
        header.Put(Identify(Txt(version, 12, Fari.Theme.Secondary), Prefix + "version", version), 1);

        alert = GridOf("20,*,32", space: 8);
        alert.Margin = new Thickness(0, 0, 0, 10);
        alert.IsVisible = false;
        alert.Put(Icon(Symbol.Warning, Fari.Theme.Error));
        notice.Foreground = Fari.Theme.Error;
        alert.Put(Identify(notice, Prefix + "notice", "Операция в настройках"), 1);
        alert.Put(IconButton(Symbol.Close, "Скрыть сообщение", Prefix + "dismiss", () => ShowError(null)), 2);
        var progress = GridOf("*,Auto", space: 16);
        progress.Put(Stack(7, activity, Identify(bar, Prefix + "progress", "Загрузка модели")));
        stop = progress.Put(ActionButton("Отменить", Prefix + "cancel", () =>
        {
            stop!.IsEnabled = false;
            operation?.Cancel();
        }, quiet: true), 1);
        status = Surface(progress, 10);
        status.Margin = new Thickness(0, 0, 0, 10);
        status.IsVisible = false;
        root.Put(Stack(8, alert, status), row: 1);

        panes.MaxWidth = 1540;
        var navigation = Scroll(menu);
        panes.Put(navigation);
        panes.Put(new Border { Background = Fari.Theme.Border }, 1);
        panes.Put(scroll, 2);
        root.Put(panes, row: 2);
        Content = root;

        AttachedToVisualTree += (_, _) =>
        {
            attached = true;
            inputOwner = TopLevel.GetTopLevel(this) as Window;
            if (inputOwner != null) inputOwner.PropertyChanged += OwnerChanged;
            host.SettingsChanged += RequestRefresh;
            LayoutPanes(true);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            attached = false;
            StopInputCheck();
            if (inputOwner != null) inputOwner.PropertyChanged -= OwnerChanged;
            inputOwner = null;
            host.SettingsChanged -= RequestRefresh;
        };
        SizeChanged += (_, _) => LayoutPanes(false);
    }

    private void LayoutPanes(bool force)
    {
        bool narrow = Bounds.Width < 925;
        bool wide = Bounds.Width >= 1210;
        if (!force && compact == narrow && multipleColumns == wide) return;
        compact = narrow;
        multipleColumns = wide;
        panes.ColumnDefinitions = new ColumnDefinitions(narrow ? "158,1,*" : wide ? "213,1,*" : "185,1,*");
        panes.ColumnSpacing = narrow ? 12 : wide ? 28 : 20;
        MenuItems();
        Refresh();
    }

    internal void OpenRecognition() => ShowSection(Section.Recognition);

    private void ShowSection(Section next)
    {
        if (section != next)
        {
            StopInputCheck();
            section = next;
            MenuItems();
            Refresh();
        }
        scroll.ScrollToHome();
    }

    private void MenuItems()
    {
        menu.Children.Clear();
        foreach (var category in Categories)
        {
            var selected = section == category.Section;
            var button = ActionButton(category.Name, Prefix + "nav." + category.Section,
                () => ShowSection(category.Section), quiet: true);
            var tint = selected ? Fari.Theme.Accent : Fari.Theme.Secondary;
            button.Content = Row(9, Icon(category.Icon, tint), Txt(category.Name, 13, selected ? Fari.Theme.Ink : tint, selected));
            button.Background = selected ? Fari.Theme.Selection : Brushes.Transparent;
            button.Padding = new Thickness(compact ? 9 : 12, 9);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            Avalonia.Automation.AutomationProperties.SetName(button, category.Name + (selected ? ", выбрано" : ""));
            menu.Children.Add(button);
        }
    }

    private void RequestRefresh()
    {
        if (Interlocked.Exchange(ref refreshPending, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref refreshPending, 0);
            if (attached) Refresh();
        }, DispatcherPriority.Background);
    }

    private void Refresh()
    {
        if (section == Section.General)
        {
            var current = new GeneralState(host.ThemeMode, host.CloseToTray, host.DictationStorage, host.Style.Style,
                host.DictationSourceName, multipleColumns);
            if (current == generalState)
            {
                SyncGain();
                return;
            }
            if (inputCheck != null && generalState?.Source != current.Source) StopInputCheck();
            generalState = current;
        }
        else generalState = null;
        scroll.Content = section switch
        {
            Section.Recognition => Recognition(), Section.Storage => Storage(),
            Section.Automation => Automation(), _ => General()
        };
    }

    private void ShowError(string? text)
    {
        alert.IsVisible = !string.IsNullOrWhiteSpace(text);
        notice.Text = text ?? "";
    }

    private void Perform(Action action)
    {
        ShowError(null);
        try { action(); }
        catch (Exception ex) { ShowError(ex.Message); }
        RequestRefresh();
    }

    private Control Columns(Control first, Control second)
    {
        if (!multipleColumns) return Stack(18, first, second);
        var grid = GridOf("*,*", space: 20);
        grid.Put(first);
        grid.Put(second, 1);
        grid.VerticalAlignment = VerticalAlignment.Top;
        return grid;
    }

    private static StackPanel Group(string title, params Control[] rows)
    {
        var items = Stack(13);
        foreach (var row in rows)
        {
            if (items.Children.Count != 0) items.Children.Add(Rule());
            items.Children.Add(row);
        }
        return Stack(10, Txt(title, 16, bold: true), Surface(items, 17));
    }

    private static TextBlock Heading(string text)
    {
        var heading = Txt(text, 13, bold: true);
        heading.MaxLines = 0;
        heading.TextWrapping = TextWrapping.Wrap;
        return heading;
    }

    private static Grid Setting(string title, string? hint, Control action)
    {
        var grid = GridOf("*,Auto", space: 13);
        var labels = Stack(4, Heading(title));
        if (!string.IsNullOrWhiteSpace(hint)) labels.Children.Add(Note(hint));
        grid.Put(labels);
        action.VerticalAlignment = VerticalAlignment.Center;
        grid.Put(action, 1);
        return grid;
    }

    private Control Switch(string title, string hint, string key, bool value, Action<bool> update, bool enabled = true)
    {
        var toggle = Identify(new ToggleSwitch
        {
            IsChecked = value, IsEnabled = enabled, OnContent = "", OffContent = "",
            MinWidth = 0, Width = 48, HorizontalAlignment = HorizontalAlignment.Right
        }, Prefix + key, title);
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (toggle.IsEnabled) Perform(() => update(toggle.IsChecked == true));
        };
        return Setting(title, hint, toggle);
    }

    private Button Action(string title, string key, Action action, Symbol? icon = null, bool quiet = false)
        => ActionButton(title, Prefix + key, () => Perform(action), icon, quiet: quiet);

    private Control General()
    {
        var theme = Segments(Prefix + "theme", ["Как в системе", "Светлая", "Темная"],
            (int)host.ThemeMode, index => Perform(() => host.ThemeMode = (AppThemeMode)index));
        var appearance = Group("Приложение",
            Stack(8, Heading("Оформление"), theme),
            Switch("Сворачивать в трей", "Закрытие окна оставит Fari доступной в области уведомлений.",
                "tray", host.CloseToTray, value => host.CloseToTray = value));
        var input = InputPanel();
        var storage = DictationStoragePanel();
        if (TranscriptModels.TinyOnly)
        {
            var local = Note("Звук и текст обрабатываются на этом компьютере.");
            return multipleColumns ? Columns(Stack(18, appearance, local), Stack(18, input, storage))
                : Stack(18, input, storage, appearance, local);
        }
        var style = host.Style.Style switch
        {
            TranscriptStyle.Clean => "Чистовая диктовка", TranscriptStyle.Personal => "Мой стиль", _ => "Исходный текст"
        };
        var text = Group("Стиль текста",
            Setting("Диктовки и расшифровки", style, Action("Настроить", "styles", host.OpenStyles, Symbol.Text)));
        var privacy = Note("Звук и текст обрабатываются на этом компьютере. Интернет нужен для загрузки дополнительных моделей.");
        return multipleColumns ? Columns(Stack(18, appearance, text, privacy), Stack(18, input, storage))
            : Stack(18, input, storage, appearance, text, privacy);
    }

    private Control Automation()
    {
        var settings = host.Automation;
        var list = new List<Control>();
        foreach (var (command, label) in ShortcutCatalog.Names)
        {
            if (!settings.Hotkeys.TryGetValue(command, out var shortcut)) continue;
            var badge = new Border
            {
                Child = Txt(shortcut.ToString(), 12, Fari.Theme.Ink, true), Background = Fari.Theme.Raised,
                Padding = new Thickness(9, 5), CornerRadius = new CornerRadius(7)
            };
            var hint = command == PlatformCommand.DictateToggle
                ? settings.HoldToDictate ? "Удерживай до конца фразы" : "Нажми еще раз, чтобы завершить"
                : null;
            list.Add(Setting(label, hint, badge));
        }
        if (list.Count == 0) list.Add(Note("Глобальные сочетания не назначены."));
        list.Add(Setting("Сочетания и правила", "Esc отменяет вставку во время диктовки.",
            Action("Настроить", "rules", host.OpenAutomation, Symbol.Sliders)));
        var shortcuts = Group("Сочетания клавиш", [.. list]);
        static string CountText(int count, int total) => total == 0 ? "Нет правил" : $"Активно {count} из {total}";
        var rules = Group("Автоматический запуск",
            Setting("Звонки", "Fari проверяет активность микрофона и звука только для выбранных приложений.",
                Txt(CountText(settings.Calls.Count(r => r.Enabled), settings.Calls.Count), 13, Fari.Theme.Secondary)),
            Setting("Расписание", "Записи начинаются по местному времени, пока Fari запущена.",
                Txt(CountText(settings.Schedules.Count(r => r.Enabled), settings.Schedules.Count), 13, Fari.Theme.Secondary)),
            Setting("При входе в Windows", null, Txt(settings.LaunchAtLogin ? "Запускать" : "Не запускать", 13, Fari.Theme.Secondary)),
            Setting("Ссылки на записи", null, Txt(settings.RegisterProtocol ? "Открывать в Fari" : "Выключены", 13, Fari.Theme.Secondary)));
        return Columns(shortcuts, rules);
    }

    private Control Storage()
    {
        var path = Identify(new SelectableTextBlock
        {
            Text = host.LibraryPath, Foreground = Fari.Theme.Ink, FontSize = 13, TextWrapping = TextWrapping.Wrap,
            MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis
        }, Prefix + "path", "Папка библиотеки");
        ToolTip.SetTip(path, host.LibraryPath);
        var space = GridOf("*,*", space: 15);
        space.Put(Stack(4, Note("Библиотека"), Txt(SizeText(host.LibraryBytes), 19, bold: true)));
        space.Put(Stack(4, Note("Свободно на диске"), Txt(SizeText(host.FreeBytes), 19, bold: true)), 1);
        var location = Group("Библиотека записей", Stack(9, path,
            Action("Показать в Проводнике", "reveal", host.RevealLibrary, Symbol.Folder)), space);
        var open = Action("Выбрать", "choose", () => _ = ChangeLibraryAsync(false));
        var copy = Action("Копировать", "copy", () => _ = ChangeLibraryAsync(true));
        var cleanup = Action("Открыть", "cleanup", host.OpenCleanup);
        open.IsEnabled = copy.IsEnabled = cleanup.IsEnabled = !copying;
        var operations = Group("Управление файлами",
            Setting("Другая библиотека", "Открыть существующую библиотеку или создать новую.", open),
            Setting("Скопировать библиотеку", "Сохранить копию в другой папке. Исходные записи останутся на месте.", copy),
            Setting("Очистка и восстановление", "Проверить состояние записей и выбрать, что оставить.", cleanup));
        return Columns(location, operations);
    }

    private async Task ChangeLibraryAsync(bool copy)
    {
        if (copying) return;
        copying = true;
        RequestRefresh();
        try { await host.ChooseLibraryAsync(copy); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { copying = false; RequestRefresh(); }
    }

    internal static string SizeText(long? size)
    {
        if (!size.HasValue) return "Уточняется";
        if (size.Value < 0) return "Нет данных";
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ", "ЭБ"];
        double value = size.Value;
        int index = 0;
        while (value >= 1000 && index < units.Length - 1) { value /= 1000; ++index; }
        return value.ToString(value >= 10 || index == 0 ? "0" : "0.##",
            System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " " + units[index];
    }
}
