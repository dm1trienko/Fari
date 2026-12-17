using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class HistoryPage
{
    private enum Pane { Text, Tracks, Bookmarks, Notes, Journal }
    private Pane currentPane;
    private readonly List<Waveform> waves=[];
    private readonly HashSet<Guid> muted=[];
    private Guid? solo;
    private AudioVersion version;
    private Button? play,versionButton;
    private bool playing;
    private TextBlock? clock;
    private double Position => item==null ? 0 : Math.Min(item.Duration,host.Player.Position);
    private string? jobKey;
    private ProgressBar? trackProgress, libraryProgress;
    private TextBlock? trackState, libraryState;
    private bool? hasImport;
    private string? detailQuery;

    private void ResetPlayer()
    {
        savedPosition=0;
        if (attached && item!=null && !transcriptMode) host.Player.Seek(0);
        muted.Clear(); solo=null; version=AudioVersion.Original;
        currentPane=Pane.Text; detailQuery=null;
        ResetPhrases();
        playing=false;
        waves.Clear();
        clock=null;
        play=null;
        jobKey=null;
        ClearEditor();
    }

    private RecorderTrack[] Active(RecorderSession recording)
    {
        return recording.Tracks.Where(t=>t.Duration>0 && (recording.Id!=selected ||
            (solo.HasValue ? t.Id==solo : !muted.Contains(t.Id)))).ToArray();
    }
    private void RefreshPlayer()
    {
        if (transcriptMode) return;
        waves.Clear();
        ResetPhrases();
        if (item is not { } recording)
        {
            panelHost.Child=Blank();
            inspector.Child=null;
            return;
        }
        if (!showing) return;
        if (roomy && currentPane is Pane.Tracks or Pane.Bookmarks) currentPane=Pane.Text;
        if (solo.HasValue && recording.Tracks.All(t=>t.Id!=solo)) solo=null;
        var grid=GridOf("*","Auto,Auto,Auto,*",shortWindow?9:15);
        grid.Put(Masthead(recording));
        grid.Put(PlayerBar(recording),0,1);
        grid.Put(Tabs(recording),0,2);
        var page=currentPane switch
        {
            Pane.Tracks=>Scroll(Tracks(recording)),
            Pane.Bookmarks=>Scroll(Bookmarks(recording)),
            Pane.Notes=>Notes(recording),
            Pane.Journal=>Journal(recording),
            _=>TextPage(recording)
        };
        grid.Put(page,0,3);
        panelHost.Child=grid;
        inspector.Child=roomy ? Scroll(Stack(20,Tracks(recording),Rule(),Bookmarks(recording))) : null;
        jobKey=host.Job(recording.Id)?.Title;
        Tick();
    }

    private Control Blank()
    {
        var title = !host.LibraryAvailable ? "Открой библиотеку" : catalog.Count>0 ? "Выбери запись" : "Первая запись";
        var note = !host.LibraryAvailable ? "Укажи папку с записями в настройках." :
            catalog.Count>0 ? "Проверь выбранную папку и условия поиска." : "Здесь можно слушать отдельные дорожки, работать с текстом и ставить закладки.";
        var label=Txt(title,21,bold:true);
        var hint=Note(note,14); hint.MaxWidth=390; hint.TextAlignment=TextAlignment.Center;
        var action=ActionButton(!host.LibraryAvailable?"Настройки":catalog.Count>0 ? "Все записи" : "Начать с диктофона",
            "history.empty",()=>
            {
                if (!host.LibraryAvailable) host.Go(Section.Settings);
                else if (catalog.Count>0) ShowGroup(Group.All);
                else { host.UseMode(RecorderMode.Voice); host.Go(Section.Record); }
            },quiet:true,tint:Palette.Accent);
        var content=Stack(11,Icon(Symbol.Wave,Palette.Accent,42),label,hint,action);
        foreach (var child in content.Children) child.HorizontalAlignment=HorizontalAlignment.Center;
        content.VerticalAlignment=VerticalAlignment.Top;
        content.HorizontalAlignment=HorizontalAlignment.Center;
        content.Margin=new Thickness(10,55,10,5);
        return content;
    }

    private Control Masthead(RecorderSession s)
    {
        var panel=GridOf("Auto,*,Auto,Auto,Auto",space:6);
        if (narrow) panel.Put(Ui.Glyph("detail.back","К списку записей","back",()=>host.Guard(()=>{ Back();return Task.CompletedTask; })));
        var title=Ui.Heading(Ui.RecordingTitle(s),shortWindow?18:20);
        ToolTip.SetTip(title,s.Title);
        var subtitle=Ui.Day(s.Date)+", "+s.Date.ToLocalTime().ToString("HH:mm")+"   ·   "+Ui.CountText(s.Tracks.Count,"дорожка","дорожки","дорожек");
        if (s.FolderId.HasValue) subtitle+="   ·   "+host.Library.FolderPath(s.FolderId);
        if (s.Interrupted) subtitle+="   ·   Неполная запись";
        var detail=Txt(subtitle,12,s.Interrupted ? Palette.Error : Palette.Secondary);
        ToolTip.SetTip(detail,subtitle);
        panel.Put(Stack(3,title,detail),1);
        panel.Put(Ui.Glyph("detail.pin",s.Pinned ? "Открепить" : "Закрепить","pin",
            ()=>host.Edit(s.Id,t=>t.Pinned=!t.Pinned),s.Pinned?Palette.Accent:Palette.Secondary,16),2);
        var share=Ui.Glyph("detail.share","Поделиться или сохранить","upload",()=>{},size:16);
        share.Click+=(_,_)=>ShareMenu(share,s);
        panel.Put(share,3);
        var menu=IconButton(Symbol.Menu,"Еще действия","detail.more",()=>{});
        menu.Click+=(_,_)=>ItemMenu(menu,s);
        panel.Put(menu,4);
        return panel;
    }

    private Control PlayerBar(RecorderSession s)
    {
        var bar=GridOf("*","Auto,Auto",shortWindow?2:6);
        var transport=GridOf("Auto,*,Auto",space:12);
        play=Ui.Glyph("player.toggle","Воспроизвести","play",Toggle,Palette.OnAccent,18);
        play.Background=Palette.Accent;
        play.Resources["ButtonBackgroundPointerOver"]=Palette.Accent;
        play.Resources["ButtonBackgroundPressed"]=Palette.Accent;
        play.Width=play.Height=shortWindow ? 39 : 44;
        play.CornerRadius=new CornerRadius(24);
        play.IsEnabled=Active(s).Length>0;
        transport.Put(play);
        var wave=Identify(new Waveform(s,Active(s),version,Position,Seek) {Height=shortWindow?48:72},
            "player.waveform","Перейти к моменту записи");
        waves.Add(wave);
        transport.Put(wave,1);
        transport.Put(IconButton(Symbol.Bookmark,"Поставить закладку · B","player.mark",AddBookmark),2);
        bar.Put(transport);
        var bottom=GridOf("Auto,*,Auto,Auto",space:5);
        clock=Txt(Clock(Position),12,Palette.Ink,true);
        var timing=Row(6,clock,Txt("/ "+Clock(s.Duration),12,Palette.Secondary));
        bottom.Put(timing);
        var jumpBack=ActionButton("−10","player.prev",()=>Seek(Position-10),quiet:true,tint:Palette.Secondary);
        var jumpForward=ActionButton("+10","player.next",()=>Seek(Position+10),quiet:true,tint:Palette.Secondary);
        ToolTip.SetTip(jumpBack,"Назад на 10 секунд");
        ToolTip.SetTip(jumpForward,"Вперед на 10 секунд");
        var jump=Row(0,jumpBack,jumpForward);
        jump.Margin=new Thickness(5,0,0,0);
        jump.HorizontalAlignment=HorizontalAlignment.Left;
        bottom.Put(jump,1);
        var trackName=solo.HasValue?s.Tracks.FirstOrDefault(t=>t.Id==solo)?.Source.Name??"Соло":
            muted.Count>0 ? "Микс" : "Все дорожки";
        if (trackName.Length>19) trackName=trackName[..17]+"…";
        var source=Ui.Tool("player.sources",trackName,button=>Ui.Menu(button,(p,close)=>
        {
            p.Children.Add(Ui.Option("player.all","Все дорожки",()=>
            { close(); solo=null; muted.Clear(); RefreshMix(); },solo==null && muted.Count==0));
            foreach(var t in s.Tracks)
            {
                var choice=Ui.Option("player.solo."+t.Id,t.Source.Name,()=>{ close(); solo=t.Id;RefreshMix(); },solo==t.Id);
                choice.IsEnabled=t.Duration>0; p.Children.Add(choice);
            }
        }));
        source.IsVisible=s.Tracks.Count>1;
        bottom.Put(source,2);
        var versions=Ui.Tool("player.version",VersionLabel(version),button=>Ui.Menu(button,(p,close)=>
        {
            foreach(var option in Enum.GetValues<AudioVersion>())
                p.Children.Add(Ui.Option("player.version."+option,VersionLabel(option),()=>
                { close(); version=option; RefreshMix(); },version==option));
            p.Children.Add(Rule());
            p.Children.Add(Note("Оригинал сохраняет исходный уровень. «Голос» выделяет речь. «Микшер» применяет настройки каждой дорожки."));
        }));
        versionButton=versions;
        bottom.Put(versions,3);
        bottom.SizeChanged+=(_,_)=>jump.IsVisible=bottom.Bounds.Width>503 && bottom.Bounds.Width-
            (source.IsVisible ? source.DesiredSize.Width : 0)-versions.DesiredSize.Width-timing.DesiredSize.Width>108;
        bar.Put(bottom,0,1);
        return Surface(bar,shortWindow ? 11 : 16);
    }

    private static string VersionLabel(AudioVersion option)=>option switch
    { AudioVersion.Original=>"Оригинал",AudioVersion.Voice=>"Голос",_=>"Микшер" };

    private Control Tabs(RecorderSession s)
    {
        var tabs=roomy ? new[]{Pane.Text,Pane.Notes,Pane.Journal} : Enum.GetValues<Pane>();
        var strip=Row(shortWindow?8:13);
        foreach(var mode in tabs)
        {
            var name=mode switch
            {
                Pane.Text=>"Текст", Pane.Tracks=>"Дорожки", Pane.Bookmarks=>"Закладки"+(s.Bookmarks.Count==0?"":" "+s.Bookmarks.Count),
                Pane.Notes=>"Заметки", _=>"Журнал"
            };
            var selected=mode==currentPane;
            var button=ActionButton(name,"detail."+mode,()=>host.Guard(()=>
            {
                Flush();
                currentPane=mode;
                RefreshPlayer();
                return Task.CompletedTask;
            }),quiet:true);
            button.Content=Txt(name,13,selected?Palette.Ink:Palette.Secondary,selected);
            button.Padding=new Thickness(3,3);
            var marker=new Border { Height=2,CornerRadius=new CornerRadius(2), Background=selected ? Palette.Accent : Brushes.Transparent };
            strip.Children.Add(Stack(1,button,marker));
        }
        return Stack(0,strip,Rule());
    }

    private void Toggle()
    {
        if (item==null || !showing) return;
        if (host.Player.Playing) host.Player.Pause();
        else Play(Position>=item.Duration-.005?0:Position);
        Tick();
    }
    private void Play(double start)
    {
        try
        {
            if (item==null || !host.CanPlay()) return;
            var active=Active(item);
            if (active.Length==0) { host.Alert("Включи дорожку для прослушивания."); return; }
            host.Player.Play(host.Library.DirectoryFor(item.Id),active,version,start);
            host.EnsurePulse();
        }
        catch(Exception ex) { host.Alert(ex.Message); }
    }

    private void Seek(double t)
    {
        if (item==null) return;
        double time=Math.Clamp(t,0,item.Duration);
        bool resume=host.Player.Playing;
        host.Player.Seek(time);
        if (resume && time<item.Duration) Play(time);
        Tick();
    }
    private void RefreshMix()
    {
        if (host.Player.Playing)
        {
            double at=Position;
            host.Player.Pause();
            Play(at);
        }
        RefreshPlayer();
    }

    internal void Tick()
    {
        if (!showing || host.Closing) return;
        if (clock!=null) clock.Text=Clock(Position);
        foreach (var wave in waves) wave.Time=Position;
        if (play!=null && (playing!=host.Player.Playing || play.Tag==null))
        {
            playing=host.Player.Playing;
            play.Tag=playing;
            play.Content=Ui.Drawing(playing?"pause":"play",Palette.OnAccent,17);
            var title=playing?"Пауза":"Воспроизвести";
            Ui.Label(play,title);
            ToolTip.SetTip(play,title+" · Пробел");
        }
        HighlightPhrase();
    }

    internal bool HandleKey(Key key)
    {
        if (key==Key.Escape && drag!=null) { CancelDrag(); return true; }
        if (!showing) return false;
        switch(key)
        {
            case Key.Space: Toggle(); return true;
            case Key.B: AddBookmark(); return true;
            case Key.Escape when narrow: host.Guard(()=>{Back(); return Task.CompletedTask;}); return true;
        }
        return false;
    }

    private void JobChanged(Guid id)
    {
        if (host.Closing || !attached) return;
        var running=host.Job(id);
        if (id==Guid.Empty)
        {
            if (hasImport!=(running!=null))
            {
                transient.IsVisible=running!=null;
                transient.Child=running==null ? null : ProgressPanel(Guid.Empty,running);
                hasImport=running!=null;
            }
            if (running!=null && libraryProgress!=null && libraryState!=null)
                DisplayProgress(running,libraryProgress,libraryState);
        }
        else if (id==selected && !transcriptMode)
        {
            if (running?.Title!=jobKey) RefreshPlayer();
            if (running!=null && trackProgress!=null && trackState!=null)
                DisplayProgress(running,trackProgress,trackState);
        }
    }

    private static void DisplayProgress(SessionJob job,ProgressBar bar,TextBlock state)
    {
        bar.Value=job.Progress;
        bar.IsIndeterminate=job.Progress<.001;
        state.Text=job.Title+(job.Progress>0 ? "  "+job.Progress.ToString("P0",Ui.Russian):"…");
    }

    private Control ProgressPanel(Guid id,SessionJob job)
    {
        var grid=GridOf("*,Auto","Auto,Auto",5);
        var title=grid.Put(Txt("",13,Palette.Ink,true));
        var cancel=ActionButton("Отменить","job.cancel."+id,()=>
        {
            var current=host.Job(id);
            if (current!=null) {current.Cancel();title.Text="Останавливаю…";}
        },quiet:true,tint:Palette.Accent);
        grid.Put(cancel,1);
        var bar=new ProgressBar { Height=4,Maximum=1, Foreground=Palette.Accent };
        grid.Put(bar,0,1,2);
        DisplayProgress(job,bar,title);
        if (id==Guid.Empty) { libraryProgress=bar; libraryState=title; }
        else { trackProgress=bar;trackState=title; }
        return Surface(grid,12);
    }
}
