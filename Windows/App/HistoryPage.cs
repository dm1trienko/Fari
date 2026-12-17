using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class HistoryPage : UserControl
{
    private enum Group { All, Pinned, Inbox, Folder }
    private sealed record Cell(RecorderSession Item, string? Day);
    private readonly SessionHost host;
    private readonly Control transcripts;
    private readonly Grid shell = GridOf("*","Auto,Auto,*",14);
    private readonly Border head = new();
    private readonly Border listHost = new();
    private readonly Border transient = new() { IsVisible=false };
    private readonly Border folderHost = new();
    private readonly Border panelHost = new();
    private readonly Border inspector = new();
    private readonly Border firstDivider = Ui.Divider(), lastDivider = Ui.Divider(), middleDivider = Ui.Divider();
    private readonly Grid layout = GridOf("Auto,Auto,Auto,Auto,*,Auto,Auto");
    private readonly Grid results = GridOf("*","Auto,*",8);
    private readonly TextBox search = Ui.Entry("history.query","Поиск по записям");
    private readonly ContentControl matches = new() { HorizontalContentAlignment=HorizontalAlignment.Stretch, VerticalContentAlignment=VerticalAlignment.Stretch };
    private readonly DispatcherTimer searchDelay = new() { Interval=TimeSpan.FromMilliseconds(140) };
    private readonly HashSet<Guid> closedFolders = [];
    private readonly Dictionary<Guid,Button> rowButtons = [];
    private IReadOnlyList<RecorderSession> catalog = [];
    private IReadOnlyList<RecorderSession> found = [];
    private IReadOnlyList<RecorderFolder> folders = [];
    private RecorderSession? item;
    private Guid? selected, folder;
    private Group group;
    private bool transcriptMode, narrow, roomy, shortWindow, fullDetail, showFolders;
    private bool? pinnedFolders;
    private bool insideRefresh, attached;
    private double savedPosition;
    private string? library;
    private long searchSequence;
    private ListBox? list;
    private string query = "";
    private bool showing => !transcriptMode && item != null && (!narrow || fullDetail);
    internal Guid? Selection => selected;
    internal bool InTranscripts => transcriptMode;
    private Window Owner => host.Owner ?? throw new InvalidOperationException("Сначала открой Fari.");

    internal HistoryPage(SessionHost host)
    {
        this.host=host;
        transcripts=host.Files.HistoryPage();
        shell.Put(head);
        shell.Put(transient,0,1);
        // Keep the search and note fields mounted while list results and progress change.
        shell.RowSpacing=0;
        head.Margin=new Thickness(0,0,0,16);
        transient.Margin=new Thickness(0,0,0,12);
        layout.Put(folderHost);
        layout.Put(firstDivider,1);
        layout.Put(results,2);
        layout.Put(middleDivider,3);
        layout.Put(panelHost,4);
        layout.Put(lastDivider,5);
        layout.Put(inspector,6);
        layout.ColumnSpacing=14;
        results.Put(listHost);
        results.Put(matches,0,1);
        shell.Put(layout,0,2);
        shell.Put(transcripts,0,2);
        transcripts.IsVisible=false;
        Content=shell;
        search.PropertyChanged+=(_,e) =>
        {
            if (e.Property!=TextBox.TextProperty || query == (search.Text ?? "")) return;
            query=search.Text ?? "";
            searchDelay.Stop(); searchDelay.Start();
        };
        searchDelay.Tick+=(_,_) => { searchDelay.Stop(); host.Guard(FilterAsync); };
        search.KeyDown+=(_,e) =>
        {
            if (e.Key==Key.Escape) { search.Text=""; e.Handled=true; }
            if (e.Key==Key.Enter)
            {
                e.Handled=true;
                searchDelay.Stop();
                host.Guard(async ()=>
                {
                    var requested=query;
                    await FilterAsync();
                    if (attached && !transcriptMode && requested==query && found.FirstOrDefault() is { } first)
                        OpenResult(first);
                });
            }
        };
        host.BeforeChange+=id => { if (!id.HasValue || id==selected) Flush(); };
        host.CatalogChanged+=Refresh;
        host.JobUpdated+=JobChanged;
        host.SettingsChanged+=UpdateTotals;
        host.Files.Changed+=() => { if (transcriptMode) Header(); };
        SizeChanged+=(_,_)=> Reflow();
        AttachedToVisualTree+=(_,_) =>
        {
            attached=true;
            if (transcriptMode) host.Files.RefreshExternalTranscripts();
            else host.Player.Seek(savedPosition);
            Refresh(); Reflow(true); JobChanged(Guid.Empty);
        };
        DetachedFromVisualTree+=(_,_) =>
        {
            if (!transcriptMode) savedPosition=Position;
            attached=false;
            searchDelay.Stop();
            searchSequence++;
            CancelDrag();
        };
        SetupEditor();
        Header();
        Reflow(true);
    }

    private void Header()
    {
        var top=GridOf("Auto,Auto,*,Auto","Auto",18);
        top.Put(Ui.Heading("История",shortWindow ? 24 : 27));
        var tabs=Segments("history.kind",["Записи","Расшифровки"],transcriptMode ? 1:0,i=>SetKind(i==1));
        tabs.Width=234;
        top.Put(tabs,1);
        var button = transcriptMode
            ? ActionButton("Добавить файлы","history.files",()=>host.Go(Section.Files),Symbol.Add,primary:true)
            : ActionButton("Новая запись","history.new",NewRecording,Symbol.Add,primary:true);
        top.Put(button,3);
        head.Child=top;
    }
    private void NewRecording()
    {
        if (!host.Busy && (group is Group.Folder or Group.Inbox) && host.LibraryAvailable)
            host.SetProfile(host.Profile.DeepCopy() with { FolderId=folder });
        host.Go(Section.Record);
    }
    private void SetKind(bool texts)
    {
        if (texts) host.Files.RefreshExternalTranscripts();
        if (texts==transcriptMode) return;
        try { Flush(); } catch(Exception ex) { host.Alert(ex.Message); return; }
        if (texts) { savedPosition=Position; host.Player.Pause(); }
        else host.Player.Seek(savedPosition);
        searchSequence++;
        transcriptMode=texts;
        transcripts.IsVisible=texts;
        layout.IsVisible=!texts;
        Header();
        if (!texts) Refresh();
        JobChanged(Guid.Empty);
    }
    internal void ShowTranscripts()=>SetKind(true);
    internal void Open(Guid id,double offset)
    {
        if (!host.LibraryAvailable || host.Library.Session(id) is not {Finished:true})
        { host.Alert("Запись не найдена в открытой библиотеке. Проверь выбранную папку и корзину."); return; }
        SetKind(false);
        ClearQuery();
        group=Group.All;
        folder=null;
        fullDetail=true;
        Select(id,true,offset);
        Refresh();
        RevealSelected();
    }

    private void ClearQuery()
    {
        searchDelay.Stop(); searchSequence++; query=""; search.Text="";
    }

    internal void Find()
    {
        SetKind(false);
        fullDetail=false;
        Reflow(true);
        Dispatcher.UIThread.Post(()=>{search.Focus(); search.SelectAll();},DispatcherPriority.Loaded);
    }
    private void ShowGroup(Group target, Guid? id=null)
    {
        try { Flush(); } catch(Exception ex) { host.Alert(ex.Message); return; }
        group=target; folder=id; fullDetail=false;
        ClearQuery();
        selected=null;
        Refresh();
    }

    private void Refresh()
    {
        if (!attached || insideRefresh || host.Closing) return;
        insideRefresh=true;
        try
        {
            if (library != host.Library.Root)
            {
                library=host.Library.Root;
                selected=null; group=Group.All; folder=null; ClearQuery();
                closedFolders.Clear();
                ResetPlayer();
            }
            if (transcriptMode) return;
            catalog=host.LibraryAvailable ? host.Library.Sessions : [];
            folders=host.LibraryAvailable ? host.Library.Folders : [];
            if (folder.HasValue && !folders.Any(f=>f.Id==folder))
            { group=Group.All; folder=null; }
            BuildFolders();
            if (string.IsNullOrWhiteSpace(query)) ApplyResults(Filter(catalog));
            else host.Guard(FilterAsync);
        }
        finally { insideRefresh=false; }
    }

    private IReadOnlyList<RecorderSession> Filter(IReadOnlyList<RecorderSession> rows) => group switch
    {
        Group.Inbox => rows.Where(r=>!r.FolderId.HasValue || folders.All(f=>f.Id!=r.FolderId)).ToArray(),
        Group.Pinned => rows.Where(r=>r.Pinned).ToArray(),
        Group.Folder => rows.Where(r=>Within(r.FolderId,folder)).ToArray(),
        _ => rows
    };
    private bool Within(Guid? start,Guid? ancestor)
    {
        if (!ancestor.HasValue) return false;
        int n=0;
        while (start.HasValue && n++<=folders.Count)
        {
            if (start==ancestor) return true;
            start=folders.FirstOrDefault(f=>f.Id==start)?.ParentId;
        }
        return false;
    }

    private async Task FilterAsync()
    {
        long version=++searchSequence;
        if (!host.LibraryAvailable) return;
        var source=host.Library;
        var term=query.Trim();
        var rows=term.Length==0 ? catalog : await Task.Run(()=>source.Search(term));
        if (!attached || transcriptMode || host.Closing || version!=searchSequence || source!=host.Library) return;
        ApplyResults(Filter(rows));
    }
    private void ApplyResults(IReadOnlyList<RecorderSession> rows)
    {
        found=rows;
        var next = rows.FirstOrDefault(r=>r.Id==selected) ?? rows.FirstOrDefault();
        if (item?.Id!=next?.Id)
        {
            try { Flush(); } catch(Exception e) { host.Alert(e.Message); return; }
            if (item!=null) host.Player.Pause();
            ResetPlayer();
            if (narrow && next?.Id!=selected) fullDetail=false;
        }
        item=next;
        selected=next?.Id;
        BuildList();
        Reflow(true);
        if (insideRefresh || !showing) RefreshPlayer();
    }

    private void Reflow(bool force=false)
    {
        double width=Bounds.Width>0 ? Bounds.Width : 1100;
        var small=width<902;
        var side=width>=1720;
        var shortNow=Bounds.Height>0 && Bounds.Height<570;
        bool foldersVisible=small ? !fullDetail : pinnedFolders ?? (width>=1110);
        if (!small && width<1050) foldersVisible=false;
        bool rebuild=force || small!=narrow || side!=roomy || shortWindow!=shortNow || foldersVisible!=showFolders;
        narrow=small; roomy=side; shortWindow=shortNow; showFolders=foldersVisible;
        if (rebuild)
        {
            Header();
            head.Margin=new Thickness(0,0,0,shortNow?10:17);
            BuildSearchBar();
            if (narrow && item==null) fullDetail=false;
            folderHost.IsVisible=firstDivider.IsVisible=showFolders && (!narrow || !fullDetail);
            results.IsVisible=!narrow || !fullDetail;
            panelHost.IsVisible=!narrow || fullDetail;
            middleDivider.IsVisible=!narrow;
            lastDivider.IsVisible=inspector.IsVisible=roomy && item!=null;
            layout.ColumnSpacing=narrow ? 11 : width<1240 ? 13 : 18;
            if (narrow && !fullDetail)
            {
                layout.ColumnDefinitions=new ColumnDefinitions("Auto,Auto,*,0,0,0,0");
            }
            else layout.ColumnDefinitions=new ColumnDefinitions("Auto,Auto,Auto,Auto,*,Auto,Auto");
            if (showing && !insideRefresh) RefreshPlayer();
        }
        // Hidden columns have no gaps. This keeps both edges of the detail
        // aligned with the toolbar across the three-, two- and one-pane modes.
        layout.ColumnSpacing=0;
        double gap=width<1160 ? 12 : width<1540 ? 17 : 22;
        firstDivider.Margin=middleDivider.Margin=lastDivider.Margin=new Thickness(gap,0);
        folderHost.Width=Math.Clamp(Math.Round(width*.168),185,296);
        results.Width=narrow ? double.NaN : Math.Clamp(Math.Round(width*.224),246,420);
        inspector.Width=Math.Clamp(Math.Round(width*.214),365,510);
        if (narrow && fullDetail) results.Width=0;
    }

    private void BuildSearchBar()
    {
        listHost.Child=null;
        if (search.Parent is Panel old) old.Children.Remove(search);
        var line=GridOf("Auto,*,Auto",space:6);
        if (!narrow && Bounds.Width>=1050)
            line.Put(Ui.Glyph("history.folders","Скрыть или показать папки","panel",() =>
            {
                pinnedFolders=!showFolders;
                Reflow(true);
            },size:16));
        else if (!narrow)
            line.Put(Ui.Glyph("history.folders","Показать папки","panel",()=>ShowFolderPopup(line),size:16));
        line.Put(search,1);
        line.Put(IconButton(Symbol.Reset,"Обновить библиотеку","history.reload",()=>host.Guard(async ()=>
        {
            Flush();
            if (!host.LibraryAvailable) { host.Go(Section.Settings); return; }
            if (host.Processing || host.Busy) { host.Alert("Дождись завершения текущей задачи."); return; }
            await host.SwitchLibraryAsync(host.Library.Root,false);
        })),2);
        listHost.Child=line;
    }

    private void BuildList()
    {
        var oldOffset = list?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.Offset;
        rowButtons.Clear();
        if (found.Count==0)
        {
            var empty=Stack(11,Txt(!host.LibraryAvailable?"Нет доступа к записям":query.Length>0?"Совпадений нет":"Здесь пока нет записей",15,bold:true));
            empty.Margin=new Thickness(8,20);
            empty.Children.Add(Note(!host.LibraryAvailable?"Выбери папку с записями в настройках.":
                query.Length>0?"Проверь название или попробуй поискать по тексту.":"Можно записать звук или импортировать готовый файл."));
            if (host.LibraryAvailable && query.Length==0)
                empty.Children.Add(ActionButton("Импорт аудио","history.empty.import",()=>host.Guard(()=>ImportAsync(false)),Symbol.Add));
            matches.Content=empty;
            list=null;
            return;
        }
        var rows=new List<Cell>(found.Count);
        string? day=null;
        foreach (var row in found)
        {
            string key=Ui.Day(row.Date);
            rows.Add(new(row,day==key ? null:key));
            day=key;
        }
        var next=Identify(new ListBox
        {
            Background=Brushes.Transparent, BorderThickness=new Thickness(0), ItemsSource=rows,
            Padding=new Thickness(0), Focusable=true, AutoScrollToSelectedItem=false,
            ItemTemplate=new FuncDataTemplate<Cell>((cell,_)=>cell==null ? null : RowFor(cell),false)
        },"history.results","Записи");
        ScrollViewer.SetHorizontalScrollBarVisibility(next,ScrollBarVisibility.Disabled);
        Ui.PlainSelection(next);
        next.SelectedItem=rows.FirstOrDefault(r=>r.Item.Id==selected);
        next.SelectionChanged+=(_,_) =>
        {
            if (next==list && next.SelectedItem is Cell cell && cell.Item.Id!=selected) OpenResult(cell.Item);
        };
        list=next;
        matches.Content=next;
        if (oldOffset.HasValue) Dispatcher.UIThread.Post(()=>
        {
            if (next==list && next.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroll)
                scroll.Offset=oldOffset.Value;
        },DispatcherPriority.Loaded);
    }

    private Control RowFor(Cell row)
    {
        var s=row.Item;
        var hit=SearchHit(s);
        var line=GridOf("*",hit.HasValue?"Auto,Auto,Auto":"Auto,Auto",5);
        var title=GridOf("Auto,*",space:4);
        if (s.Pinned) title.Put(Ui.Drawing("pin",Palette.Accent,13));
        title.Put(Txt(Ui.RecordingTitle(s),14,Palette.Ink,true),1);
        line.Put(title);
        var info=Row(6,Txt(s.Date.ToLocalTime().ToString("HH:mm")+"   ·   "+Clock(s.Duration),12,Palette.Secondary));
        if (s.Bookmarks.Count>0) { info.Children.Add(Icon(Symbol.Bookmark,Palette.Secondary,13)); info.Children.Add(Txt(s.Bookmarks.Count.ToString(),11,Palette.Secondary)); }
        if (host.Job(s.Id)!=null) info.Children.Add(Icon(Symbol.Clock,Palette.Accent,13));
        else if (s.Interrupted || s.Pending!=null || s.Tracks.Any(t=>t.Issue!=null)) info.Children.Add(Icon(Symbol.Warning,Palette.Error,14));
        line.Put(info,0,1);
        if (hit is { } match) line.Put(Txt(Clock(match.Time)+"   "+match.Text,12,Palette.Accent),0,2);
        var target=ActionButton(s.Title,"recording."+s.Id,()=>OpenResult(s),quiet:true);
        EnableDrag(target,s.Id);
        target.HorizontalAlignment=HorizontalAlignment.Stretch;
        target.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        target.Background=s.Id==selected ? Palette.Selection : Brushes.Transparent;
        target.Padding=new Thickness(11,10,40,10);
        target.CornerRadius=new CornerRadius(10);
        target.Content=line;
        ToolTip.SetTip(target,hit is { } cue ? s.Title+"\n"+cue.Text : s.Title);
        rowButtons[s.Id]=target;
        var menu=IconButton(Symbol.Menu,"Действия с записью","row.menu."+s.Id,()=>{});
        menu.Click+=(_,_)=>ItemMenu(menu,s);
        menu.HorizontalAlignment=HorizontalAlignment.Right;
        menu.Margin=new Thickness(0,0,5,0);
        var overlap=GridOf("*");
        overlap.Put(target); overlap.Put(menu);
        var cell=Stack(3);
        if (row.Day!=null)
        {
            var heading=Txt(row.Day,12,Palette.Secondary,true);
            heading.Margin=new Thickness(10,9,0,4);
            cell.Children.Add(heading);
        }
        cell.Children.Add(overlap);
        return cell;
    }

    private (double Time,string Text)? SearchHit(RecorderSession entry)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var terms=query.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        bool Includes(string value) => terms.All(t=>Ui.Russian.CompareInfo.IndexOf(value,t,
            System.Globalization.CompareOptions.IgnoreNonSpace|System.Globalization.CompareOptions.IgnoreCase)>=0);
        foreach (var mark in entry.Bookmarks)
            if (Includes(mark.Title)) return (mark.Time,mark.Title);
        foreach (var line in entry.Phrases)
            if (Includes(line.Text)) return (line.Start,line.Text);
        return null;
    }
    private void OpenResult(RecorderSession entry)
    {
        var hit=SearchHit(entry);
        if (hit.HasValue) { currentPane=Pane.Text; detailQuery=null; }
        Select(entry.Id,true,hit?.Time);
        if (hit.HasValue && phrases is { } view && spokenIndex>=0 && spokenIndex<filtered.Length)
        {
            var target=filtered[spokenIndex];
            Dispatcher.UIThread.Post(()=>{if(phrases==view) view.ScrollIntoView(target);},DispatcherPriority.Loaded);
        }
    }

    private void Select(Guid id,bool expand,double? offset=null)
    {
        try { Flush(); } catch(Exception e) { host.Alert(e.Message); return; }
        var next=host.Library.Session(id);
        if (next==null) return;
        if (id!=selected)
        {
            if (selected is { } old && rowButtons.TryGetValue(old,out var button)) button.Background=Brushes.Transparent;
            ResetPlayer();
            host.Player.Seek(0);
        }
        selected=id;
        item=next;
        if (expand) fullDetail=true;
        if (offset.HasValue) host.Player.Seek(Math.Clamp(offset.Value,0,next.Duration));
        if (rowButtons.TryGetValue(id,out var b)) b.Background=Palette.Selection;
        if (list?.ItemsSource is List<Cell> rows && rows.FirstOrDefault(r=>r.Item.Id==id) is { } cell)
            list.SelectedItem=cell;
        if (narrow) Reflow(true);
        else RefreshPlayer();
    }

    private void RevealSelected()
    {
        Dispatcher.UIThread.Post(()=>
        {
            if (list?.SelectedItem is { } row) list.ScrollIntoView(row);
        },DispatcherPriority.Loaded);
    }

    private void Back()
    {
        Flush();
        fullDetail=false;
        host.Player.Pause();
        Reflow(true);
        RevealSelected();
    }
}
