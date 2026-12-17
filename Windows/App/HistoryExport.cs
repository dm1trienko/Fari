using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class HistoryPage
{
    private static readonly (string Id, string Name, FileExportFormat Format, bool Timed)[] TranscriptFormats =
    [
        ("Txt","TXT для ИИ",FileExportFormat.Txt,false),
        ("TimedTxt","TXT с таймкодами",FileExportFormat.Txt,true),
        ("Markdown","Markdown со ссылками",FileExportFormat.Markdown,false),
        ("Json","JSON",FileExportFormat.Json,false),
        ("Srt","Субтитры SRT",FileExportFormat.Srt,false),
        ("Vtt","Субтитры WebVTT",FileExportFormat.Vtt,false)
    ];

    private void ShareMenu(Button anchor,RecorderSession recording)
    {
        Ui.Menu(anchor,(p,close)=>
        {
            void Add(string id,string name,Func<Task> work)=>p.Children.Add(Ui.Option("export."+id,name,()=>
            { close(); host.Guard(work); }));
            Add("audio","Аудио целиком…",()=>ExportDialog(recording,false));
            Add("excerpt","Фрагмент…",()=>ExportDialog(recording,true));
            Add("link","Ссылка на текущий момент",()=>CopyLink(recording,Position));
            if (!RecordingTranscript.HasText(recording)) return;
            p.Spacing=2;
            p.Children.Add(Rule());
            p.Children.Add(Txt("Расшифровка",12,Palette.Secondary,true));
            Add("copy","Копировать для ИИ",()=>CopyTranscript(recording));
            p.Children.Add(Ui.Tool("export.copy.as","Копировать в другом формате",button=>Ui.Menu(button,(menu,finish)=>
            {
                foreach (var choice in TranscriptFormats.Skip(1))
                    menu.Children.Add(Ui.Option("export.copy."+choice.Id,choice.Name,()=>
                    {
                        finish(); close();
                        host.Guard(()=>CopyTranscript(recording,choice.Format,choice.Timed));
                    }));
            })));
            foreach (var choice in TranscriptFormats)
                Add(choice.Id,choice.Name+"…",()=>ExportTranscript(recording,choice.Format,choice.Timed));
        },288);
    }

    private static string Suggested(string title,string suffix)
    {
        var safe=new string(title.Select(c=>Path.GetInvalidFileNameChars().Contains(c) || "<>:\"/\\|?*".Contains(c)?'_':c).Take(100).ToArray()).Trim(' ','.');
        return (safe.Length==0?"Fari":safe)+"."+suffix;
    }

    private async Task<string?> PickExport(string title,string name,string ext)
    {
        var picked=await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title=title, SuggestedFileName=Suggested(name,ext), DefaultExtension=ext,
            ShowOverwritePrompt=true, FileTypeChoices=[new FilePickerFileType(ext.ToUpperInvariant()) { Patterns=["*."+ext] }]
        });
        if (picked==null) return null;
        string path=picked.TryGetLocalPath()??throw new IOException("Выбери папку на этом компьютере.");
        host.CheckDestination(path);
        if (!string.Equals(Path.GetExtension(path),"."+ext,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Расширение не совпадает с форматом экспорта.");
        return path;
    }

    internal static string RenderTranscript(RecorderSession recording,FileExportFormat format,bool timed=false)
    {
        if (!RecordingTranscript.HasText(recording))
            throw new InvalidOperationException("В расшифровке нет текста.");
        return format switch
        {
            FileExportFormat.Txt => RecordingTranscript.Text(recording,timed),
            FileExportFormat.Markdown => RecordingTranscript.Markdown(recording),
            FileExportFormat.Json => RecordingTranscript.Json(recording),
            FileExportFormat.Srt or FileExportFormat.Vtt => FileFormats.Render(new FileTranscript
            {
                Phase=FilePhase.Done, InQueue=false,
                Phrases=RecordingTranscript.Ordered(recording).Select(p=>p with
                { Text=recording.SpeakerName(p)+". "+p.Text, Speaker=null }).ToArray()
            },format),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
    }

    private async Task CopyTranscript(RecorderSession recording,FileExportFormat format=FileExportFormat.Txt,bool timed=false)
    {
        var text=await Task.Run(()=>RenderTranscript(recording,format,timed));
        if (host.Closing) return;
        await Ui.CopyAsync(this,text);
        host.Alert(format==FileExportFormat.Txt && !timed ? "Текст для ИИ скопирован." : "Расшифровка скопирована.");
    }

    private async Task ExportTranscript(RecorderSession recording,FileExportFormat format,bool timed=false)
    {
        string name=format is FileExportFormat.Markdown or FileExportFormat.Json ? recording.Title :
            "Расшифровка "+recording.Date.ToLocalTime().ToString("yyyy-MM-dd HH-mm",CultureInfo.InvariantCulture);
        string? path=await PickExport("Сохранить расшифровку",name,format.Extension());
        if (path==null) return;
        await SaveTranscriptAsync(recording,format,timed,path,destination=>
        {
            if (host.Closing) throw new OperationCanceledException();
            host.Files.ValidateExport(destination);
        });
        host.Alert("Расшифровка сохранена в "+Path.GetFileName(path));
    }

    internal static async Task SaveTranscriptAsync(RecorderSession recording,FileExportFormat format,bool timed,
        string path,Action<string> validate)
    {
        if (!string.Equals(Path.GetExtension(path),"."+format.Extension(),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Расширение не совпадает с форматом экспорта.");
        // The native save dialog already requested confirmation for existing files.
        bool overwrite=File.Exists(path);
        var data=await Task.Run(()=>Encoding.UTF8.GetBytes(RenderTranscript(recording,format,timed)));
        // The library or input queue may have changed while rendering a long text.
        validate(path);
        await Task.Run(()=>LibraryFiles.WriteAtomic(path,data,overwrite));
    }

    internal static bool TryTime(string text,out double seconds)
    {
        seconds=0;
        var parts=text.Trim().Replace(',','.').Split(':');
        if (parts.Length is <1 or >3) return false;
        for(int i=0;i<parts.Length;i++)
        {
            var styles=i==parts.Length-1? NumberStyles.AllowDecimalPoint : NumberStyles.None;
            if (!double.TryParse(parts[i],styles,CultureInfo.InvariantCulture,out double n) ||
                !double.IsFinite(n) || n<0 || (i>0 && n>=60)) return false;
            seconds=seconds*60+n;
        }
        return double.IsFinite(seconds);
    }

    private static string Precise(double time)
    {
        long ms=(long)Math.Round(time*1000d);
        return RecorderSession.Clock(ms/1000d)+(ms%1000==0?"":","+(ms%1000).ToString("000"));
    }
    private abstract record ExportRequest;
    private sealed record AudioRequest(double Start,double End,RecorderQuality Format,AudioVersion Version) : ExportRequest;
    private sealed record TextRequest(double Start,double End,int Choice,bool Copy) : ExportRequest;
    private async Task ExportDialog(RecorderSession recording,bool excerpt,Guid? trackId=null,double? initial=null,
        bool preferText=false)
    {
        Flush();
        if (host.Job(recording.Id)!=null) throw new InvalidOperationException("Сначала дождись завершения обработки.");
        var mix=trackId!=null?recording.Tracks.Where(t=>t.Id==trackId).ToArray():Active(recording);
        if (mix.Length==0) throw new InvalidOperationException("Выбери хотя бы одну дорожку.");
        double length=Math.Min(recording.Duration,mix.Max(t=>t.Duration));
        bool current=recording.Id==selected;
        double from=excerpt ? Math.Clamp(initial??(current?Position:0),0,length) : 0;
        if (from>=length) from=0;
        double until=excerpt ? recording.Bookmarks.Where(m=>m.Time>from+.01&&m.Time<length).Select(m=>m.Time).DefaultIfEmpty(length).Min():length;
        string name=excerpt?"Сохранить фрагмент":"Экспорт аудио";
        var dialog=new Window { Width=452,SizeToContent=SizeToContent.Height,Title="Fari",Background=Palette.Base,CanResize=false,
            ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner };
        bool allowText=excerpt && RecordingTranscript.HasText(recording);
        bool textMode=allowText && preferText;
        var sources=mix.Select(t=>t.Id).ToHashSet();
        var tracks=Note(string.Join("   ·   ",mix.Select(t=>t.Source.Name)),13);
        tracks.MaxLines=2;
        ToolTip.SetTip(tracks,tracks.Text);
        var body=Stack(12,Ui.Heading(name,20),tracks);
        body.Margin=new Thickness(24);
        var mode=new Border();
        if (allowText) body.Children.Add(mode);
        var start=Ui.Entry("clip.start","Начало",Precise(from));
        var end=Ui.Entry("clip.end","Конец",Precise(until));
        if (excerpt)
        {
            var fields=GridOf("*,*",space:14);
            fields.Put(Stack(6,Txt("Начало",13,bold:true),start));
            fields.Put(Stack(6,Txt("Конец",13,bold:true),end),1);
            body.Children.Add(fields);
            body.Children.Add(Note("Длина записи "+Precise(length)+". Можно указать миллисекунды, например 00:01,500."));
        }
        var versions=Enum.GetValues<AudioVersion>();
        var chooseVersion=Identify(new ComboBox { ItemsSource=versions.Select(VersionLabel).ToArray(),
            SelectedIndex=(int)(current?version:AudioVersion.Original), HorizontalAlignment=HorizontalAlignment.Stretch },
            "clip.version","Версия звука");
        var qualities=new[]{RecorderQuality.High,RecorderQuality.Lossless,RecorderQuality.Wav,RecorderQuality.Speech,RecorderQuality.Compact};
        var format=Identify(new ComboBox { ItemsSource=qualities.Select(StudioRouting.Label).ToArray(),
            SelectedIndex=1,HorizontalAlignment=HorizontalAlignment.Stretch },"clip.format","Качество звука");
        var settings=GridOf("*,1.4*",space:12);
        settings.Put(Stack(6,Txt("Версия",13,bold:true),chooseVersion));
        settings.Put(Stack(6,Txt("Формат",13,bold:true),format),1);
        body.Children.Add(settings);
        var textFormat=Identify(new ComboBox { ItemsSource=TranscriptFormats.Select(f=>f.Name).ToArray(),
            SelectedIndex=0,HorizontalAlignment=HorizontalAlignment.Stretch },"clip.textFormat","Формат расшифровки");
        var textOptions=Stack(6,Txt("Формат файла",13,bold:true),textFormat,
            Note("На границах фрагмента реплики попадут в текст целиком. Время субтитров отсчитывается от начала фрагмента."));
        if (allowText) body.Children.Add(textOptions);
        var error=Note("");
        error.Foreground=Palette.Error;
        error.IsVisible=false;
        body.Children.Add(error);
        void Fail(string explanation) { error.Text=explanation; error.IsVisible=true; }
        void Confirm(bool copy)
        {
            if (excerpt && (!TryTime(start.Text??"",out from) || !TryTime(end.Text??"",out until) ||
                from>=until || until>length+.001 || from>=length))
            { Fail("Выбери начало раньше конца и проверь длительность."); return; }
            until=Math.Min(until,length);
            if (textMode)
            {
                if (!RecordingTranscript.HasText(recording,from,until,sources))
                { Fail("В этом интервале на выбранных дорожках нет текста. Измени границы или выбери другие дорожки в плеере."); return; }
                if (copy || textFormat.SelectedIndex>=0)
                    dialog.Close(new TextRequest(from,until,copy ? 0 : textFormat.SelectedIndex,copy));
                return;
            }
            if (format.SelectedIndex<0 || chooseVersion.SelectedIndex<0) return;
            dialog.Close(new AudioRequest(from,until,qualities[format.SelectedIndex],versions[chooseVersion.SelectedIndex]));
        }
        start.TextChanged+=(_,_)=>error.IsVisible=false;
        end.TextChanged+=(_,_)=>error.IsVisible=false;
        var ok=ActionButton("Сохранить…","clip.save",()=>Confirm(false),primary:true);
        ok.IsDefault=true;
        var copy=ActionButton("Копировать для ИИ","clip.copy",()=>Confirm(true),quiet:true,tint:Palette.Accent);
        void SelectMode(int index)
        {
            textMode=allowText && index==1;
            settings.IsVisible=!textMode;
            textOptions.IsVisible=copy.IsVisible=textMode;
            error.IsVisible=false;
            if (allowText) mode.Child=Segments("clip.kind",["Аудио","Расшифровка"],index,SelectMode);
        }
        SelectMode(textMode ? 1 : 0);
        var cancel=ActionButton("Отмена","clip.cancel",()=>dialog.Close(null),quiet:true);
        cancel.IsCancel=true;
        var footer=Row(8,cancel,copy,ok);
        footer.HorizontalAlignment=HorizontalAlignment.Right;
        body.Children.Add(footer);
        dialog.Content=body;
        var result=await dialog.ShowDialog<ExportRequest?>(Owner);
        if (result is TextRequest text)
        {
            var choice=TranscriptFormats[text.Choice];
            var piece=await Task.Run(()=>RecordingTranscript.Excerpt(recording,text.Start,text.End,sources,
                choice.Format is FileExportFormat.Srt or FileExportFormat.Vtt));
            if (host.Closing) return;
            if (text.Copy) await CopyTranscript(piece);
            else await ExportTranscript(piece,choice.Format,choice.Timed);
            return;
        }
        if (result is not AudioRequest request) return;
        string title=recording.Title+(trackId==null?"":" "+mix.Single().Source.Name)+(excerpt?" "+Precise(request.Start):"");
        var output=await PickExport(name,title,MediaTools.Extension(request.Format).TrimStart('.'));
        if (output==null) return;
        await host.ExportAsync(recording,mix,request.Version,output,request.Format,request.Start,request.End,File.Exists(output));
    }
}
