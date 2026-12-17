using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class HistoryPage
{
    private readonly Dictionary<Guid,Border> visiblePhrases=[];
    private ListBox? phrases;
    private Guid? spoken;
    private int spokenIndex=-1;
    private RecorderPhrase[] filtered=[];
    private readonly DispatcherTimer noteTimer=new() {Interval=TimeSpan.FromMilliseconds(340)};
    private Guid? noteId;
    private TextBox? editor;
    private bool unsaved;
    private string? savedNote;
    private TextBlock? noteState;

    private void SetupEditor()
    {
        mixerTimer.Tick+=(_,_) =>
        {
            try
            {
                FlushMix();
                if (host.Player.Playing) Seek(Position);
                if (versionButton?.Content is StackPanel parts && parts.Children.OfType<TextBlock>().FirstOrDefault() is { } label)
                    label.Text=VersionLabel(version);
            }
            catch(Exception e) { host.Alert(e.Message); }
        };
        noteTimer.Tick+=(_,_) =>
        {
            noteTimer.Stop();
            try { Flush(); }
            catch(Exception e)
            {
                if (noteState!=null) noteState.Text="Не удалось сохранить. Скопируй текст до выхода.";
                host.Alert(e.Message);
            }
        };
    }

    private void ClearEditor()
    {
        noteTimer.Stop();
        noteState=null;
        editor=null;
        noteId=null;
        unsaved=false;
    }

    // Navigation, library changes, closing to tray and exit all drain the same
    // pending edit. Recording analysis can update other fields concurrently.
    internal void Flush()
    {
        FlushMix();
        noteTimer.Stop();
        // TextChanged is deferred by Avalonia. An immediate Ctrl+Q or link
        // activation can run before that event has set the dirty flag.
        if (noteId is not { } id || editor==null) return;
        string text=editor.Text ?? "";
        if (text==savedNote) return;
        var next=host.Library.Update(id,s=>
        {
            if (s.Notes!=savedNote && s.Notes!=text) throw new IOException("Заметка изменилась в другом окне. Скопируй свой текст.");
            s.Notes=text;
        });
        if (id==item?.Id) item.Notes=next.Notes;
        savedNote=text;
        unsaved=false;
        if (noteState!=null) noteState.Text="Сохранено";
    }

    private Control Notes(RecorderSession s)
    {
        bool restoreFocus=editor?.IsFocused==true;
        if (editor==null || noteId!=s.Id)
        {
            noteId=s.Id;
            savedNote=s.Notes;
            unsaved=false;
            editor=Ui.Entry("notes.editor","Добавь мысли или итоги разговора…",s.Notes);
            editor.AcceptsReturn=true;
            editor.MinHeight=72;
            editor.FontSize=15;
            editor.Padding=new Thickness(16);
            editor.TextWrapping=TextWrapping.Wrap;
            editor.VerticalAlignment=VerticalAlignment.Stretch;
            editor.VerticalContentAlignment=VerticalAlignment.Top;
            var input=editor;
            editor.TextChanged+=(_,_) =>
            {
                if (input!=editor) return;
                unsaved=(input.Text??"")!=savedNote;
                if (noteState!=null) noteState.Text=unsaved?"Сохраняю…":"Сохранено";
                noteTimer.Stop();
                if (unsaved) noteTimer.Start();
            };
        }
        if (editor.Parent is Panel old) old.Children.Remove(editor);
        var content=GridOf("*","*,Auto",8);
        content.Put(editor);
        noteState=content.Put(Txt(unsaved?"Сохраняю…":"Изменения сохраняются автоматически",12,Palette.Secondary),0,1);
        if (restoreFocus) Dispatcher.UIThread.Post(()=>editor?.Focus(),DispatcherPriority.Loaded);
        return content;
    }

    private void ResetPhrases()
    {
        phrases=null;
        filtered=[];
        spoken=null; spokenIndex=-1;
        visiblePhrases.Clear();
    }

    private Control TextPage(RecorderSession s)
    {
        var grid=GridOf("*","Auto,Auto,*");
        var status=Stack(8);
        if (host.Job(s.Id) is { } job) status.Children.Add(ProgressPanel(s.Id,job));
        else if (s.Pending is { } plan)
        {
            var pending=GridOf("*,Auto,Auto",space:12);
            pending.Put(Note("Обработка прервана. Звук сохранен.",13));
            var retry=SessionHost.ResumePlan(plan);
            var label=retry.Model!=null && retry!=plan ? "Продолжить с tinyASR" : "Продолжить";
            pending.Put(ActionButton(label,"recognize.retry",()=>host.Guard(()=>host.PrepareAsync(s.Id,retry)),
                quiet:true,tint:Palette.Accent),1);
            pending.Put(IconButton(Symbol.Close,"Скрыть задачу","recognize.dismiss",()=>host.Edit(s.Id,t=>t.Pending=null)),2);
            status.Children.Add(Surface(pending,12));
        }
        if (s.Tracks.Any(t=>t.Issue!=null) || s.Interrupted)
        {
            var problem=Note(s.Interrupted ? "Запись завершена досрочно. Доступный звук сохранен. Подробности в журнале." :
                "Есть проблемы с дорожками. В разделе «Дорожки» указана причина.");
            problem.Foreground=Palette.Error;
            status.Children.Add(problem);
        }
        if (s.Phrases.Count==0)
        {
            if (host.Job(s.Id)==null && s.Pending==null)
            {
                var card=GridOf("*,Auto",space:12);
                bool tried=!string.IsNullOrWhiteSpace(s.Model);
                string hint=!tried ? "Выбери дорожки для расшифровки на этом компьютере."
                    : !TranscriptModels.TinyOnly && host.AvailableModels.Any(m=>m!=s.Model)
                        ? "Звук сохранен. Проверь дорожки или попробуй другую модель."
                        : "Звук сохранен. Проверь, на каких дорожках слышно речь.";
                card.Put(Stack(5,Txt(tried?"Речь не распознана":"Аудио сохранено",15,bold:true),Note(hint,13)));
                var start=ActionButton(tried?"Повторить":"Расшифровать","recognize.open",()=>{},Symbol.Text,primary:true);
                start.Click+=(_,_)=>RecognitionMenu(start,s);
                start.IsEnabled=s.Tracks.Any(t=>t.Duration>0);
                card.Put(start,1);
                status.Children.Add(Surface(card,17));
            }
            grid.Put(status);
            return grid;
        }

        if (status.Children.Count>0) status.Margin=new Thickness(0,0,0,9);
        grid.Put(status);
        var tools=GridOf("*,Auto,Auto,Auto",space:7);
        var find=Ui.Entry("transcript.query","Найти в тексте",detailQuery??"");
        find.HorizontalAlignment=HorizontalAlignment.Stretch;
        var holder = new Border { Child=find, HorizontalAlignment=HorizontalAlignment.Left, Width=302 };
        tools.Put(holder);
        tools.SizeChanged+=(_,_)=>holder.Width=Math.Clamp(tools.Bounds.Width-216,120,350);
        var clip=ActionButton("Фрагмент","transcript.clip",()=>host.Guard(()=>ExportDialog(s,true,preferText:true)),quiet:true);
        clip.Content=Row(6,Ui.Drawing("cut",size:15),Txt("Фрагмент",13,Palette.Secondary));
        tools.Put(clip,1);
        var recognize=IconButton(Symbol.Text,"Выбрать дорожки и расшифровать","recognize.open",()=>{});
        recognize.IsEnabled=host.Job(s.Id)==null;
        recognize.Click+=(_,_)=>RecognitionMenu(recognize,s);
        tools.Put(recognize,2);
        var copy=Ui.Glyph("transcript.copy","Копировать для ИИ","copy",()=>host.Guard(()=>CopyTranscript(s)),size:15);
        copy.IsEnabled=RecordingTranscript.HasText(s);
        tools.Put(copy,3);
        tools.Margin=new Thickness(0,0,0,10);
        grid.Put(tools,0,1);
        var content=new Border();
        grid.Put(content,0,2);
        void FilterText()
        {
            ResetPhrases();
            string term=(find.Text??"").Trim();
            detailQuery=find.Text;
            filtered=s.Phrases.Where(p=>term.Length==0 || p.Text.Contains(term,StringComparison.CurrentCultureIgnoreCase)
                || s.SpeakerName(p).Contains(term,StringComparison.CurrentCultureIgnoreCase)).OrderBy(p=>p.Start).ToArray();
            if (filtered.Length==0) { content.Child=Note("Совпадений нет.",14); return; }
            var view=Identify(new ListBox
            {
                ItemsSource=filtered, Padding=new Thickness(0), BorderThickness=new Thickness(0),
                Background=Brushes.Transparent, AutoScrollToSelectedItem=false,
                ItemTemplate=new FuncDataTemplate<RecorderPhrase>((p,_)=>p==null?null:Phrase(s,p),false)
            },"transcript.phrases","Расшифровка по времени");
            ScrollViewer.SetHorizontalScrollBarVisibility(view,Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
            Ui.PlainSelection(view);
            view.SelectionChanged+=(_,_)=>{ if (phrases==view && view.SelectedItem is RecorderPhrase p) Seek(p.Start); };
            phrases=view;
            content.Child=view;
            HighlightPhrase();
        }
        find.TextChanged+=(_,_)=>{ if ((find.Text??"")!=(detailQuery??"")) FilterText(); };
        FilterText();
        return grid;
    }

    private Control Phrase(RecorderSession s,RecorderPhrase p)
    {
        var row=GridOf("Auto,*","Auto,Auto",5);
        var stamp=ActionButton(Clock(p.Start),"phrase."+p.Id,()=>Seek(p.Start),quiet:true,tint:Palette.Accent);
        stamp.Padding=new Thickness(2,0);
        stamp.MinHeight=21;
        stamp.MinWidth=s.Duration>=3600?70:52;
        stamp.VerticalAlignment=VerticalAlignment.Top;
        stamp.HorizontalContentAlignment=HorizontalAlignment.Left;
        ToolTip.SetTip(stamp,"Перейти к "+Clock(p.Start));
        row.Put(stamp); Grid.SetRowSpan(stamp,2);
        row.Put(Txt(s.SpeakerName(p),12,Palette.Secondary,true),1);
        var text=new SelectableTextBlock
        {
            Text=p.Text, TextWrapping=TextWrapping.Wrap, Foreground=Palette.Ink, FontSize=15, LineHeight=22,
            SelectionBrush=Palette.Selection, SelectionForegroundBrush=Palette.Ink
        };
        row.Put(text,1,1);
        var box=new Border
        {
            Child=row, Padding=new Thickness(8,10), CornerRadius=new CornerRadius(8),
            BorderThickness=new Thickness(3,0,0,0), Margin=new Thickness(0,2,2,2)
        };
        box.AttachedToVisualTree+=(_,_)=>{ visiblePhrases[p.Id]=box; Highlight(box,p.Id==spoken); };
        box.DetachedFromVisualTree+=(_,_)=>{ if (visiblePhrases.GetValueOrDefault(p.Id)==box) visiblePhrases.Remove(p.Id); };
        return box;
    }
    private static void Highlight(Border? row,bool enabled)
    {
        if (row==null) return;
        row.Background=enabled ? Palette.Highlight : Brushes.Transparent;
        row.BorderBrush=enabled ? Palette.Accent : Brushes.Transparent;
    }
    private void HighlightPhrase()
    {
        if (phrases==null || filtered.Length==0) return;
        double at=Position;
        if (spokenIndex>=0 && filtered[spokenIndex].Start<=at && at<filtered[spokenIndex].End &&
            (spokenIndex+1==filtered.Length || filtered[spokenIndex+1].Start>at)) return;
        int left=0,right=filtered.Length;
        while(left<right)
        {
            int m=(left+right)/2;
            if (filtered[m].Start<=at) left=m+1; else right=m;
        }
        int index=left-1;
        if (index>=0 && filtered[index].End<=at) index=-1;
        if (index==spokenIndex) return;
        if (spoken.HasValue) Highlight(visiblePhrases.GetValueOrDefault(spoken.Value),false);
        spokenIndex=index;
        spoken=index<0?null:filtered[index].Id;
        if (spoken.HasValue)
        {
            Highlight(visiblePhrases.GetValueOrDefault(spoken.Value),true);
            if (host.Player.Playing && !phrases.IsPointerOver) phrases.ScrollIntoView(filtered[spokenIndex]);
        }
    }

    internal static ComboBox RecordingModelPicker(string[] models,string current) =>
        Identify(new ComboBox { ItemsSource=models.Select(SessionHost.ModelName).ToArray(),
            SelectedIndex=Math.Max(0,Array.IndexOf(models,current)),HorizontalAlignment=HorizontalAlignment.Stretch },
            "recognize.model","Модель для этой расшифровки");

    private void RecognitionMenu(Button anchor,RecorderSession s)
    {
        Ui.Menu(anchor,(p,close)=>
        {
            p.Children.Add(Txt("Расшифровка",16,bold:true));
            string[] models=host.AvailableModels.Count>0 ? [..host.AvailableModels] : [host.Model];
            var picker=RecordingModelPicker(models,host.Model);
            if (models.Length>1)
            {
                p.Children.Add(Note("Модель для этой расшифровки"));
                p.Children.Add(picker);
            }
            else p.Children.Add(Note(SessionHost.ModelName(models[0])+"   ·   На этом компьютере"));
            var marks=new List<(RecorderTrack Track, CheckBox Box)>();
            var run=ActionButton("Расшифровать","recognize.start",()=>{},primary:true);
            run.HorizontalAlignment=HorizontalAlignment.Stretch;
            void Update() => run.IsEnabled=marks.Any(x=>x.Box.IsChecked==true);
            foreach (var t in s.Tracks)
            {
                var box=Identify(new CheckBox
                {
                    Content=Txt(t.Source.Name), IsChecked=t.Source.Transcribe && t.Duration>0,
                    IsEnabled=t.Duration>0, HorizontalAlignment=HorizontalAlignment.Stretch
                },"recognize."+t.Id,t.Source.Name);
                marks.Add((t,box));
                box.IsCheckedChanged+=(_,_)=>Update();
                p.Children.Add(box);
            }
            p.Children.Add(Rule());
            var separate=new CheckBox { Content="Различать голоса", IsChecked=host.SpeakersInstalled&&host.AutoSpeakers, IsEnabled=host.SpeakersInstalled };
            if (!TranscriptModels.TinyOnly)
            {
                p.Children.Add(separate);
                if (!host.SpeakersInstalled)
                    p.Children.Add(Note("Модуль голосов доступен в настройках."));
            }
            var smart=new CheckBox { Content="Название по тексту",IsChecked=host.Profile.SmartName&&!s.ManuallyNamed,IsEnabled=!s.ManuallyNamed };
            p.Children.Add(smart);
            if (s.Phrases.Count>0) p.Children.Add(Note("Обновится текст выбранных дорожек. Остальные части сохранятся."));
            run.Click+=(_,_)=>host.Guard(async ()=>
            {
                var selectedTracks=marks.Where(x=>x.Box.IsChecked==true).Select(x=>x.Track.Id).ToHashSet();
                if (picker.SelectedIndex<0) return;
                var plan=new RecorderPreparation { Model=models[picker.SelectedIndex],SmartName=smart.IsChecked==true,
                    Speakers=separate.IsChecked==true,Convert=s.Pending?.Convert==true };
                close();
                if (s.Phrases.Any(t=>selectedTracks.Contains(t.SourceId)) &&
                    await Ui.Ask(Owner,"Обновить расшифровку?","Когда новый текст будет готов, он заменит предыдущий для выбранных дорожек.","Обновить")==null)
                    return;
                await host.PrepareAsync(s.Id,plan,selectedTracks);
            });
            Update();
            p.Children.Add(run);
        },320);
    }
}
