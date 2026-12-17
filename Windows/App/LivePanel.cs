using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Platform;
using System.Runtime.InteropServices;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed class LivePanel : Window
{
    private readonly TextBlock caption = Txt("",13,Palette.Ink,true);
    private readonly TextBlock transcript = Txt("",13,Palette.Secondary);
    private readonly TextBlock time = Txt("",13,Palette.Secondary);
    private readonly VoiceMeter meter = new() { Height=24, Width=76 };
    private readonly DispatcherTimer timeout = new() { Interval=TimeSpan.FromSeconds(8) };
    private Button? finish, original;

    [StructLayout(LayoutKind.Sequential)] private struct Frame { public int Left,Top,Right,Bottom; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint handle,out Frame rect);

    private Screen? ActiveDisplay()
    {
        if (OperatingSystem.IsWindows() && GetWindowRect(GetForegroundWindow(),out var r))
            return Screens.ScreenFromPoint(new PixelPoint(r.Left+(r.Right-r.Left)/2,r.Top+(r.Bottom-r.Top)/2)) ?? Screens.Primary;
        return Screens.Primary;
    }

    private LivePanel(double w,double h,bool notification,Preferences? preferences=null)
    {
        Title="Fari";
        Width=w;
        Height=h;
        CanResize=false;
        Topmost=true;
        ShowActivated=false;
        ShowInTaskbar=false;
        if (OperatingSystem.IsWindows())
        {
            // WS_EX_NOACTIVATE preserves the original editing control even
            // when the user clicks Stop on the panel with the mouse.
            Win32Properties.AddWindowStylesCallback(this,static (style,ex)=>(style,ex|0x08000000u));
        }
        SystemDecorations=SystemDecorations.None;
        Background=Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Opened += (_,_) =>
        {
            if (ActiveDisplay() is not { } screen) return;
            var bounds=screen.WorkingArea;
            var scale=screen.Scaling;
            int dx=Math.Max(0,bounds.Width-(int)(w*scale));
            int dy=Math.Max(0,bounds.Height-(int)(h*scale));
            int x=notification ? dx-(int)(22*scale) : (int)(dx*(preferences?.DictationPanelX ?? .5));
            int y=notification ? dy-(int)(20*scale) : preferences?.DictationPanelY is { } pos
                ? (int)(dy*pos) : dy-(int)(55*scale);
            Position=new PixelPoint(bounds.X+Math.Clamp(x,0,dx),bounds.Y+Math.Clamp(y,0,dy));
        };
        Closed += (_,_) => timeout.Stop();
    }

    private void SetPanel(Control control)
    {
        var box=Surface(control,15);
        box.BorderBrush=Palette.Border;
        box.BorderThickness=new Thickness(1);
        Content=box;
    }

    internal static LivePanel Voice(Action stop,Action cancel,Action useOriginal,Preferences settings,Action save)
    {
        var w=new LivePanel(480,100,false,settings) { Title="Диктовка Fari" };
        var top=GridOf("Auto,*,Auto,Auto,Auto,Auto","Auto,Auto",9);
        top.Put(Icon(Symbol.Mic,Palette.Accent,20));
        var handle=new Border { Background=Brushes.Transparent, Child=w.caption,
            Cursor=new Cursor(StandardCursorType.SizeAll) };
        ToolTip.SetTip(handle,"Перетащи панель за название");
        (PixelPoint Point,PixelPoint Origin)? start=null;
        handle.PointerPressed+=(_,e)=>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            start=(w.PointToScreen(e.GetPosition(w)),w.Position);
            e.Pointer.Capture(handle);
            e.Handled=true;
        };
        handle.PointerMoved+=(_,e)=>
        {
            if (start is not { } from || e.Pointer.Captured!=handle) return;
            var at=w.PointToScreen(e.GetPosition(w));
            if (w.Screens.ScreenFromPoint(at) is not { } display) return;
            var bounds=display.WorkingArea;
            int width=Math.Max(0,bounds.Width-(int)Math.Ceiling(w.Width*display.Scaling));
            int height=Math.Max(0,bounds.Height-(int)Math.Ceiling(w.Height*display.Scaling));
            int dx=Math.Clamp(from.Origin.X+at.X-from.Point.X-bounds.X,0,width);
            int dy=Math.Clamp(from.Origin.Y+at.Y-from.Point.Y-bounds.Y,0,height);
            w.Position=new PixelPoint(bounds.X+dx,bounds.Y+dy);
            settings.DictationPanelX=width==0 ? .5 : (double)dx/width;
            settings.DictationPanelY=height==0 ? .5 : (double)dy/height;
            save();
        };
        handle.PointerReleased+=(_,e)=>{ if(e.Pointer.Captured==handle) e.Pointer.Capture(null); start=null; };
        handle.PointerCaptureLost+=(_,_)=>start=null;
        top.Put(handle,1);
        top.Put(w.meter,2);
        w.meter.VerticalAlignment=VerticalAlignment.Center;
        top.Put(w.time,3);
        w.finish=IconButton(Symbol.Stop,"Завершить диктовку","voice.stop",stop,Palette.Accent);
        top.Put(w.finish,4);
        w.original=IconButton(Symbol.Text,"Использовать исходный текст","voice.original",useOriginal,Palette.Accent);
        w.original.IsVisible=false;
        top.Put(w.original,4);
        top.Put(IconButton(Symbol.Close,"Сохранить без вставки · Esc","voice.skip",cancel),5);
        top.Put(w.transcript,0,1,6);
        w.SetPanel(top);
        return w;
    }
    internal void Update(string label,string text,float peak,double elapsed,bool finishing,bool editing)
    {
        caption.Text=label;
        int cut=Math.Max(0,text.Length-55);
        if (cut>0 && char.IsLowSurrogate(text[cut])) cut--;
        transcript.Text=string.IsNullOrEmpty(text) ? (finishing ? "Готовлю текст…" : "Текст появится по мере распознавания") :
            cut>0 ? "…"+text[cut..] : text;
        meter.Push(finishing ? 0 : peak);
        time.Text=Clock(elapsed);
        if (finish!=null) { finish.IsEnabled=!finishing; finish.IsVisible=!editing; }
        if (original!=null) original.IsVisible=editing;
    }

    private sealed class VoiceMeter : Control
    {
        private readonly double[] heights=new double[19];
        internal void Push(float peak)
        {
            Array.Copy(heights,1,heights,0,heights.Length-1);
            heights[^1]=float.IsFinite(peak) ? Math.Sqrt(Math.Clamp(peak,0,1)) : 0;
            InvalidateVisual();
        }
        public override void Render(DrawingContext context)
        {
            var step=Bounds.Width/heights.Length;
            for (int i=0;i<heights.Length;i++)
            {
                double h=2+heights[i]*Math.Max(0,Bounds.Height-2);
                context.DrawRectangle(heights[i]>.98 ? Palette.Error : Palette.Accent,null,
                    new Rect(i*step,(Bounds.Height-h)/2,Math.Max(1,step-1.6),h),1.2,1.2);
            }
        }
    }

    internal static LivePanel Message(string title,string details,string accept,Action ok,Action cancel,bool temporary=false)
    {
        var w=new LivePanel(422,152,true);
        var body=Note(details,13);
        body.MaxLines=2;
        ToolTip.SetTip(body,details);
        var actions=GridOf("*,Auto,Auto","Auto,Auto",5);
        actions.Put(Txt(title,15,Palette.Ink,true),0,0,2);
        actions.Put(IconButton(Symbol.Close,"Закрыть","notification.dismiss",cancel),2);
        actions.Put(body,0,1,3);
        var button=ActionButton(accept,"notification.action",ok,quiet:true,tint:Palette.Accent);
        button.HorizontalAlignment=HorizontalAlignment.Right;
        w.SetPanel(Stack(5,actions,button));
        if (temporary) { w.timeout.Tick+=(_,_)=>cancel(); w.timeout.Start(); }
        return w;
    }
}
