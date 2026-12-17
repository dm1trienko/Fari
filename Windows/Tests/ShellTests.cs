using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Fari.Tests;

internal static class ShellTests
{
    private static void Check(bool ok,string reason)
    {
        if (!ok) throw new InvalidOperationException("Shell test: "+reason);
    }
    private sealed class Meter : IProgress<float>
    {
        internal float Peak;
        public void Report(float sample) { Peak=Math.Max(Peak,sample); }
    }
    private sealed class Devices : IAudioPlatform
    {
        private sealed class Source(Action close):IAsyncDisposable
        {
            public ValueTask DisposeAsync() {close();return ValueTask.CompletedTask;}
        }
        internal readonly Dictionary<Guid,Action<AudioPacket>> Inputs=[];
        internal List<RecorderSource> Opened { get; } = [];
        internal Guid? Unavailable;
        public Action<string>? Failure;
        public Task<AudioDevices> DevicesAsync(CancellationToken ct=default)=>Task.FromResult(new AudioDevices(
            [new("mic","Микрофон ноутбука",true),new("usb","USB-микрофон")],
            [new("default","Наушники",true),new("cable","Виртуальный кабель",false,true)],
            [new("calls","Звонки",51,true,true),new("music","Музыка",37,false,true)],true));
        public Task<IAsyncDisposable> StartInputAsync(RecorderSource input,Action<AudioPacket> receive,Action<string> failed,CancellationToken ct=default)
        {
            Opened.Add(input);
            if (input.Id==Unavailable) throw new IOException("Нет доступа к микрофону");
            Failure=failed;
            Inputs[input.Id]=receive;
            return Task.FromResult<IAsyncDisposable>(new Source(()=>Inputs.Remove(input.Id)));
        }
        public Task<IAudioOutput> StartOutputAsync(string uid,Action<string> failed,CancellationToken ct=default)=>throw new NotSupportedException();
        public void Send(double duration)
        {
            var now=AudioClock.Now;
            foreach(var input in Inputs.Values)
                input(new(now,Enumerable.Range(0,(int)(duration*48000)).Select(i=>.22f*(float)Math.Sin(i*.029)).ToArray()));
        }
    }

    private static void Flush(Window window)
    {
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
    }
    private static void Shot(Window window,string name)
    {
        Flush(window);
        var directory=Environment.GetEnvironmentVariable("FARI_SNAPSHOTS");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        using var rendered=window.CaptureRenderedFrame()??throw new InvalidOperationException("No Skia frame.");
        rendered.Save(Path.Combine(directory,name+".png"));
    }
    private static T Find<T>(Window w,string id) where T:Control
    {
        Flush(w);
        var control=w.GetVisualDescendants().OfType<T>().FirstOrDefault(c=>c.IsEffectivelyVisible && AutomationProperties.GetAutomationId(c)==id);
        if (control==null) throw new InvalidOperationException("Missing visible control: "+id);
        return control;
    }
    private static void Click(Window window,string id)
    {
        var c=Find<Button>(window,id);
        var point=c.TranslatePoint(new Point(c.Bounds.Width/2,c.Bounds.Height/2),window);
        Check(c.IsEffectivelyEnabled && point.HasValue && c.Bounds.Width>0 && c.Bounds.Height>0,"Button disabled or empty: "+id);
        window.MouseMove(point!.Value,RawInputModifiers.None);
        window.MouseDown(point.Value,MouseButton.Left,RawInputModifiers.None);
        window.MouseUp(point.Value,MouseButton.Left,RawInputModifiers.None);
        Flush(window);
    }

    private static void Drag(Window window,string from,string to)
    {
        Point PointFor(string name)
        {
            var c=Find<Button>(window,name);
            return c.TranslatePoint(new Point(c.Bounds.Width/2,c.Bounds.Height/2),window)!.Value;
        }
        var a=PointFor(from);
        var b=PointFor(to);
        window.MouseMove(a,RawInputModifiers.None);
        window.MouseDown(a,MouseButton.Left,RawInputModifiers.None);
        window.MouseMove(new Point(a.X-11,a.Y),RawInputModifiers.LeftMouseButton);
        window.MouseMove(b,RawInputModifiers.LeftMouseButton);
        window.MouseUp(b,MouseButton.Left,RawInputModifiers.None);
        Flush(window);
    }

    private static void CheckBounds(Window w)
    {
        Check(FariApplication.RendersContent(w),"Blank render target");
        var threshold=new Rect(-2,-2,w.Bounds.Width+4,w.Bounds.Height+4);
        foreach (var visual in w.GetVisualDescendants().OfType<Button>().Where(c=>c.IsEffectivelyVisible && c.Bounds.Width>0))
        {
            if (visual.GetVisualAncestors().Any(a=>a is ScrollViewer)) continue;
            var point=visual.TranslatePoint(new Point(visual.Bounds.Width/2,visual.Bounds.Height/2),w);
            if (!point.HasValue) continue;
            Check(threshold.Contains(point.Value),$"Outside {w.Bounds}: {AutomationProperties.GetAutomationId(visual)} ({point.Value})");
        }
    }

    private static RecorderSession Seed(RecordingLibrary lib)
    {
        string[] labels=["Учеба","Проекты","Идеи","Встречи"];
        var folders=labels.Select(name=>new RecorderFolder { Name=name }).ToArray();
        folders[3].ParentId=folders[1].Id;
        foreach (var folder in folders) lib.SetFolder(folder);
        var names=new [] {"Подготовка к встрече в пятницу","Звонки","План занятия","Лекция по математике",
            "Черновик выступления","Рабочая встреча","Заметка о музыке"};
        RecorderSession? first=null;
        for(int i=0;i<names.Length;i++)
        {
            var r=new RecorderSession
            {
                Title=names[i],Date=DateTimeOffset.Now.AddMinutes(-14-21*i).AddDays(-(i/2)), Duration=34,
                FolderId=i==0?folders[3].Id:i%3==0?null:folders[i%3].Id,
                Pinned=i==0 || i==5, Mode=i%2==0?RecorderMode.Conversation:RecorderMode.Voice, Quality=RecorderQuality.Wav
            };
            var tracks=new[] {RecorderSource.Mic("mic","Микрофон ноутбука"),RecorderSource.App("calls","Звонки")};
            int n=i%2==0?2:1;
            for (int j=0;j<n;j++)
                r.Tracks.Add(new RecorderTrack { Source=tracks[j],File=tracks[j].Filename,Duration=34 });
            string dir=lib.Create(r);
            for (int j=0;j<n;j++)
            {
                var t=r.Tracks[j];
                var path=Path.Combine(dir,t.File);
                using (var wav=new RecordingWav(path))
                {
                    var pcm=new short[48000*34];
                    for(int k=0;k<pcm.Length;k++)
                    {
                        var sec=k/48000d;
                        double envelope=Math.Max(.004,Math.Sin(sec*1.1+j*Math.PI))*(.12+Math.Abs(Math.Sin(sec*4))*.45);
                        pcm[k]=(short)(envelope*Math.Sin(k*(.033+i*.015))*32000);
                    }
                    wav.Write(pcm,0);
                    t.Waveform=Enumerable.Range(0,800).Select(k=>Math.Abs(pcm[k*pcm.Length/800]/32768f)).ToArray();
                }
                t.Bytes=new FileInfo(path).Length;
            }
            if (i==0)
            {
                r.Bookmarks=[new(){Title="План",Time=4.2},new(){Title="Материалы",Time=18.4}];
                r.Notes="Собрать материалы перед встречей.";
                string[] lines=["Давай проверим, все ли готово к встрече в пятницу.","Я подготовил несколько вопросов.",
                    "Начнем с программы и оставим время на обсуждение.","Хорошо. Я тогда пришлю свои заметки и список тем заранее.",
                    "Нам еще нужно проверить микрофон и проектор. В прошлый раз на это ушло минут десять.",
                    "Давай придем немного раньше и настроим все до начала."];
                r.Phrases=lines.Select((line,k)=>new RecorderPhrase {SourceId=tracks[k%2].Id,
                    Start=k*5,End=k*5+4,Text=line}).ToList();
                first=r;
            }
            if (i==1) r.Model="giga"; // completed an attempt without finding speech
            r.Finished=true;
            lib.Save(r);lib.Release(r.Id);
        }
        return first!;
    }

    internal static async Task Run()
    {
        string root=Directory.CreateTempSubdirectory("Fari-Desktop-").FullName;
        try
        {
            await CheckDamagedPreferences(root);
            if (TranscriptModels.TinyOnly) await CheckSharedPreferences(root);
            var paths=AppPaths.FromRoot(root);
            var devices=new Devices();
            var host=new SessionHost(paths,devices,Environment.GetEnvironmentVariable("FARI_SPEECH_DIR"),false);
            var main=new MainWindow(host) { Width=1280,Height=820,SystemDecorations=SystemDecorations.None };
            main.Show();
            host.ThemeMode=AppThemeMode.Dark;
            await host.InitializeAsync();
            CheckFileLaunches(root,host,main);
            Check(host.LibraryAvailable,"Library missing");
            await TestInput(host,devices);
            await CheckSources(host,main,devices);
            CheckFloatingPanel(host.Pref);
            Check(Theme.Dark && main.ActualThemeVariant==Avalonia.Styling.ThemeVariant.Dark,"Dark appearance was lost");
            var example=await Task.Run(()=>Seed(host.Library));
            host.ReloadCatalog();
            host.UseMode(RecorderMode.Conversation);
            Shot(main,"record");
            CheckBounds(main);
            Click(main,"nav.2");
            Check(main.Current==Section.History,"Navigation");
            main.AcceptLaunch(example.Link(8.5));
            Shot(main,"history");
            CheckBounds(main);
            Check(main.History.Selection==example.Id && Math.Abs(host.Player.Position-8.5)<.001,"Deep link");
            var destination=host.Folders.First(f=>f.Path=="Учеба").Id;
            var alternate=host.Library.Sessions.First(r=>r.Title=="Звонки");
            Drag(main,"recording."+alternate.Id,"folder."+destination);
            Check(host.Library.Session(alternate.Id)?.FolderId==destination,"Folder drag did not move the recording");
            Drag(main,"recording."+alternate.Id,"history.group.Pinned");
            Check(host.Library.Session(alternate.Id)?.Pinned==true,"Drag to pins");
            Click(main,"folder."+destination);
            Click(main,"history.new");
            Check(main.Current==Section.Record && host.Profile.FolderId==destination,"New recording forgot current folder");
            host.SetProfile(host.Profile.DeepCopy() with { FolderId=null });
            Click(main,"nav.2");
            Click(main,"history.group.All");
            Find<TextBox>(main,"history.query").Text="проверить микрофон";
            await Task.Delay(320);
            Flush(main);
            Click(main,"recording."+example.Id);
            Check(host.Player.Position==20,"Search did not jump to the matching phrase");
            Shot(main,"history-search");
            main.AcceptLaunch(example.Link(8.5));
            Click(main,"player.mark");
            Check(host.Library.Session(example.Id)!.Bookmarks.Count==3,"Bookmark not persisted");
            Click(main,"detail.Notes");
            var editor=Find<TextBox>(main,"notes.editor");
            editor.Text="Последнее слово без задержки";
            main.AcceptLaunch(example.Link(11));
            Check(host.Library.Session(example.Id)?.Notes=="Последнее слово без задержки","Last characters lost on navigation");
            Click(main,"detail.Text");
            main.Width=2080;main.Height=1274;
            Shot(main,"history-wide");
            CheckBounds(main);
            main.Width=800;main.Height=570;
            main.AcceptLaunch(example.Link(7.5));
            Shot(main,"history-compact");
            CheckBounds(main);
            main.AcceptLaunch(alternate.Link(0));
            Shot(main,"history-retry");
            CheckBounds(main);
            Check(Find<Button>(main,"recognize.open").IsEffectivelyEnabled &&
                main.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.IsEffectivelyVisible && t.Text=="Речь не распознана"),
                "A silent transcript looked like an unprocessed recording");
            CheckRecognitionMenus(main);
            string originalModel=host.Model;
            var picker=HistoryPage.RecordingModelPicker(["tiny","giga","gigaMultilingual"],"giga");
            Check(picker.SelectedIndex==1 && picker.SelectedItem as string=="GigaAM v4","Wrong initial retry model");
            picker.SelectedIndex=0;
            Check(picker.SelectedItem as string=="tinyASR" && host.Model==originalModel,"Retry changed the default model");
            main.AcceptLaunch(example.Link(7.5));
            Click(main,"detail.back");
            Shot(main,"history-list-compact");
            main.Width=1120;main.Height=735;
            main.AcceptLaunch(example.Link(3));
            host.ThemeMode=AppThemeMode.Light;
            Check(!Theme.Dark && main.ActualThemeVariant==Avalonia.Styling.ThemeVariant.Light,"Light appearance not applied");
            Shot(main,"history-light");
            CheckBounds(main);
            Click(main,"nav.1");
            Shot(main,"files");
            Click(main,"nav.3");
            Shot(main,"settings");
            Click(main,"nav.0");
            Shot(main,"record-light");
            await Controls(host,main,devices,example);
            host.Pref.CloseToTray=false;
            var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            main.Exited+=()=>closed.TrySetResult();
            main.RequestExit(true);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var stored=new PreferencesStore(paths).Read();
            Check(stored.Mode==RecorderMode.Conversation && stored.LibraryPath!=null && stored.Automation.Hotkeys.Count!=0 &&
                stored.DictationStorage==DictationStorage.TextOnly && Math.Abs(stored.DictationGain-1.42)<.001,
                "Incomplete preferences after shutdown");
            using (var reopened=new RecordingLibrary(stored.LibraryPath!))
            {
                reopened.LoadReadOnly();
                Check(reopened.Session(example.Id)?.Notes=="Заметка при выходе","Last note was lost on immediate exit");
            }
            Check(HistoryPage.TryTime("1:12:34,125",out var time) && Math.Abs(time-4354.125)<.00001 &&
                !HistoryPage.TryTime("2:60",out _) && !HistoryPage.TryTime("-1",out _),"Clip parser");
        }
        finally { Directory.Delete(root,true); }
    }

    private static void CheckFileLaunches(string root,SessionHost host,MainWindow main)
    {
        var files=new[] {Path.Combine(root,"Голос 1.wav"), Path.Combine(root,"Room #2.wav"),Path.Combine(root,"Материалы.wav")};
        foreach (var file in files)
        {
            using var wav = new RecordingWav(file);
            wav.Write(new short[480],0);
        }
        var first=DesktopLaunch.Encode(files[..2]);
        Check(DesktopLaunch.Files(first)?.SequenceEqual(files[..2])==true,"Multiple file arguments");
        foreach (var invalid in new[] {"--background","..\\voice.wav","https://example.invalid/x.wav","fari://x.wav",
            @"\\server\share\x.wav","//server/share/test.wav",files[0]+"\0more.wav",files[0]+"\nmore.wav",files[0]+".exe"})
            Check(DesktopLaunch.Encode([files[0],invalid])=="invalid","Invalid launch argument "+invalid);
        if (OperatingSystem.IsWindows())
            foreach (var invalid in new[] { @"\\?\C:\audio.wav", @"\/server\X.wav", @"C:\file:other.wav" })
                Check(!MediaTools.IsLocalInputPath(invalid),"Device or remote path accepted");
        Check(DesktopLaunch.Files("media\0"+files[0]+"\0--record")==null,"Unsafe pipe request");
        host.Files.SetPaused(true);
        main.AcceptLaunch(first);
        main.AcceptLaunch(DesktopLaunch.Encode(files[2..]));
        Check(host.Files.Entries.Count==0,"Files opened before startup");
        main.Ready();
        Check(main.Current==Section.Files && host.Files.Entries.Select(row=>row.Source).SequenceEqual(files),
            "File launch lost a queued item");
        foreach(var row in host.Files.Entries.ToArray()) { host.Files.Cancel(row.Id); host.Files.Delete(row.Id); }
        Check(host.Files.Entries.Count==0 && files.All(File.Exists),"File queue touched source media");
        host.Files.SetPaused(false);
        host.Go(Section.Record);
    }

    private static void CheckRecognitionMenus(Window window)
    {
        Control[] Menu(string id)
        {
            var anchor=Find<Button>(window,id);
            Click(window,id);
            if (FlyoutBase.GetAttachedFlyout(anchor) is not Flyout { IsOpen:true, Content:Control body } flyout)
                throw new InvalidOperationException("Menu not open: "+id);
            var contents=body.GetVisualDescendants().OfType<Control>().ToArray();
            flyout.Hide();
            Flush(window);
            return contents;
        }
        bool optional=!TranscriptModels.TinyOnly;
        var models=Menu("speech.model").Select(c=>AutomationProperties.GetAutomationId(c)).ToHashSet();
        Check(models.Contains("speech.tiny") && models.Contains("language.auto") &&
            models.Contains("speech.giga")==optional && models.Contains("speech.gigaMultilingual")==optional,
            "Wrong models or languages in toolbar");
        var voice=Menu("voice.source").Select(c=>AutomationProperties.GetAutomationId(c)).ToHashSet();
        Check(voice.Contains("voice.manual") && voice.Contains("voice.styles")==optional,"Dictation menu did not match architecture");
        var retry=Menu("recognize.open");
        Check(retry.Any(c=>AutomationProperties.GetAutomationId(c)=="recognize.start") &&
            retry.OfType<CheckBox>().Any(c=>c.Content as string=="Различать голоса")==optional,
            "Wrong speaker options in recording history");
    }

    private static async Task CheckSharedPreferences(string root)
    {
        var isolated=AppPaths.FromRoot(Path.Combine(root,"shared-settings"));
        var store=new PreferencesStore(isolated);
        var style=new StyleProfile { Style=TranscriptStyle.Personal, Rules="Сохранить текст" };
        store.Save(new Preferences { Model="gigaMultilingual", AutoSpeakers=true, Style=style });
        await using (var headless=new SessionHost(isolated,new Devices(),interactive:false))
        {
            await headless.InitializeAsync();
            Check(headless.Model=="tiny" && headless.AvailableModels.All(m=>m=="tiny") && !headless.AutoSpeakers &&
                !headless.SpeakersInstalled && headless.Files.RecognizeSpeakers==null && headless.Files.EditText==null,
                "x86 offered x64 services");
            headless.Model="tiny";
            headless.SetLanguage("en");
        }
        var original=store.Read();
        Check(original.Model=="gigaMultilingual" && original.AutoSpeakers && original.Style==style && original.Language=="en",
            "x86 overwrote x64 settings");
        var pending=new RecorderPreparation { Model="giga", Speakers=true, SmartName=true, Convert=true };
        var retry=SessionHost.ResumePlan(pending);
        Check(retry is { Model:"tiny", Speakers:false, SmartName:true, Convert:true } && pending.Model=="giga" &&
            pending.Speakers && SessionHost.ResumePlan(pending with { Model=null }).Model==null,
            "x86 changed pending metadata on read or started an unrequested transcription");
    }

    private static async Task CheckDamagedPreferences(string root)
    {
        var isolated=AppPaths.FromRoot(Path.Combine(root,"bad-settings"));
        Directory.CreateDirectory(isolated.Data);
        File.WriteAllText(isolated.Settings,"{bad");
        await using var headless=new SessionHost(isolated,new Devices(),interactive:false);
        await headless.InitializeAsync();
        Check(!headless.LibraryAvailable && File.ReadAllText(isolated.Settings)=="{bad",
            "Invalid preferences overwritten without a user decision");
    }

    private static void CheckFloatingPanel(Preferences settings)
    {
        int stop=0,skip=0,original=0;
        var panel=LivePanel.Voice(()=>stop++,()=>skip++,()=>original++,settings,()=>{});
        try
        {
            panel.Show();
            for(int i=0;i<32;i++)
                panel.Update("Встроенный микрофон","После встречи сохраним разговор в отдельную папку.",
                    .28f+.24f*(float)Math.Sin(i),8.7,false,false);
            Shot(panel,"dictation");
            Click(panel,"voice.stop");
            panel.Update("Редактирование…","После встречи сохраним разговор в отдельную папку.",0,8.7,true,true);
            Click(panel,"voice.original");
            Click(panel,"voice.skip");
            Check((stop,skip,original)==(1,1,1) && !panel.ShowActivated && !panel.ShowInTaskbar,"Floating dictation controls");
        }
        finally { panel.Close(); }
    }

    private static async Task TestInput(SessionHost host, Devices devices)
    {
        host.DictationStorage = DictationStorage.Always;
        Check(host.Files.KeepAudio,"Missing retain flag");
        host.DictationStorage = DictationStorage.TextOnly;
        Check(!host.Files.KeepAudio && host.DictationSourceName=="Микрофон ноутбука","Storage setting or default input");
        host.DictationGain = 10;
        Check(host.DictationGain == 2,"Gain range");
        using var owner = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var level = new Meter();
        var task = host.CheckDictationInputAsync(level,owner.Token);
        Check(host.Busy && !host.Dictating && devices.Inputs.Count==1,"Input test not independent");
        bool blocked=false;
        try { await host.StartAsync(); } catch(InvalidOperationException) { blocked=true; }
        Check(blocked,"Recorder admitted during level check");
        host.DictationGain = 1.42;
        devices.Send(.08);
        for(int i=0;i<100 && level.Peak==0;i++) await Task.Delay(20);
        Check(Math.Abs(level.Peak-.22*1.42)<.01,"Gain not applied live");
        owner.Cancel();
        try { await task; } catch(OperationCanceledException) { }
        Check(!host.Busy && devices.Inputs.Count==0 && host.Library.Sessions.Count==0,"Input test wrote a recording or left an open input");
        var failed = host.CheckDictationInputAsync(new Meter(),CancellationToken.None);
        devices.Failure!("Микрофон отключен");
        bool handled=false;
        try { await failed.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (IOException e) { handled=e.Message=="Микрофон отключен"; }
        Check(handled && !host.Busy && devices.Inputs.Count==0,"Lost input during level check");
    }

    private static async Task CheckSources(SessionHost host,MainWindow main,Devices devices)
    {
        host.UseMode(RecorderMode.Conversation);
        var saved=host.Profile.DeepCopy();
        var microphone = RecorderSource.Mic("usb","Студийный микрофон") with { OutputUids=["default"] };
        var application = RecorderSource.App("calls","Звонки");
        var settings = saved with { Sources=[microphone,application], FallbackMic=true };
        host.SetProfile(settings);
        devices.Opened.Clear();
        Click(main,"fari.record.check");
        var window=main.OwnedWindows.OfType<SourceCheckWindow>().Single();
        string State(RecorderSource input) => Find<TextBlock>(window,"studio.check.state."+input.Id).Text!;
        string Peak(RecorderSource input) => Find<TextBlock>(window,"studio.check.peak."+input.Id).Text!;
        async Task Until(Func<bool> done)
        {
            for (int i=0;i<200 && !done();i++) await Task.Delay(20);
            Check(done(),"Input diagnostic state timeout");
        }
        Check(host.Busy && !host.Dictating && devices.Inputs.Count==2 && !host.CanPlay(),"Unexpected capture during test");
        Check(devices.Opened.Count==2 && devices.Opened.All(s=>s.OutputUids.Count==0 && !s.Transcribe),
            "Audio output or transcription enabled in diagnostic");
        for(int i=0;i<12;i++)
        {
            devices.Inputs[microphone.Id](new(AudioClock.Now,[.008f*i,.4f/(i+1),float.NaN]));
            devices.Inputs[application.Id](new(AudioClock.Now,[0f]));
            await Task.Delay(70);
        }
        await Until(()=> State(application)=="Тишина");
        Check(State(microphone) is "Есть сигнал" or "Сигнал был","Live microphone peak missing");
        Check(Peak(microphone)=="Пик −8 дБ","Raw microphone maximum incorrect");
        Shot(window,"source-check");
        Click(window,"studio.check.stop");
        await Until(()=>!host.Busy);
        Check(devices.Inputs.Count==0 && State(microphone)=="Сигнал получен" && State(application)=="Тишина",
            "A pause erased the microphone result or became a false positive");
        Check(Peak(microphone)=="Пик −8 дБ","Stopped check forgot the highest level");
        Shot(window,"source-check-result");
        devices.Unavailable=microphone.Id;
        devices.Opened.Clear();
        Click(window,"studio.check.again");
        await Until(()=>State(microphone)=="Ошибка");
        Check(devices.Opened.Count==2 && devices.Inputs.Count==1 && devices.Inputs.ContainsKey(application.Id),
            "Failed mic suppressed second track or used fallback");
        devices.Send(.02);
        await Until(()=>State(application) is "Есть сигнал" or "Сигнал был");
        Check(Peak(application)=="Пик −13 дБ","Retry did not measure the remaining input independently");
        Shot(window,"source-check-denied");
        Click(window,"studio.check.close");
        await Until(()=>!host.Busy);
        Check(devices.Inputs.Count==0 && host.Profile.Sources[0].OutputUids.SequenceEqual(["default"]),"Leaked test route");
        devices.Opened.Clear();
        devices.Unavailable=null;
        var system=RecorderSource.System;
        host.SetProfile(saved with { Sources=[microphone with {Record=false},application with {Muted=true},system] });
        IReadOnlyList<SourceLevel> final=[];
        await host.CheckSourcesAsync(levels=>final=levels,CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(18));
        Check(!host.Busy && devices.Inputs.Count==0 && devices.Opened.Single().ExcludeIds.SequenceEqual(["calls"]),
            "Timed check ignored muted inputs, app exclusion, or deadline");
        Check(final.Select(s=>s.Detail).SequenceEqual(["Запись выключена","Выключен","Нет данных"]),
            "No data was counted as silence");
        Check(host.Library.Sessions.Count==0 && host.Files.Entries.Count==0 && host.Status.Phase==RecordingPhase.Idle,
            "Checking sources created files or started the recorder");
        host.SetProfile(saved);
        Console.WriteLine("PASS input checks, silence, missing data, refused microphone, no fallback, modal close, timeout and app exclusion.");
    }

    private static async Task Controls(SessionHost host,MainWindow main,Devices devices,RecorderSession example)
    {
        var profile=host.Profile.DeepCopy();
        profile.Quality=RecorderQuality.Wav;
        profile.AutoTranscribe=false;
        host.SetProfile(profile);
        host.SavePreset("Разговор в студии");
        await host.StartAsync();
        Check(host.Status.Phase==RecordingPhase.Recording && devices.Inputs.Count==2,"Conversation admission");
        devices.Send(.25);
        await Task.Delay(130);
        await host.PauseAsync();host.Mark();
        Check(host.Status.Phase==RecordingPhase.Paused && host.Status.Bookmarks.Count==1,"Mark while paused");
        await host.PauseAsync();
        devices.Send(.1);
        await Task.Delay(180);
        Shot(main,"live");
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Check(host.Status.Phase==RecordingPhase.Idle && devices.Inputs.Count==0,"Capture did not close");
        Console.WriteLine("PASS two-source stop, paused bookmark and device release.");
        var preparing=host.Library.Sessions.First(r=>r.Bookmarks.Any(b=>b.Title=="Закладка 1"));
        if (host.Job(preparing.Id) is { } job) await job.Work.WaitAsync(TimeSpan.FromSeconds(20));
        Check(!host.Processing && host.Library.Sessions.Count==8,"Finalized session not catalogued");
        var saved=host.Library.Sessions.First(r=>r.Bookmarks.Any(b=>b.Title=="Закладка 1"));
        Check(Ui.RecordingTitle(saved)=="Разговор" && Ui.RecordingTitle(saved with {ManuallyNamed=true})==saved.Title,"Generated title date handling");
        Check(saved.Tracks.Count==2 && saved.Duration>0,"Not all tracks saved");
        Check(saved.Pending==null && saved.Tracks.All(t=>t.Sha256!=null),"Preparation did not finish");
        Console.WriteLine("PASS native WAV immediately playable, both tracks hashed and catalogued.");
        host.Go(Section.History,saved.Id,0);
        Shot(main,"history-audio");
        host.MoveToTrash([saved.Id]); Check(!host.Library.Sessions.Any(s=>s.Id==saved.Id),"Trash");
        host.MoveToTrash([saved.Id],true); Check(host.Library.Sessions.Any(s=>s.Id==saved.Id),"Restore");
        main.AcceptLaunch(example.Link(2.5));
        Click(main,"detail.Notes");
        Find<TextBox>(main,"notes.editor").Text="Заметка при выходе";
    }
}
