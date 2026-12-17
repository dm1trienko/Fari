using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using System.Globalization;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

/// <summary>Manual preview. Limits only suggest items and are never applied automatically.</summary>
public sealed class StorageWindow : Window
{
    private const string Prefix = "fari.storage.";
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly int[] Ages = [0, 7, 30, 90, 180, 365];
    private static readonly long[] Limits = [0, 100_000_000, 500_000_000, 1_000_000_000, 5_000_000_000,
        10_000_000_000, 25_000_000_000, 50_000_000_000, 100_000_000_000];
    private readonly RecordingLibrary library;
    private readonly Action<Guid[], bool> move;
    private readonly Action<string> reveal;
    private readonly ContentControl tabs = new() { Width = 244 };
    private readonly TextBlock totals = Txt("", 12, Palette.Secondary);
    private readonly TextBlock explanation = Note("");
    private readonly TextBlock question = Txt("", 16, bold: true);
    private readonly ItemsControl reviewItems = new()
    {
        ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel())
    };
    private readonly ScrollViewer reviewPanel;
    private readonly TextBlock error = Identify(Note(""), Prefix + "error", "Ошибка");
    private readonly TextBlock selection = Txt("", 13, Palette.Ink, true);
    private readonly TextBlock empty = Note("", 14);
    private readonly Grid filters = GridOf("*,*", "Auto,Auto", 6);
    private readonly Grid toolbar = GridOf("*,Auto");
    private readonly Grid footer = GridOf("*,Auto,Auto", space: 10);
    private readonly ComboBox age, limit;
    private readonly ListBox list;
    private readonly Button all, review, cancel, confirm;
    private IReadOnlyList<RecorderSession> preview = [];
    private RecorderSession[]? pending;
    private bool trash;

    public StorageWindow(RecordingLibrary library, Action<Guid[], bool> move, Action<string> reveal)
    {
        this.library = library;
        this.move = move;
        this.reveal = reveal;
        Title = "Хранилище записей";
        Width = 720; Height = 620; MinWidth = 570; MinHeight = 490;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Palette.Base;
        Foreground = Palette.Ink;
        var grid = GridOf("*", "Auto,Auto,Auto,*,Auto,Auto", 12);
        grid.Margin = new Thickness(22, 18);
        var heading = GridOf("*,Auto", space: 8);
        heading.Put(Stack(4, Txt("Хранилище", 23, bold: true), totals));
        heading.Put(tabs, 1);
        grid.Put(heading);
        age = Filter("age", "Давность", Ages.Select(x => x == 0 ? "Любой возраст" : $"Старше {x} дней").ToArray(), 2);
        limit = Filter("limit", "Объем библиотеки", Limits.Select(x => x == 0 ? "Без лимита" : $"До {SizeLabel(x)}").ToArray(), 0);
        filters.Put(Txt("Давность", 12, Palette.Secondary));
        filters.Put(Txt("Объем библиотеки", 12, Palette.Secondary), 1);
        filters.Put(age, 0, 1);
        filters.Put(limit, 1, 1);
        grid.Put(filters, row: 1);
        toolbar.Put(explanation);
        all = toolbar.Put(ActionButton("Выбрать все", Prefix + "all", SelectAll, quiet: true, tint: Palette.Accent), 1);
        all.MinWidth = 112;
        grid.Put(toolbar, row: 2);
        grid.Put(question, row: 2);
        list = Identify(FilePane.NativeList(new Thickness(10, 7)), Prefix + "list", "Записи для выбора");
        list.SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle;
        list.ItemTemplate = new FuncDataTemplate<RecorderSession>((item, _) => item == null ? null : Item(item, true));
        list.SelectionChanged += (_, _) => UpdateSelection();
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        var body = GridOf("*");
        body.Put(list); body.Put(empty);
        reviewItems.ItemTemplate = new FuncDataTemplate<RecorderSession>((item, _) => item == null ? null : Item(item, false));
        reviewPanel = body.Put(Scroll(reviewItems));
        grid.Put(Surface(body, 5), row: 3);
        error.Foreground = Palette.Error;
        error.MaxLines = 3;
        grid.Put(Stack(6, error, Note("В локальной корзине файлы занимают место, пока ты не удалишь их в Проводнике.")), row: 4);
        footer.Put(selection);
        review = footer.Put(ActionButton("Проверить выбор", Prefix + "review", Review, primary: true), 2);
        cancel = footer.Put(ActionButton("Назад", Prefix + "cancel", Back), 1);
        confirm = footer.Put(ActionButton("В корзину", Prefix + "confirm", Apply, primary: true), 2);
        grid.Put(footer, row: 5);
        Content = grid;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control && pending == null && list.IsVisible)
            {
                list.SelectAll();
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            if (pending != null) Back(); else Close();
        };
        Switch(false);
    }

    private ComboBox Filter(string key, string label, string[] options, int index)
    {
        var control = Identify(new ComboBox { ItemsSource = options, SelectedIndex = index,
            HorizontalAlignment = HorizontalAlignment.Stretch }, Prefix + key, label);
        control.SelectionChanged += (_, _) => { if (control.SelectedIndex >= 0) Refresh(); };
        return control;
    }

    private static string SizeLabel(decimal bytes)
    {
        int i = 0;
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ", "ПБ", "ЭБ"];
        while (bytes >= 1000 && i < units.Length - 1) { bytes /= 1000; i++; }
        return bytes.ToString("0.#", Russian) + " " + units[i];
    }

    private static string SizeLabel(IEnumerable<RecorderSession> items) => SizeLabel(items.Sum(x => (decimal)x.Bytes));

    private static void Caption(Button button, string text, bool primary = false)
    {
        button.Content = Txt(text, primary ? 14 : 13, primary ? Palette.OnAccent : Palette.Accent, primary);
        Avalonia.Automation.AutomationProperties.SetName(button, text);
    }

    private Control Item(RecorderSession entry, bool selectable)
    {
        var grid = GridOf("Auto,*,Auto,Auto", space: 9);
        var name = string.IsNullOrWhiteSpace(entry.Title) ? "Без названия" : entry.Title;
        var date = entry.Date.ToLocalTime().ToString("d MMM yyyy, HH:mm", Russian);
        var size = SizeLabel(entry.Bytes);
        var timing = date + "   ·   " + Clock(entry.Duration);
        if (selectable)
        {
            var mark = new CheckBox { IsHitTestVisible = false, Focusable = false, MinWidth = 23, Width = 23 };
            mark.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(ListBoxItem.IsSelected))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(ListBoxItem) },
                Mode = BindingMode.OneWay
            });
            grid.Put(mark);
        }
        else
        {
            grid.Margin = new Thickness(10, 7);
            grid.Put(Icon(Symbol.Wave, Palette.Muted));
        }
        var title = Txt(name, 14, bold: true);
        ToolTip.SetTip(title, name);
        grid.Put(Stack(2, title, Txt(timing, 12, Palette.Secondary)), 1);
        grid.Put(Txt(size, 13, Palette.Secondary), 2);
        if (trash && selectable)
            grid.Put(IconButton(Symbol.Folder, "Показать в Проводнике", Prefix + "reveal." + entry.Id, () =>
            {
                try { reveal(library.TrashDirectoryFor(entry.Id)); ShowError(null); }
                catch (Exception ex) { ShowError(ex.Message); }
            }), 3);
        return Identify(grid, Prefix + (selectable ? "row." : "pending.") + entry.Id, $"{name}, {timing}, {size}");
    }

    private void Switch(bool deleted)
    {
        trash = deleted;
        tabs.Content = Segments(Prefix + "tab", ["Библиотека", "Корзина"], trash ? 1 : 0, i => Switch(i == 1));
        Caption(confirm, trash ? "Восстановить" : "В корзину", true);
        Refresh();
    }

    private IReadOnlyList<RecorderSession> Candidates()
    {
        if (trash) return library.TrashItems;
        int days = Ages[age.SelectedIndex];
        long bytes = Limits[limit.SelectedIndex];
        if (days == 0 && bytes == 0) return library.Sessions.Where(x => !x.Pinned).OrderBy(x => x.Date).ToArray();
        return library.CleanupCandidates(days, bytes);
    }

    private void Refresh(string? message = null)
    {
        pending = null;
        totals.Text = $"Записи {SizeLabel(library.Sessions)}   ·   Корзина {SizeLabel(library.TrashItems)}";
        preview = Candidates();
        explanation.Text = trash ? "Выбери записи для восстановления." :
            limit.SelectedIndex <= 0 ? "Закрепленные записи не показаны." :
            age.SelectedIndex > 0 ? "Сначала по давности, затем по объему. Закрепленные исключены." :
            "Старые записи сверх лимита. Закрепленные исключены.";
        empty.Text = trash ? "Корзина пуста" : "Нет записей по заданным условиям";
        empty.IsVisible = preview.Count == 0;
        all.IsVisible = preview.Count > 0;
        ShowError(message);
        list.UnselectAll();
        list.ItemsSource = preview;
        ShowList();
    }

    private void ShowError(string? errorText)
    {
        error.IsVisible = !string.IsNullOrEmpty(errorText);
        error.Text = errorText;
        ToolTip.SetTip(error, errorText);
    }

    private void SelectAll()
    {
        if (list.SelectedItems?.Count == preview.Count) list.UnselectAll();
        else list.SelectAll();
    }

    private RecorderSession[] Selected() => list.SelectedItems?.Cast<RecorderSession>().ToArray() ?? [];

    private void UpdateSelection()
    {
        var chosen = pending ?? Selected();
        selection.Text = chosen.Length > 0 ? $"Выбрано {chosen.Length}   ·   {SizeLabel(chosen)}"
            : $"В списке {preview.Count}   ·   {SizeLabel(preview)}";
        review.IsEnabled = chosen.Length != 0;
        Caption(all, chosen.Length == preview.Count ? "Снять выбор" : "Выбрать все");
    }

    private void ShowList()
    {
        bool editing = pending == null;
        tabs.IsVisible = toolbar.IsVisible = review.IsVisible = editing;
        filters.IsVisible = editing && !trash;
        cancel.IsVisible = confirm.IsVisible = question.IsVisible = reviewPanel.IsVisible = !editing;
        list.IsVisible = editing && preview.Count > 0;
        reviewItems.ItemsSource = pending;
        question.Text = trash ? "Восстановить выбранные записи?" : "Переместить выбранные записи в корзину?";
        UpdateSelection();
    }

    private void Review()
    {
        var chosen = Selected();
        if (chosen.Length == 0) return;
        pending = chosen;
        ShowError(null);
        ShowList();
        cancel.Focus();
    }

    private void Back()
    {
        pending = null;
        ShowList();
        review.Focus();
    }

    private void Apply()
    {
        if (pending == null) return;
        var ids = pending.Select(x => x.Id).ToArray();
        try
        {
            // A recording may have been pinned while the preview was open.
            var eligible = Candidates().Select(x => x.Id).ToHashSet();
            if (!eligible.IsSupersetOf(ids)) throw new IOException("Список записей изменился. Проверь выбор еще раз.");
            move(ids, trash);
            Refresh();
        }
        catch (Exception ex)
        {
            // A batch may have moved some items already. Never retry them implicitly.
            Refresh(ex.Message);
        }
    }
}
