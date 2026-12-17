using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Palette = Fari.Theme;

namespace Fari;

internal sealed class Waveform : Control
{
    private readonly double duration;
    private readonly IReadOnlyList<RecorderTrack> tracks;
    private readonly RecorderBookmark[] marks;
    private readonly AudioVersion version;
    private readonly Action<double> seek;
    private readonly bool mini;
    private float[] peaks = [];
    private double time;
    private double? hover;
    internal double Time
    {
        get => time;
        set { if (time==value) return; time=value; InvalidateVisual(); }
    }

    internal Waveform(RecorderSession item,IReadOnlyList<RecorderTrack> input,AudioVersion mode,
        double position,Action<double> seek,bool mini=false)
    {
        this.seek=seek;
        this.mini=mini;
        version=mode;
        tracks=input;
        duration=item.Duration;
        marks=mini? [] : item.Bookmarks.ToArray();
        time=position;
        ClipToBounds=true;
        Focusable=true;
        Cursor=new Cursor(StandardCursorType.Hand);
        Ui.Label(this,mini ? "Позиция в дорожке" : "Позиция записи. Стрелки перематывают на 5 секунд.");
        PointerMoved+=(_,e)=>
        {
            hover=At(e.GetPosition(this).X);
            ToolTip.SetTip(this,RecorderSession.Clock(hover.Value));
            InvalidateVisual();
        };
        PointerExited+=(_,_)=> { hover=null; InvalidateVisual(); };
        PointerPressed+=(_,e)=>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Pointer.Capture(this);
            hover=At(e.GetPosition(this).X);
            Focus(); InvalidateVisual();
            e.Handled=true;
        };
        PointerReleased+=(_,e)=>
        {
            if (e.Pointer.Captured!=this) return;
            e.Pointer.Capture(null);
            seek(At(e.GetPosition(this).X));
            e.Handled=true;
        };
        KeyDown+=(_,e)=>
        {
            switch(e.Key)
            {
                case Key.Home: seek(0); break;
                case Key.End: seek(duration); break;
                case Key.Left: seek(Math.Max(0,time-5)); break;
                case Key.Right: seek(Math.Min(duration,time+5)); break;
                default: return;
            }
            e.Handled=true;
        };
    }

    private double At(double x) => duration*Math.Clamp(x/Math.Max(1,Bounds.Width),0,1);

    private float[] Bins(int n)
    {
        var levels = new float[n];
        foreach(var track in tracks)
        {
            if (track.Duration<=0 || track.Waveform.Length==0) continue;
            var waveform=track.Waveform;
            double scale=waveform.Length*duration/n/track.Duration;
            float gain=version==AudioVersion.Original ? 1f : (float)track.Source.Gain;
            for (int i=0;i<n;i++)
            {
                int start=(int)Math.Min(i*scale,waveform.Length);
                int end=(int)Math.Min(Math.Ceiling((i+1)*scale),waveform.Length);
                for (int k=start;k<end;k++) levels[i]=Math.Max(levels[i],waveform[k]*gain);
            }
        }
        float top=Math.Max(.025f,levels.Max());
        for (int i=0;i<n;i++) levels[i]=MathF.Sqrt(levels[i]/top);
        return levels;
    }

    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        double width=Bounds.Width,h=Bounds.Height;
        dc.DrawRectangle(Brushes.Transparent,null,new Rect(Bounds.Size));
        if (width<3 || h<2 || duration<=0) return;
        int n=(int)Math.Clamp(Math.Round(width/(mini ? 2 : 2.85)),1,1600);
        if (peaks.Length!=n) peaks=Bins(n);
        var step=width/n;
        var past=new Pen(Palette.Accent,step*.63,lineCap:PenLineCap.Round);
        var future=new Pen(Palette.IdleWave,step*.63,lineCap:PenLineCap.Round);
        double head=Math.Clamp(time/duration,0,1)*width;
        for(int i=0;i<n;i++)
        {
            double x=(i+.5)*step;
            double amplitude=Math.Max(.6,(h*.43-1)*peaks[i]);
            dc.DrawLine(x<head?past:future,new Point(x,h/2-amplitude),new Point(x,h/2+amplitude));
        }
        foreach(var m in marks)
        {
            double x=Math.Clamp(m.Time/duration,0,1)*width;
            var tint = Palette.Dark ? Brushes.SandyBrown : Brushes.DarkOrange;
            dc.DrawLine(new Pen(tint,1.35),new Point(x,1),new Point(x,h-1));
            dc.DrawEllipse(tint,null,new Point(x,3),2.6,2.6);
        }
        if (hover is double preview)
        {
            double x=preview/duration*width;
            dc.DrawLine(new Pen(Palette.Secondary,1.1),new Point(x,0),new Point(x,h));
        }
        if (mini && head<=0) return;
        head=Math.Clamp(head,1,width-1);
        dc.DrawLine(new Pen(Palette.Ink,mini ? 1:1.55),new Point(head,1),new Point(head,h-1));
    }
}
