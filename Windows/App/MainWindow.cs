using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using static Fari.StudioVisuals;
using Palette = Fari.Theme;

namespace Fari;

internal sealed partial class MainWindow : Window
{
    private readonly SessionHost host;
    private readonly Grid root = GridOf("*","Auto,*");
    private readonly ContentControl header = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ContentControl body = new() { VerticalContentAlignment=VerticalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch };
    private readonly DispatcherTimer toastTimeout = new() { Interval=TimeSpan.FromSeconds(7) };
    private readonly Border toast;
    private readonly TextBlock message = Note("",13);
    private readonly RecorderPage recorder;
    private readonly SettingsPage settings;
    private readonly HistoryPage history;
    private readonly Control files;
    private RecorderOverlay? overlay;
    private LivePanel? dictation, prompt, outsideMessage;
    private string? promptedApp;
    private bool exiting,done,initialized,compact,backgroundHint;
    private readonly Queue<string> pendingLaunches = new();
    private Section current = Section.Record;
    private (RecordingPhase Phase, bool Dictating, bool Small, Section Page, string Model)? state;
    internal event Action? Exited;
    internal Section Current => current;
    internal HistoryPage History => history;

    internal MainWindow(SessionHost session)
    {
        host = session;
        host.Owner = this;
        host.Confirm = ConfirmAsync;
        Title = "Fari";
        MinWidth = 800;
        MinHeight = 570;
        Width = Math.Clamp(host.Pref.WindowWidth,MinWidth,3840);
        Height = Math.Clamp(host.Pref.WindowHeight,MinHeight,2160);
        Background = Palette.Base;
        Foreground = Palette.Ink;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (host.Pref.Maximized) WindowState = WindowState.Maximized;
        recorder = new(host);
        settings = new(host);
        history = new(host);
        files = host.Files.FilesPage();
        root.Put(header);
        root.Put(body,0,1);
        body.Content = recorder;
        var line = GridOf("*,Auto",space:12);
        message.Foreground = Palette.Ink;
        line.Put(message);
        line.Put(IconButton(Symbol.Close,"Закрыть сообщение","notification.close",ClearNotice),1);
        toast = Surface(line,12);
        toast.IsVisible=false;
        toast.BorderBrush = Palette.Border;
        toast.BorderThickness = new Thickness(1);
        toast.BoxShadow = BoxShadows.Parse("0 6 22 0 #20000000");
        toast.Margin = new Thickness(16);
        toast.MaxWidth = 530;
        toast.HorizontalAlignment=HorizontalAlignment.Center;
        toast.VerticalAlignment=VerticalAlignment.Bottom;
        toast.ZIndex=10;
        root.Put(toast,0,1);
        toastTimeout.Tick += (_,_) => ClearNotice();
        Content = root;
        host.Navigate += Navigate;
        host.Notification += Notice;
        host.Changed += Sync;
        host.SettingsChanged += Sync;
        host.VoiceChanged += VoiceChanged;
        host.VoiceMenuRequested += () => { if (voiceAnchor != null) VoiceMenu(voiceAnchor); };
        host.Tick += OnTime;
        host.CleanupRequested += () => host.Guard(async () =>
        {
            if (!host.LibraryAvailable) throw new IOException("Сначала открой библиотеку в настройках.");
            history.Flush();
            await new StorageWindow(host.Library,(ids,restore) => host.MoveToTrash(ids,restore),host.Reveal).ShowDialog(this);
        });
        host.DictationSaved += () =>
        {
            if (IsActive) { Navigate(Section.History,null,0); history.ShowTranscripts(); }
            else Notice("Текст диктовки сохранен в истории.");
        };
        host.CallPrompt += Prompt;
        host.CallDismissed += uid => { if (promptedApp == uid) DismissCall(); };
        SizeChanged += (_,_) => LayoutShell();
        Opened += (_,_) => { LayoutShell(); Sync(); };
        Activated += (_,_) =>
        {
            Sync();
            if (initialized)
            {
                host.Files.RefreshExternalTranscripts();
                host.Guard(host.RefreshDevicesAsync);
            }
        };
        Deactivated += (_,_) => Dispatcher.UIThread.Post(Sync,DispatcherPriority.Background);
        Closing += (_,e) =>
        {
            if (done) return;
            e.Cancel = true;
            if (host.CloseToTray && !exiting && e.CloseReason == WindowCloseReason.WindowClosing)
            {
                RememberBounds();
                try { history.Flush(); } catch(Exception ex) { Notice(ex.Message); return; }
                Hide();
                Sync();
                if (!backgroundHint && !host.Busy)
                {
                    backgroundHint = true;
                    Notice("Fari работает в области уведомлений. Для выхода нажми Ctrl+Q.");
                }
            }
            else RequestExit(e.CloseReason == WindowCloseReason.OSShutdown);
        };
        AddHandler(KeyDownEvent,Shortcuts,Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this,true);
        DragDrop.AddDragOverHandler(this,(_,e) =>
        {
            if (e.Handled || current == Section.Files) return;
            e.DragEffects=e.DataTransfer.TryGetFiles() != null ? DragDropEffects.Copy : DragDropEffects.None;
        });
        DragDrop.AddDropHandler(this,(_,e) =>
        {
            if (e.Handled || current == Section.Files) return;
            var local = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().Select(file => file.TryGetLocalPath())
                .OfType<string>().ToArray();
            if (local is not {Length:>0}) return;
            e.Handled = true;
            OpenMedia(local);
        });
        LayoutShell();
        Sync();
    }

    private void LayoutShell()
    {
        var width = Bounds.Width > 0 ? Bounds.Width : Width;
        var height = Bounds.Height > 0 ? Bounds.Height : Height;
        compact = width < 960;
        double gutter = compact ? 18 : Math.Clamp(Math.Round(width*.029),25,64);
        double top = height < 660 ? 8 : 13;
        header.Margin = new Thickness(gutter,top,gutter,top + 3);
        body.Margin = new Thickness(gutter,0,gutter,compact || height < 670 ? 15 : 24);
        Sync();
    }

    internal void Ready()
    {
        initialized=true;
        while (pendingLaunches.TryDequeue(out var command)) AcceptLaunch(command);
    }

    internal void Reveal()
    {
        if (host.Closing) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState=WindowState.Normal;
        Activate();
        Sync();
    }

    private void OpenMedia(string[] paths)
    {
        Navigate(Section.Files,null,0);
        if (current==Section.Files && !host.Closing) host.Files.Add(paths);
    }

    internal void AcceptLaunch(string? link)
    {
        if (host.Closing) return;
        Reveal();
        if (link == null) return;
        if (!initialized)
        {
            if (pendingLaunches.Count < 32) pendingLaunches.Enqueue(link);
            else Notice("Подожди, пока Fari откроет предыдущие файлы.");
            return;
        }
        if (DesktopLaunch.Files(link) is { } paths) OpenMedia(paths);
        else if (RecorderSession.ParseLink(link,out var id,out double time)) Navigate(Section.History,id,time);
        else Notice("Выбери локальный аудиофайл, видео или ссылку на запись Fari.");
    }

    private void Navigate(Section page,Guid? id,double time)
    {
        if (host.Closing) return;
        if (page!=current || id.HasValue) ClearNotice();
        if (current != page)
        {
            try { history.Flush(); } catch (Exception ex) { Notice(ex.Message); return; }
            host.Player.Pause();
            current=page;
            body.Content=page switch
            {
                Section.Record => recorder,
                Section.History => history,
                Section.Files => files,
                _ => settings
            };
            if (page == Section.Settings) host.Guard(host.UpdateStorageAsync);
            if (page == Section.Record) host.Guard(host.RefreshDevicesAsync);
        }
        if (page == Section.History && id is { } value) history.Open(value,time);
        Sync();
    }

    private void Shortcuts(object? sender,KeyEventArgs e)
    {
        if (e.Handled || host.Closing || OwnedWindows.Any(w => w.IsActive)) return;
        if (e.KeyModifiers == KeyModifiers.Control)
        {
            switch(e.Key)
            {
                case Key.D1: Navigate(Section.Record,null,0); break;
                case Key.D2: Navigate(Section.Files,null,0); break;
                case Key.D3: Navigate(Section.History,null,0); break;
                case Key.D4: case Key.OemComma: Navigate(Section.Settings,null,0); break;
                case Key.F: Navigate(Section.History,null,0); history.Find(); break;
                case Key.O: Navigate(Section.History,null,0); host.Guard(() => history.ImportAsync(false)); break;
                case Key.Q: RequestExit(); break;
                default: return;
            }
            e.Handled=true;
        }
        if (e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Escape && toast.IsVisible) { ClearNotice(); e.Handled = true; return; }
        if (current == Section.History && e.Source is not TextBox && history.HandleKey(e.Key)) e.Handled=true;
    }

    private void OnTime()
    {
        if (host.Closing) return;
        if (current == Section.History) history.Tick();
        if (host.Voice is { } voice)
            dictation?.Update(host.VoiceLabel,voice.Preview,voice.Peak,voice.Elapsed,host.FinishingVoice,host.EditingVoice);
    }

    private void Sync()
    {
        if (done || host.Closing) return;
        var phase = host.Status.Phase;
        var next = (phase,host.Dictating,compact,current,host.Model);
        if (state != next) { state=next; header.Content=Toolbar(); }
        bool active = IsVisible && WindowState != WindowState.Minimized && (IsActive || OwnedWindows.Any(w => w.IsVisible));
        bool show = phase is not (RecordingPhase.Idle or RecordingPhase.Stopping) && (!active || current != Section.Record);
        if (show && overlay == null)
        {
            overlay = new RecorderOverlay(host);
            overlay.RestoreRequested += () => { Reveal(); Navigate(Section.Record,null,0); };
            overlay.Closed += (_,_) => overlay = null;
            overlay.Show();
        }
        else if (!show && overlay != null) { overlay.Close(); overlay=null; }
        if (host.Busy && prompt != null) DismissCall();
    }

    private void VoiceChanged()
    {
        if (host.Voice == null || host.Closing) { dictation?.Close(); dictation=null; return; }
        if (dictation == null)
        {
            dictation = LivePanel.Voice(() => host.Guard(() => host.StopVoiceAsync()),
                () => host.Guard(() => host.StopVoiceAsync(false)),host.UseOriginal,host.Pref,host.ScheduleSave);
            dictation.Show();
        }
        OnTime();
    }
    private void DismissCall()
    {
        prompt?.Close();
        prompt=null;
        promptedApp=null;
    }
    private void Prompt(CallRule rule,AudioApplication app)
    {
        if (host.Busy || host.Closing) return;
        DismissCall();
        promptedApp=app.Uid;
        prompt=LivePanel.Message("Звонок в " + app.Name,"Записать микрофон и звук приложения?","Записать",
            () => { DismissCall(); host.Guard(() => host.StartRuleAsync(rule.Profile,app.Uid,null)); },DismissCall);
        prompt.Show();
    }
    private void Notice(string text)
    {
        if (done || host.Closing) return;
        if (!IsActive && !OwnedWindows.Any(w=>w.IsVisible) && (!IsVisible || WindowState==WindowState.Minimized || host.Dictating))
        {
            outsideMessage?.Close();
            outsideMessage=LivePanel.Message("Fari",text,"Открыть",() =>
            {
                outsideMessage?.Close(); outsideMessage=null; Reveal();
            },() => { outsideMessage?.Close(); outsideMessage=null; },true);
            outsideMessage.Show();
        }
        message.Text=text;
        toast.IsVisible=true;
        toastTimeout.Stop(); toastTimeout.Start();
    }
    private void ClearNotice() { toastTimeout.Stop(); toast.IsVisible=false; }
    private async Task<bool> ConfirmAsync(string title,string details,string accept)
    {
        Reveal();
        return await Ui.Ask(this,title,details,accept) != null;
    }
    private void RememberBounds()
    {
        if (WindowState == WindowState.Normal && Bounds.Width >= MinWidth)
        {
            host.Pref.WindowWidth=Bounds.Width;
            host.Pref.WindowHeight=Bounds.Height;
        }
        host.Pref.Maximized=WindowState == WindowState.Maximized;
        host.ScheduleSave();
    }

    internal async void RequestExit(bool system=false)
    {
        if (exiting || done) return;
        exiting=true;
        try
        {
            if (!system && (host.Busy || host.Files.Busy || host.Processing || host.Downloading) &&
                !await ConfirmAsync("Завершить работу Fari?",
                    "Запись сохранится. Необработанный буфер будет сброшен, фоновые задачи остановятся.", "Завершить"))
                return;
            history.Flush();
            RememberBounds();
            DismissCall();
            overlay?.Close();
            dictation?.Close();
            outsideMessage?.Close();
            toastTimeout.Stop();
            IsEnabled=false;
            await host.DisposeAsync();
        }
        catch (Exception e)
        {
            if (!host.Closing) { Notice(e.Message); return; }
            if (!system)
            {
                IsEnabled=true;
                Reveal();
                if (IsVisible) await Ui.Ask(this,"Не все изменения сохранены",e.Message,"Закрыть");
            }
        }
        finally { exiting=false; }
        done=true;
        Close();
        Exited?.Invoke();
    }
}
