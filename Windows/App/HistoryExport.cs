using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class HistoryPage
{
    private void ShareMenu(Button anchor,RecorderSession recording)
    {
        Ui.Menu(anchor,(p,close)=>
        {
            void Add(string id,string name,Func<Task> work)=>p.Children.Add(Ui.Option("export."+id,name,()=>
            { close(); host.Guard(work); }));
            Add("audio","Аудио целиком…",()=>ExportDialog(recording,false));
            Add("excerpt","Фрагмент…",()=>ExportDialog(recording,true));
            Add("link","Ссылка на текущий момент",()=>CopyLink(recording,Position));
            if (recording.Phrases.Count==0) return;
            p.Children.Add(Rule());
            p.Children.Add(Txt("Расшифровка",12,Palette.Secondary,true));
            foreach(var format in Enum.GetValues<FileExportFormat>())
            {
                string name=format switch {FileExportFormat.Markdown=>"Markdown",FileExportFormat.Vtt=>"WebVTT",_=>format.ToString().ToUpperInvariant()};
                Add(format.ToString(),name+"…",()=>ExportTranscript(recording,format));
            }
        });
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

    private async Task ExportTranscript(RecorderSession recording,FileExportFormat format)
    {
        string? path=await PickExport("Сохранить расшифровку",recording.Title,format.Extension());
        if (path==null) return;
        var row=new FileTranscript
        {
            Name=recording.Title,Created=recording.Date,Model=recording.Model,Phase=FilePhase.Done,InQueue=false,
            Text=recording.Transcript,Phrases=recording.Phrases.Select(p=>p with
            {Text=recording.SpeakerName(p)+". "+p.Text, Speaker=null}).ToArray()
        };
        if (format==FileExportFormat.Json)
        {
            // Keep stable phrase/source IDs for downstream edits without exporting
            // recording-device identifiers, personal paths or the user's notes.
            var data=RecorderCodec.Serialize(new
            {
                recording.Title,recording.Date,recording.Model,recording.Duration,
                tracks=recording.Tracks.Select(t=>new { t.Id,t.Source.Name }),
                recording.Phrases
            });
            await FileFormats.Write(path,stream=>stream.WriteAsync(data).AsTask());
        }
        else await host.Files.SaveAsync(path,row,format);
        host.Alert("Расшифровка сохранена в "+Path.GetFileName(path));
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
    private sealed record AudioRequest(double Start,double End,RecorderQuality Format,AudioVersion Version);
    private async Task ExportDialog(RecorderSession recording,bool excerpt,Guid? trackId=null,double? initial=null)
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
        var body=Stack(14,Ui.Heading(name,20),Note(string.Join("   ·   ",mix.Select(t=>t.Source.Name)),13));
        body.Margin=new Thickness(24);
        var start=Ui.Entry("clip.start","Начало",Precise(from));
        var end=Ui.Entry("clip.end","Конец",Precise(until));
        if (excerpt)
        {
            var fields=GridOf("*,*",space:14);
            fields.Put(Stack(6,Txt("Начало",13,bold:true),start));
            fields.Put(Stack(6,Txt("Конец",13,bold:true),end),1);
            body.Children.Add(fields);
            body.Children.Add(Note("Время в минутах и секундах, например 01:24,500. Длина записи "+Precise(length)+"."));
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
        var error=Note("Выбери начало раньше конца и проверь длительность.");
        error.Foreground=Palette.Error;
        error.IsVisible=false;
        body.Children.Add(error);
        var ok=ActionButton("Сохранить…","clip.save",()=>
        {
            if (excerpt && (!TryTime(start.Text??"",out from) || !TryTime(end.Text??"",out until) ||
                from>=until || until>length+.001 || from>=length))
            {error.IsVisible=true;return;}
            if (format.SelectedIndex<0 || chooseVersion.SelectedIndex<0) return;
            dialog.Close(new AudioRequest(from,Math.Min(until,length),qualities[format.SelectedIndex],versions[chooseVersion.SelectedIndex]));
        },primary:true);
        ok.IsDefault=true;
        var cancel=ActionButton("Отмена","clip.cancel",()=>dialog.Close(null),quiet:true);
        cancel.IsCancel=true;
        var footer=Row(10,cancel,ok);
        footer.HorizontalAlignment=HorizontalAlignment.Right;
        body.Children.Add(footer);
        dialog.Content=body;
        var request=await dialog.ShowDialog<AudioRequest?>(Owner);
        if (request==null) return;
        string title=recording.Title+(trackId==null?"":" "+mix.Single().Source.Name)+(excerpt?" "+Precise(request.Start):"");
        var output=await PickExport(name,title,MediaTools.Extension(request.Format).TrimStart('.'));
        if (output==null) return;
        await host.ExportAsync(recording,mix,request.Version,output,request.Format,request.Start,request.End,File.Exists(output));
    }
}
