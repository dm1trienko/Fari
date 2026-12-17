using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed class SourceCheckWindow : Window
{
    private readonly IStudioHost host;
    private readonly TextBlock timer = Txt("",13,Palette.Secondary,true);
    private readonly TextBlock guidance = Note("",13);
    private readonly Button stop,again;
    private readonly StackPanel inputs = Stack(12);
    private readonly Dictionary<Guid,Action<SourceLevel>> rows = [];
    private CancellationTokenSource? active;
    private bool closed;

    internal SourceCheckWindow(IStudioHost session)
    {
        host = session;
        Title = "Проверка звука · Fari";
        Width = 516;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Palette.Base;
        Foreground = Palette.Ink;

        var header = GridOf("*,Auto");
        header.Put(Txt("Проверка звука",21,bold:true));
        header.Put(timer,1);
        var list = Scroll(inputs);
        list.MaxHeight = 282;
        var actions = GridOf("Auto,*,Auto");
        stop = actions.Put(ActionButton("Остановить","studio.check.stop",Stop,Symbol.Stop));
        again = actions.Put(ActionButton("Повторить","studio.check.again",()=>_ = RunAsync(),Symbol.Reset));
        actions.Put(ActionButton("Закрыть","studio.check.close",Close,primary:true),2);
        var body = Stack(15,header,guidance,Surface(list),Note("Fari не сохраняет звук и не передает его на выходы."),actions);
        body.Margin = new Thickness(22);
        Content = body;
        KeyDown += (_,e) => { if (e.Key==Key.Escape) { e.Handled=true; Close(); } };
        Opened += (_,_)=> _ = RunAsync();
        Closing += (_,_) => Stop();
        Closed += (_,_) => { closed=true; Stop(); };
        PropertyChanged += (_,e) =>
        {
            if ((e.Property==IsVisibleProperty && !IsVisible) ||
                (e.Property==WindowStateProperty && WindowState==WindowState.Minimized)) Stop();
        };
    }

    private void Stop() => active?.Cancel();

    private sealed class LevelBar : Control
    {
        private double value;
        public void Update(float peak)
        {
            double next = float.IsFinite(peak) ? Math.Clamp(peak,0,1) : 0;
            if (value == next) return;
            value = next;
            InvalidateVisual();
        }

        public override void Render(DrawingContext dc)
        {
            double y = Math.Max(0, (Bounds.Height-5)/2);
            dc.DrawRectangle(Palette.Border,null,new Rect(0,y,Bounds.Width,5),2.5,2.5);
            if (value > 0) dc.DrawRectangle(Palette.Accent,null,new Rect(0,y,Bounds.Width*value,5),2.5,2.5);
        }
    }

    private void AddRow(RecorderSource source)
    {
        string name = source.Kind==RecorderSourceKind.Microphone && source.Uid==null
            ? host.Devices.Inputs.FirstOrDefault(e=>e.IsDefault)?.Name ?? source.Name : source.Name;
        var graph = GridOf("22,*,Auto","Auto,Auto",5);
        graph.Put(Icon(StudioInputStrip.KindIcon(source),Palette.Secondary));
        var title = graph.Put(Txt(name,14,bold:true),1);
        ToolTip.SetTip(title,name);
        var state = graph.Put(Identify(Txt("",13),"studio.check.state."+source.Id,name),2);
        var display = graph.Put(GridOf("*,86",space:10),1,1,2);
        var meter = display.Put(new LevelBar {Height=19});
        var peak = display.Put(Identify(Txt("",12,Palette.Secondary),"studio.check.peak."+source.Id,name),1);
        peak.HorizontalAlignment = HorizontalAlignment.Right;
        var problem = graph.Put(Note("",12),1,1,2);
        problem.IsVisible = false;
        if (inputs.Children.Count!=0) inputs.Children.Add(Rule());
        inputs.Children.Add(graph);
        rows.Add(source.Id,level=>
        {
            state.Text = level.Fault ? "Ошибка" : level.Detail;
            state.Foreground = level.Fault ? Palette.Error : level.Silent ? Palette.Secondary : Palette.Accent;
            AutomationProperties.SetName(state,name+" · "+level.Detail);
            problem.Text = level.Fault ? level.Detail : level.Detail switch
            {
                "Тишина" => "Данные поступают, но звук не слышен.",
                "Нет данных" => source.Kind == RecorderSourceKind.Microphone
                    ? "Проверь подключение микрофона и разрешения Windows."
                    : "Включи звук в приложении и повтори проверку.",
                "Выключен" or "Запись выключена" => "Этот вход не участвует в проверке.",
                _ => ""
            };
            problem.Foreground = level.Fault ? Palette.Error : Palette.Secondary;
            problem.MinHeight=19;
            problem.IsVisible=!string.IsNullOrEmpty(problem.Text);
            display.IsVisible=!problem.IsVisible;
            peak.Text=level.MaximumDb is int db ? $"Пик {db:0;−0;0} дБ" : "";
            AutomationProperties.SetName(peak,name+" · "+peak.Text);
            meter.Update(level.Peak);
        });
    }

    private async Task RunAsync()
    {
        if (closed || active!=null) return;
        using var cancel = new CancellationTokenSource();
        active=cancel;
        double start = AudioClock.Now;
        stop.IsVisible=true;
        again.IsVisible=false;
        timer.Text="12 с";
        var current = host.Profile;
        var profile = current.DeepCopy();
        var selected = profile.Sources.Where(s=>s.Record && !s.Muted).ToArray();
        guidance.Text = selected.Any(s=>s.Kind!=RecorderSourceKind.Microphone)
            ? selected.Any(s=>s.Kind==RecorderSourceKind.Microphone)
                ? "Скажи пару слов и включи звук в приложении. Проверь уровень каждого источника."
                : "Включи звук в нужном приложении. Проверь уровень каждого источника."
            : "Скажи пару слов в микрофон и посмотри на уровень звука.";
        int heard=0;
        try
        {
            inputs.Children.Clear();
            rows.Clear();
            foreach (var source in profile.Sources) AddRow(source);
            await host.CheckSourcesAsync(levels=>
            {
                if (closed || active!=cancel) return;
                timer.Text = Math.Max(0,(int)Math.Ceiling(12 - (AudioClock.Now-start)))+" с";
                heard=0;
                foreach (var level in levels)
                {
                    if (!level.Fault && !level.Silent) heard++;
                    if (rows.TryGetValue(level.Id,out var update)) update(level);
                }
            },cancel.Token);
            if (closed) return;
            timer.Text=heard+" из "+selected.Length;
            guidance.Text=!ReferenceEquals(current,host.Profile) ? "Состав источников изменился. Повтори проверку." :
                selected.Length==0 ? "Включи запись хотя бы для одного источника." :
                profile.Mode==RecorderMode.Conversation && selected.All(s=>s.Kind!=RecorderSourceKind.Microphone)
                    ? "Для разговора включи запись микрофона." :
                profile.Mode==RecorderMode.Conversation && selected.All(s=>s.Kind==RecorderSourceKind.Microphone)
                    ? "Для разговора добавь приложение или звук компьютера." :
                heard==selected.Length ? "На всех включенных дорожках был звук." :
                selected.All(s=>s.Kind==RecorderSourceKind.Microphone)
                    ? "Проверь выбранный микрофон, громкость и разрешения Windows." :
                "Проверь устройства и громкость. Во время паузы приложение может не передавать данные.";
        }
        catch (Exception ex)
        {
            if (!closed) { timer.Text=""; guidance.Text=ex.Message; }
        }
        finally
        {
            active=null;
            if (!closed) { stop.IsVisible=false; again.IsVisible=true; }
        }
    }
}
