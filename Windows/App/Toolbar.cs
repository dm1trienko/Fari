using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class MainWindow
{
    private Button? voiceAnchor;
    private Control Toolbar()
    {
        var bar = GridOf("*,Auto,*");
        var navigation = GridOf("*,*,*,*",space:3);
        string[] names = ["Запись","Файлы","История","Настройки"];
        for (int i=0;i<names.Length;i++)
        {
            Section destination = (Section)i;
            bool selected = current == destination;
            bool active = i == 0 && host.Status.Phase != RecordingPhase.Idle;
            var fg = selected ? Palette.Ink : Palette.Secondary;
            var b=ActionButton(names[i],"nav."+i,() => Navigate(destination,null,0),quiet:true);
            b.Width=compact ? 92 : 113;
            b.Height=compact ? 33 : 37;
            b.CornerRadius=new CornerRadius(19);
            b.Background=selected ? Palette.Selection : Brushes.Transparent;
            var parts=Row(7);
            if (!compact || active)
            {
                parts.Children.Add(i switch
                {
                    0 => Icon(Symbol.Record,active ? Palette.Error : fg,16),
                    1 => Ui.Drawing("file",fg,14),
                    2 => Ui.Drawing("clock",fg,15),
                    _ => Icon(Symbol.Sliders,fg,17)
                });
            }
            parts.Children.Add(Txt(names[i],compact ? 12 : 13,fg,selected));
            b.Content=parts;
            ToolTip.SetTip(b,names[i]+"   Ctrl+"+(i+1));
            navigation.Put(b,i);
        }
        var rail=Surface(navigation,4);
        rail.CornerRadius=new CornerRadius(24);
        rail.VerticalAlignment=VerticalAlignment.Center;
        bar.Put(rail,1);
        var voice=voiceAnchor=Ui.Tool("voice.source",host.Dictating ? "Диктую" : "Диктовка",VoiceMenu,Symbol.Mic,true);
        voice.HorizontalAlignment=HorizontalAlignment.Left;
        ToolTip.SetTip(voice,"Источник звука и сочетание клавиш для диктовки");
        bar.Put(voice);
        var model=Ui.Tool("speech.model",SessionHost.ModelName(host.Model),ModelMenu,pill:true);
        model.HorizontalAlignment=HorizontalAlignment.Right;
        ToolTip.SetTip(model,"Модель распознавания речи");
        bar.Put(model,2);
        return bar;
    }

    private void ModelMenu(Button anchor)
    {
        Ui.Menu(anchor,(p,close) =>
        {
            p.Children.Add(Txt("Распознавание на компьютере",12,Palette.Secondary,true));
            foreach (var name in TranscriptModels.Supported)
            {
                var ready = host.AvailableModels.Contains(name);
                p.Children.Add(Ui.Option("speech."+name,SessionHost.ModelName(name),() =>
                {
                    close();
                    if (ready) host.Model=name;
                    else OpenRecognitionSettings();
                },host.Model==name,ready ? null : name=="tiny" ? "Нет файлов" : "Загрузить"));
            }
            if (host.Model == "tiny")
            {
                p.Children.Add(Rule());
                p.Children.Add(Txt("Язык tinyASR",12,Palette.Secondary,true));
                foreach ((string code,string language) in new (string,string)[] {
                    ("auto","Автоматически"), ("ru,en","Русский и английский"), ("ru","Русский"),
                    ("en","Английский"), ("uk","Украинский") })
                    p.Children.Add(Ui.Option("language."+code,language,() =>
                    {
                        close();
                        host.SetLanguage(code);
                    },host.Pref.Language==code));
            }
            p.Children.Add(Rule());
            p.Children.Add(Ui.Option("speech.settings",TranscriptModels.TinyOnly ? "О распознавании" : "Настроить модели",() => { close(); OpenRecognitionSettings(); },icon:Symbol.Sliders));
        },282);
    }

    private void OpenRecognitionSettings()
    {
        Navigate(Section.Settings,null,0);
        settings.OpenRecognition();
    }

    private void VoiceMenu(Button anchor)
    {
        var inputs = host.Pref.DictationInputs;
        var active = inputs.First();
        var apps = inputs.Where(p => p.Kind == RecorderSourceKind.Application).Select(p => p.DeepCopy()).ToList();
        var label = host.Automation.Hotkeys.GetValueOrDefault(PlatformCommand.DictateToggle)?.ToString();
        var flags = host.Devices;
        Ui.Menu(anchor,(p,close) =>
        {
            p.Children.Add(Txt("Диктовка",16,Palette.Ink,true));
            p.Children.Add(Note(label == null ? "Для вставки текста включи сочетание клавиш." :
                (host.Automation.HoldToDictate ? "Удерживай " : "Нажми ") + label + " в поле ввода. Текст появится там же."));
            p.Children.Add(Rule());
            if (host.Dictating)
            {
                p.Children.Add(Ui.Option("voice.finish","Завершить диктовку",() =>
                { close(); host.Guard(() => host.StopVoiceAsync()); },icon:Symbol.Stop));
                return;
            }
            var inputPanel=Stack(2);
            var appPanel=Stack(2);
            var start=ActionButton("Продиктовать в историю","voice.manual",() =>
            {
                close();
                host.Guard(() => host.StartVoiceAsync(false));
            },Symbol.Mic,primary:true);
            start.HorizontalAlignment=HorizontalAlignment.Stretch;
            void Select(RecorderSource input)
            {
                close();
                host.SetVoiceInputs([input]);
            }
            var mics=flags.Inputs;
            inputPanel.Children.Add(Ui.Option("voice.default","Системный микрофон",() => Select(RecorderSource.Mic()),
                active.Kind==RecorderSourceKind.Microphone && active.Uid==null,icon:Symbol.Mic));
            foreach (var mic in mics)
                inputPanel.Children.Add(Ui.Option("voice.mic."+mic.Uid,mic.Name,() => Select(RecorderSource.Mic(mic.Uid,mic.Name)),
                    active.Kind==RecorderSourceKind.Microphone && active.Uid==mic.Uid,icon:Symbol.Mic));
            inputPanel.Children.Add(Ui.Option("voice.system","Звук компьютера",() => Select(RecorderSource.System),
                active.Kind==RecorderSourceKind.System,icon:Symbol.Speaker));

            CheckBox? last = null;
            var choices=flags.Applications.DistinctBy(a=>a.Uid,StringComparer.OrdinalIgnoreCase)
                .Select(a=>(a.Uid,a.Name)).ToList();
            foreach (var app in apps.Where(app=>choices.All(a=>a.Uid!=app.Uid)))
                if (app.Uid != null) choices.Insert(0,(app.Uid,app.Name+" · не запущено"));
            var apply=ActionButton("Выбрать приложения","voice.apply",() =>
            {
                close();
                if (apps.Count>0) host.SetVoiceInputs(apps);
            },quiet:true,tint:Palette.Accent);
            apply.IsEnabled=apps.Count>0;
            if (flags.ProcessLoopback && choices.Count>0)
            {
                appPanel.Children.Add(Rule());
                appPanel.Children.Add(Txt("Отдельные приложения",12,Palette.Secondary,true));
                foreach (var app in choices.OrderBy(a=>a.Name,StringComparer.CurrentCultureIgnoreCase))
                {
                    var check=Identify(new CheckBox
                    {
                        Content=Txt(app.Name), IsChecked=apps.Any(a=>a.Uid==app.Uid), MinHeight=30,
                        HorizontalAlignment=HorizontalAlignment.Stretch
                    },"voice.app."+app.Uid,app.Name);
                    check.IsCheckedChanged += (_,_) =>
                    {
                        apps.RemoveAll(a=>a.Uid==app.Uid);
                        if (check.IsChecked==true) apps.Add(RecorderSource.App(app.Uid,app.Name));
                        apply.IsEnabled=apps.Count>0;
                    };
                    appPanel.Children.Add(check);
                    last=check;
                }
            }
            var list=Scroll(Stack(3,inputPanel,appPanel));
            list.MaxHeight=168;
            p.Children.Add(list);
            if (last!=null) p.Children.Add(apply);
            p.Children.Add(Rule());
            p.Children.Add(start);
            p.Children.Add(Ui.Option("voice.hotkeys","Сочетания клавиш",() => { close(); host.OpenAutomation(); },icon:Symbol.Sliders));
            if (!TranscriptModels.TinyOnly)
                p.Children.Add(Ui.Option("voice.styles","Стиль текста",() => { close(); host.OpenStyles(); },icon:Symbol.Text));
        },328);
        host.Guard(host.RefreshDevicesAsync);
    }
}
