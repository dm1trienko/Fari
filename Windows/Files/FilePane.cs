using Avalonia.Threading;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using static Fari.StudioVisuals;

namespace Fari;

internal sealed partial class FilePane : UserControl
{
    private readonly FileWorkspace workspace;
    private readonly bool history;
    private readonly Grid columns = GridOf("*,*", space: 16);
    private readonly ContentControl detail = new() {
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly ListBox list;
    private Grid toolbar = null!, sidebar = null!, main = null!;
    private TextBox? search;
    private TextBlock? running;
    private readonly DispatcherTimer playback = new() { Interval = TimeSpan.FromMilliseconds(240) };
    private Button? listenButton;
    private bool canListen, stoppingPlayback;
    private ProgressBar? progressBar;
    private Border paper = null!;
    private FileTranscript? selected;
    private Guid? lastAdded;
    private bool switching, narrow, showingDetail, compact, timed, edited, showRequested;
    private string query = "";
    private bool pendingLayout;
    private double textSize = 16;

    internal FilePane(FileWorkspace workspace, bool history)
    {
        this.workspace = workspace;
        this.history = history;
        playback.Tick += (_, _) => UpdateListen();
        list = Identify(NativeList(), history ? "fari.transcripts.list" : "fari.files.queue",
            history ? "Список расшифровок" : "Очередь файлов");
        list.SelectionChanged += (_, _) =>
        {
            if (switching || list.SelectedItem is not FileTranscript row) return;
            Select(row);
            showingDetail = true;
            ArrangePane();
        };
        list.Tapped += (_, _) =>
        {
            if (selected == null) return;
            showingDetail = true;
            ArrangePane();
        };
        list.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || selected == null) return;
            e.Handled = true;
            showingDetail = true;
            ArrangePane();
        };
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        AttachedToVisualTree += (_, _) =>
        {
            workspace.Changed += Refresh;
            workspace.Progressed += Progress;
            Fari.Theme.Changed += Build;
            Build();
            playback.Start();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            workspace.Changed -= Refresh;
            workspace.Progressed -= Progress;
            Fari.Theme.Changed -= Build;
            playback.Stop();
        };
        SizeChanged += (_, _) => ArrangePane();
        if (!history)
        {
            DragDrop.SetAllowDrop(this, true);
            DragDrop.AddDragOverHandler(this, (_, e) =>
            {
                e.DragEffects = e.DataTransfer.TryGetFiles() != null ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            });
            DragDrop.AddDropHandler(this, (_, e) =>
            {
                var files = e.DataTransfer.TryGetFiles();
                if (files == null) return;
                e.Handled = true;
                workspace.Add(files.Select(x => x.TryGetLocalPath()).OfType<string>());
            });
        }
        KeyDown += (_, e) =>
        {
            if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.O && !history)
            {
                e.Handled = true; _ = Pick();
            }
            if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.F && history && search != null)
            {
                e.Handled = true; showingDetail = false; ArrangePane(); search.Focus(); search.SelectAll();
            }
            if (e.Key == Key.Escape && narrow && showingDetail) { e.Handled = true; Back(); }
        };
    }

    internal static ListBox NativeList(Thickness? padding = null)
    {
        var result = new ListBox { BorderThickness = new Thickness(), Background = Brushes.Transparent, Padding = new Thickness() };
        // Fluent's accent overlay is too bright behind secondary labels in the dark theme.
        foreach (var strength in new[] { "Low", "Medium", "High" })
            result.Resources[$"SystemControlHighlightListAccent{strength}Brush"] = Fari.Theme.Selection;
        result.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = {
                new Setter(TemplatedControl.PaddingProperty, padding ?? new Thickness(2)),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(10))
            }
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(result, ScrollBarVisibility.Disabled);
        return result;
    }

    private void Build()
    {
        string previous = query;
        if (list.Parent is Grid old) old.Children.Remove(list);
        if (columns.Parent is Grid container) container.Children.Remove(columns);
        if (detail.Parent is Border border) border.Child = null;
        columns.Children.Clear();
        columns.ColumnDefinitions = new("*,*");
        main = GridOf("*", "Auto,*", history ? 0 : 16);
        toolbar = main.Put(GridOf("*,Auto"), 0, 0);
        toolbar.IsVisible = !history;
        main.Put(columns, 0, 1);
        sidebar = columns.Put(GridOf("*", "Auto,*,Auto", 9));
        list.ItemTemplate = new FuncDataTemplate<FileTranscript>((row, _) => row == null ? null : RowView(row));
        sidebar.Put(list, 0, 1);
        if (history)
        {
            search = Identify(new TextBox {
                Text = previous, Watermark = "Поиск по тексту и имени", FontSize = 13, MinHeight = 34,
                Foreground = Fari.Theme.Ink, Background = Fari.Theme.Raised, BorderThickness = new Thickness(),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 6)
            }, "fari.transcripts.search", "Поиск по тексту и имени файла");
            search.TextChanged += (_, _) =>
            {
                string next = search.Text ?? "";
                if (next == query) return;
                query = next;
                showingDetail = false;
                Refresh();
            };
            search.KeyDown += (_, e) => { if (e.Key == Key.Escape) { search.Clear(); e.Handled = true; } };
            sidebar.Put(search);
        }
        paper = columns.Put(new Border { Background = Fari.Theme.Surface, CornerRadius = new CornerRadius(18), Child = detail }, 1);
        Content = main;
        Refresh();
    }

    private void Refresh()
    {
        if (sidebar == null) return;
        var source = workspace.Entries;
        bool include(FileTranscript x) => x.Ready || x.Dictation || (showRequested && x.InQueue);
        var items = history ? source.Where(include).Reverse().ToArray() : source.Where(x => x.InQueue).ToArray();
        bool empty = items.Length == 0;
        string term = query.Trim();
        if (history && term.Length > 0) items = items.Where(x =>
            new[] { x.Name, x.Text, x.Revision, x.Model, Date(x) }
                .Any(s => s?.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true)).ToArray();
        Guid? previous = selected?.Id;
        if (!history && lastAdded != workspace.Added) { previous = workspace.Added; lastAdded = workspace.Added; }
        var target = items.FirstOrDefault(x => x.Id == previous) ?? items.FirstOrDefault();
        switching = true;
        list.ItemsSource = items;
        list.SelectedItem = target;
        if (target != null && target.Id != selected?.Id) list.ScrollIntoView(target);
        switching = false;
        if (target == null) showingDetail = false;
        sidebar.IsVisible = !empty;
        running = null;
        if (!history)
        {
            toolbar.Children.Clear();
            toolbar.Put(Txt("Файлы", 28, Fari.Theme.Ink, true));
            if (!empty)
            {
                var add = ActionButton("Добавить…", "fari.files.add", () => _ = Pick(), Symbol.Add, primary: true);
                toolbar.Put(workspace.RecognizeSpeakers != null ? (Control)Row(18, SpeakerCheck(), add) : add, 1);
            }
            foreach (var child in sidebar.Children.Where(x => x != list).ToArray()) sidebar.Children.Remove(child);
            var header = sidebar.Put(GridOf("*,Auto,Auto", "Auto", 3));
            header.Put(Txt($"Очередь   {items.Length}", 14, Fari.Theme.Ink, true));
            var clear = header.Put(IconButton(Symbol.Close, "Убрать завершенные", "fari.files.clear", () =>
            {
                foreach (var entry in items.Where(x => !x.Active && x.Phase != FilePhase.Failed && x.Phase != FilePhase.Interrupted))
                    workspace.RemoveFromQueue(entry.Id);
            }), 1);
            clear.IsVisible = items.Any(x => x.Ready || x.Phase == FilePhase.Cancelled);
            var pause = header.Put(IconButton(workspace.Paused ? Symbol.Resume : Symbol.Pause,
                workspace.Paused ? "Продолжить очередь" : "Приостановить после текущего файла", "fari.files.pause",
                () => workspace.SetPaused(!workspace.Paused), Fari.Theme.Accent), 2);
            pause.IsVisible = workspace.Paused || items.Any(x => x.Active);
            if (workspace.Paused) sidebar.Put(Note("Очередь на паузе"), 0, 2);
            else if (items.Any(x => x.Phase == FilePhase.Interrupted))
                sidebar.Put(ActionButton("Продолжить очередь", "fari.files.resume", () =>
                {
                    foreach (var entry in items.Where(x => x.Phase == FilePhase.Interrupted)) workspace.Retry(entry.Id);
                }, Symbol.Resume, quiet: true, tint: Fari.Theme.Accent), 0, 2);
            else if (items.Count(x => x.Ready) > 1)
                sidebar.Put(ActionButton("Экспорт готовых…", "fari.files.exportAll", () => _ = Batch(items), Symbol.Text,
                    quiet: true, tint: Fari.Theme.Accent), 0, 2);
        }
        Select(target, empty);
        ArrangePane();
    }

    private void ArrangePane()
    {
        if (paper == null) return;
        double width = Bounds.Width > 0 ? Bounds.Width : 900;
        bool small = width < 805 || Bounds.Height is > 0 and < 470;
        double size = small ? 15 : width >= 2040 ? 18 : width >= 1500 ? 17 : 16;
        bool single = width < 590;
        bool populated = workspace.Entries.Any(x => history ? x.Ready || x.Dictation || (showRequested && x.InQueue) : x.InQueue);
        bool showList = populated && (!single || !showingDetail);
        bool showPaper = !populated || !single || showingDetail;
        sidebar.IsVisible = showList;
        paper.IsVisible = showPaper;
        columns.ColumnSpacing = showPaper && showList ? Math.Clamp(Math.Round(width * .017), 12, 32) : 0;
        columns.ColumnDefinitions[0].Width = !showList ? new GridLength(0) : showPaper ?
            new GridLength(Math.Clamp(Math.Round(width * .30 + 18), 206, 524)) : GridLength.Star;
        columns.ColumnDefinitions[1].Width = showPaper ? GridLength.Star : new GridLength(0);
        paper.Padding = new Thickness(small ? 14 : Math.Clamp(Math.Round(width * .021), 18, 36));
        detail.MaxWidth = Math.Clamp(Math.Round(width * .47), 820, 1120);
        detail.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (small == compact && single == narrow && size == textSize) return;
        textSize = size;
        compact = small; narrow = single;
        if (pendingLayout) return;
        pendingLayout = true;
        Dispatcher.UIThread.Post(() =>
        {
            pendingLayout = false;
            if (IsLoaded) Select(selected, !sidebar.IsVisible && !showingDetail);
        });
    }

    private void Back()
    {
        showingDetail = false;
        ArrangePane();
        list.Focus();
    }

    private static string Date(FileTranscript row) => row.Created.LocalDateTime.ToString("dd.MM.yyyy  HH:mm");

    private Control RowView(FileTranscript row)
    {
        var body = GridOf("Auto,*", "Auto,Auto", 5);
        var symbol = history ? (row.Dictation ? Symbol.Mic : Symbol.Wave) : row.Phase switch {
            FilePhase.Done => Symbol.Check, FilePhase.Waiting => Symbol.Clock, FilePhase.Running => Symbol.Wave,
            FilePhase.Cancelled => Symbol.Stop, _ => Symbol.Warning
        };
        body.Put(Icon(symbol, row.Phase == FilePhase.Failed ? Fari.Theme.Error : Fari.Theme.Accent, 15));
        body.Put(Txt(history && row.Dictation && row.Ready ? row.Text.ReplaceLineEndings(" ") : row.Name,
            13, Fari.Theme.Ink, true), 1);
        string label = history ? Date(row) + (row.Ready ? "" : " · " + row.Status) : row.Status;
        var status = body.Put(Txt(label, 12, Fari.Theme.Secondary), 1, 1);
        if (!history && row.Phase == FilePhase.Running)
        {
            running = status;
            Progress();
        }
        if (history && row.Ready && !row.Dictation)
        {
            body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var preview = body.Put(Note(row.Text[..Math.Min(row.Text.Length, 200)].ReplaceLineEndings(" "), 13), 1, 2);
            preview.MaxLines = 2;
        }
        var content = new Border { Child = body, Padding = new Thickness(8, 7) };
        AutomationProperties.SetName(content, row.Name + ". " + label);
        ToolTip.SetTip(content, row.Name);
        return content;
    }

    private void Progress()
    {
        if (running != null) running.Text = workspace.Cancelling ? "Останавливаю…" : $"Расшифровка · {workspace.Progress:P0}";
        if (progressBar != null) progressBar.Value = workspace.Progress;
    }

    private void Select(FileTranscript? target, bool empty = false)
    {
        if (target?.Id != selected?.Id) { edited = false; timed = false; }
        if (selected?.Revision != target?.Revision && target?.Revision != null && selected?.Id == target.Id)
        {
            edited = true;
            timed = false;
        }
        selected = target;
        progressBar = null;
        listenButton = null;
        detail.Content = target == null ? Empty(empty) : Details(target);
    }

    private Control Empty(bool empty)
    {
        bool noMatch = history && !empty;
        string title = noMatch ? "Ничего не найдено" : history ? "Пока нет расшифровок" : "Перетащи сюда аудио или видео";
        string text = noMatch ? "Попробуй другое слово или имя файла." : history
            ? "Здесь появятся диктовки и расшифровки файлов." : "Fari расшифрует файлы на этом компьютере.";
        var symbol = Icon(noMatch ? Symbol.Warning : history ? Symbol.Clock : Symbol.Wave, Fari.Theme.Accent, compact ? 44 : 58);
        symbol.HorizontalAlignment = HorizontalAlignment.Center;
        var heading = Txt(title, compact ? 21 : 26, Fari.Theme.Ink, true);
        heading.TextAlignment = TextAlignment.Center;
        var body = Note(text, 14);
        body.TextAlignment = TextAlignment.Center;
        var stack = Stack(12, symbol, heading, body);
        stack.VerticalAlignment = VerticalAlignment.Center;
        stack.HorizontalAlignment = HorizontalAlignment.Center;
        if (noMatch)
        {
            var reset = ActionButton("Очистить поиск", "fari.transcripts.reset", () => search?.Clear(), quiet: true, tint: Fari.Theme.Accent);
            reset.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(reset);
        }
        else
        {
            var button = ActionButton("Выбрать файлы…", history ? "fari.transcripts.pick" : "fari.files.add",
                () => _ = Pick(), Symbol.Folder, primary: true);
            button.HorizontalAlignment = HorizontalAlignment.Center;
            button.Margin = new Thickness(0, 10, 0, 0);
            stack.Children.Add(button);
            if (!history && workspace.RecognizeSpeakers != null) stack.Children.Add(SpeakerCheck());
        }
        return stack;
    }

    private CheckBox SpeakerCheck()
    {
        var box = Identify(new CheckBox { Content = "Различать голоса", IsChecked = workspace.Speakers,
            Foreground = Fari.Theme.Secondary, HorizontalAlignment = HorizontalAlignment.Center },
            "fari.files.speakers", "Различать голоса в добавляемых файлах");
        box.IsCheckedChanged += (_, _) => workspace.Speakers = box.IsChecked == true;
        return box;
    }
}
