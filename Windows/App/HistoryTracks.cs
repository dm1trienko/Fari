using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class HistoryPage
{
    private readonly DispatcherTimer mixerTimer = new() { Interval=TimeSpan.FromMilliseconds(260) };
    private readonly Dictionary<Guid,(double Gain, RecorderEffects Effects)> changes = [];
    private Guid? mixing;

    private void MixChanged(RecorderSession s,RecorderTrack track)
    {
        if (s.Id!=selected) return;
        mixing=s.Id;
        changes[track.Id]=(track.Source.Gain,track.Source.Effects.DeepCopy());
        version=AudioVersion.Mixer;
        mixerTimer.Stop();
        mixerTimer.Start();
    }

    private void FlushMix()
    {
        mixerTimer.Stop();
        if (mixing is not { } id || changes.Count==0) return;
        var updated=host.Library.Update(id,recording=>
        {
            foreach(var t in recording.Tracks)
            {
                if (!changes.TryGetValue(t.Id,out var next)) continue;
                t.Source.Gain=next.Gain;
                t.Source.Effects=next.Effects.DeepCopy();
            }
        });
        if (item?.Id==id) item=updated;
        changes.Clear();
        mixing=null;
    }

    private Control Tracks(RecorderSession s)
    {
        var panel=Stack(14);
        var heading=GridOf("*,Auto");
        heading.Put(Txt("Дорожки",16,bold:true));
        if (muted.Count>0 || solo.HasValue)
            heading.Put(ActionButton("Слушать все","tracks.all",()=>
            {
                muted.Clear();solo=null;RefreshMix();
            },quiet:true,tint:Palette.Accent),1);
        panel.Children.Add(heading);
        if (s.Tracks.Count==0) panel.Children.Add(Note("В этой записи нет доступных дорожек."));
        int n=0;
        foreach(var t in s.Tracks)
        {
            if (n++!=0) panel.Children.Add(Rule());
            string prefix="track."+t.Id;
            var track=Stack(6);
            bool playingHere=solo.HasValue ? solo==t.Id : !muted.Contains(t.Id);
            var name=GridOf("Auto,*,Auto",space:8);
            name.Put(Icon(t.Source.Kind switch
                { RecorderSourceKind.Microphone=>Symbol.Mic, RecorderSourceKind.System=>Symbol.System,_=>Symbol.App }));
            var text=name.Put(Txt(t.Source.Name,14,playingHere?Palette.Ink:Palette.Secondary,true),1);
            ToolTip.SetTip(text,t.Source.Name);
            var menu=IconButton(Symbol.Menu,"Действия с дорожкой",prefix+".actions",()=>{});
            menu.Click+=(_,_)=>Ui.Menu(menu,(p,close)=>
            {
                p.Children.Add(Ui.Option(prefix+".rename","Переименовать",()=>
                {
                    close();
                    host.Guard(async ()=>
                    {
                        var title=await Ui.Ask(Owner,"Название дорожки",null,"Сохранить",t.Source.Name);
                        if (!string.IsNullOrWhiteSpace(title)) host.Edit(s.Id,r=>r.Tracks.First(x=>x.Id==t.Id).Source.Name=title);
                    });
                }));
                p.Children.Add(Ui.Option(prefix+".save","Сохранить дорожку…",()=>
                { close(); host.Guard(()=>ExportDialog(s,false,t.Id)); }));
                p.Children.Add(Ui.Option(prefix+".text","Расшифровать дорожку",()=>
                {
                    close();
                    host.Guard(async ()=>
                    {
                        if (s.Phrases.Any(p=>p.SourceId==t.Id) && await Ui.Ask(Owner,"Обновить текст дорожки?",
                            "После распознавания новый текст заменит старый для этой дорожки.","Обновить")==null) return;
                        await host.PrepareAsync(s.Id,new RecorderPreparation { Model=host.Model, Speakers=host.AutoSpeakers&&host.SpeakersInstalled,
                            Convert=s.Pending?.Convert==true },new HashSet<Guid>{t.Id});
                    });
                }));
                p.Children.Add(Ui.Option(prefix+".folder","Показать в Проводнике",()=>
                { close(); host.Guard(()=> { host.Reveal(host.Library.DirectoryFor(s.Id));return Task.CompletedTask; }); }));
            });
            name.Put(menu,2);
            track.Children.Add(name);
            if (t.Issue!=null)
            {
                var problem=Note(t.Issue);
                problem.Foreground=Palette.Error;
                track.Children.Add(problem);
            }

            var wave=new Waveform(s,[t],version,Position,Seek,true) {Height=31,Opacity=playingHere?1:.46};
            waves.Add(wave);
            track.Children.Add(wave);
            var row=GridOf("Auto,*,Auto,Auto,Auto",space:6);
            row.Put(IconButton(playingHere?Symbol.Speaker:Symbol.Muted,playingHere?"Выключить в плеере":"Включить в плеере",
                prefix+".mute",()=>
                {
                    if (solo.HasValue)
                    {
                        muted.Clear();
                        foreach (var other in s.Tracks.Where(o=>o.Id!=solo)) muted.Add(other.Id);
                        solo=null;
                    }
                    if (!muted.Add(t.Id)) muted.Remove(t.Id);
                    RefreshMix();
                },playingHere?Palette.Accent:Palette.Secondary));
            var level=Identify(new Slider {Minimum=0, Maximum=2,Value=t.Source.Gain,TickFrequency=.05,SmallChange=.05,
                LargeChange=.2,HorizontalAlignment=HorizontalAlignment.Stretch, MinWidth=65, Height=31},
                prefix+".level","Громкость в микшере");
            row.Put(level,1);
            var value=row.Put(Txt(t.Source.Gain.ToString("P0",Ui.Russian),12,Palette.Secondary),2);
            value.MinWidth=45;
            level.ValueChanged+=(_,_) =>
            {
                if (Math.Abs(level.Value-t.Source.Gain)<.00001) return;
                t.Source.Gain=level.Value;
                value.Text=t.Source.Gain.ToString("P0",Ui.Russian);
                MixChanged(s,t);
            };
            var effects=IconButton(Symbol.Sliders,"Настроить обработку",prefix+".effects",()=>{},
                t.Source.Effects.Enabled ? Palette.Accent : Palette.Secondary);
            effects.Click+=(_,_)=> ShowFlyout(effects,new RecorderEffectsEditor(t.Source.Effects.DeepCopy(),next=>
            {
                t.Source.Effects=next.DeepCopy();
                MixChanged(s,t);
            }));
            row.Put(effects,3);
            var soloButton=ActionButton("Соло",prefix+".solo",()=>
            {solo=solo==t.Id ? null:t.Id;RefreshMix();},quiet:true,tint:solo==t.Id?Palette.Accent:Palette.Ink);
            soloButton.Background=solo==t.Id?Palette.Selection:Palette.Raised;
            row.Put(soloButton,4);
            track.Children.Add(row);
            string format=Path.GetExtension(t.File).TrimStart('.').ToUpperInvariant();
            track.Children.Add(Txt($"{format}   ·   48 кГц   ·   {Clock(t.Duration)}   ·   {Ui.Size(t.Bytes)}",12,Palette.Secondary));
            if (StudioRouting.Summary(t.Source.Effects,true) is {Length:>0} description) track.Children.Add(Note(description));
            panel.Children.Add(track);
        }
        return panel;
    }

    private void AddBookmark()
    {
        if (item==null) return;
        double at=Position;
        host.Edit(item.Id,s=>
        {
            s.Bookmarks.Add(new() { Time=at,Title="Закладка "+(s.Bookmarks.Count+1) });
            s.Bookmarks.Sort((a,b)=>a.Time.CompareTo(b.Time));
        });
        if (!roomy && currentPane!=Pane.Bookmarks) host.Alert("Закладка на "+Clock(at));
    }

    private Control Bookmarks(RecorderSession s)
    {
        var panel=Stack(8);
        var heading=GridOf("*,Auto");
        heading.Put(Txt("Закладки",16,bold:true));
        heading.Put(ActionButton("Добавить","marks.add",AddBookmark,Symbol.Add,quiet:true,tint:Palette.Accent),1);
        panel.Children.Add(heading);
        if (s.Bookmarks.Count==0) panel.Children.Add(Note("Нажми B во время прослушивания, чтобы отметить момент.",13));
        foreach (var mark in s.Bookmarks.OrderBy(m=>m.Time))
        {
            var line=GridOf("Auto,*,Auto",space:8);
            line.Put(ActionButton(Clock(mark.Time),"mark.time."+mark.Id,()=>Seek(mark.Time),quiet:true,tint:Palette.Accent));
            var jump=ActionButton(mark.Title,"mark."+mark.Id,()=>Seek(mark.Time),quiet:true);
            jump.HorizontalAlignment=HorizontalAlignment.Stretch;
            jump.HorizontalContentAlignment=HorizontalAlignment.Left;
            ToolTip.SetTip(jump,mark.Title);
            line.Put(jump,1);
            var more=IconButton(Symbol.Menu,"Действия с закладкой","mark.menu."+mark.Id,()=>{});
            more.Click+=(_,_)=>Ui.Menu(more,(p,close)=>
            {
                p.Children.Add(Ui.Option("mark.rename","Переименовать",()=>
                {
                    close();
                    host.Guard(async ()=>
                    {
                        var label=await Ui.Ask(Owner,"Закладка на "+Clock(mark.Time),null,"Сохранить",mark.Title);
                        if (!string.IsNullOrWhiteSpace(label)) host.Edit(s.Id,r=>r.Bookmarks.First(b=>b.Id==mark.Id).Title=label);
                    });
                }));
                p.Children.Add(Ui.Option("mark.link","Копировать ссылку",()=>
                { close();host.Guard(()=>CopyLink(s,mark.Time)); }));
                p.Children.Add(Ui.Option("mark.fragment","Фрагмент от закладки…",()=>
                { close();host.Guard(()=>ExportDialog(s,true,null,mark.Time)); }));
                p.Children.Add(Ui.Option("mark.delete","Удалить закладку",()=>
                {
                    close();
                    host.Edit(s.Id,r=>r.Bookmarks.RemoveAll(b=>b.Id==mark.Id));
                },color:Palette.Error));
            });
            line.Put(more,2);
            panel.Children.Add(line);
        }
        return panel;
    }

    private Control Journal(RecorderSession s)
    {
        var panel=Stack(9,Txt("Журнал записи",16,bold:true));
        if (s.Events.Count==0) panel.Children.Add(Note("Для этой записи событий нет.",13));
        foreach(var entry in s.Events.OrderBy(x=>x.Time))
        {
            var row=GridOf("Auto,*",space:13);
            row.Put(ActionButton(Clock(entry.Time),"event."+entry.Id,()=>Seek(entry.Time),quiet:true,tint:Palette.Accent));
            var name=s.Tracks.Find(t=>t.Id==entry.SourceId)?.Source.Name;
            row.Put(Note((name==null?"":name+"   ·   ")+entry.Message,13),1);
            panel.Children.Add(row);
        }
        return Scroll(panel);
    }
}
