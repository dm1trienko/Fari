using System.IO.Pipes;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Fari;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 64;
        using var owner = new Mutex(true,@"Local\Fari.Desktop.Instance",out var first);
        if (!first)
        {
            if (args is ["--background"]) return 0;
            if (args is ["--smoke-test"]) return 73;
            return LaunchBridge.ForwardAsync(args).GetAwaiter().GetResult() ? 0 : 1;
        }
        try
        {
            var builder = AppBuilder.Configure<FariApplication>().UsePlatformDetect().WithInterFont();
            // ANGLE can initialize successfully in Wine, then fail to compile
            // every shader. Keep the accelerated path on normal Windows desktops.
            if (Environment.GetEnvironmentVariable("FARI_SOFTWARE_RENDERING") == "1" ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WINEPREFIX")))
                builder.With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] });
            return builder.StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        finally { owner.ReleaseMutex(); }
    }
}

/// <summary>Accept just a reveal, a recording link or local media paths. The
/// receiver validates these again. No switches, URLs, capture or output paths.</summary>
internal static class DesktopLaunch
{
    internal const int Limit = 128 * 1024;
    internal static string Encode(string[] args)
    {
        if (args.Length == 0) return "show";
        if (args is [var link] && link.Length < 500 && !link.Any(char.IsControl) &&
            RecorderSession.ParseLink(link,out _,out _)) return link;
        if (!ValidFiles(args)) return "invalid";
        var message = "media\0" + string.Join('\0',args);
        return Encoding.UTF8.GetByteCount(message) < Limit ? message : "invalid";
    }

    private static bool ValidFiles(string[] files) => files.Length is > 0 and <= 256 &&
        files.All(f => MediaTools.IsLocalInputPath(f) && MediaTools.Supported(f));

    internal static string[]? Files(string message)
    {
        if (!message.StartsWith("media\0",StringComparison.Ordinal) || message.Length >= Limit) return null;
        var paths = message[6..].Split('\0',257);
        return ValidFiles(paths) ? paths : null;
    }
}

internal sealed class LaunchBridge : IDisposable
{
    private static readonly string Name = "Fari.Launch." + System.Diagnostics.Process.GetCurrentProcess().SessionId;
    private readonly CancellationTokenSource owner = new();
    private readonly Task listener;
    internal LaunchBridge(Action<string?> show) => listener = ListenAsync(show,owner.Token);
    internal static async Task<bool> ForwardAsync(string[] args)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            using var client = new NamedPipeClientStream(".",Name,PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
            string message = DesktopLaunch.Encode(args);
            await client.WriteAsync(Encoding.UTF8.GetBytes(message+"\n"),timeout.Token).ConfigureAwait(false);
            await client.FlushAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
        { return false; }
    }

    private static async Task ListenAsync(Action<string?> show,CancellationToken ct)
    {
        byte[] buffer = new byte[DesktopLaunch.Limit];
        var utf8 = new UTF8Encoding(false,true);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(2000);
                int count = 0;
                while (count < buffer.Length)
                {
                    int n = await server.ReadAsync(buffer.AsMemory(count),deadline.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    count += n;
                    if (buffer[count-1] == (byte)'\n') break;
                }
                if (count < 2 || buffer[count-1] != (byte)'\n') continue;
                var command = utf8.GetString(buffer,0,count-1);
                if (command is "show" or "invalid" || DesktopLaunch.Files(command) != null ||
                    command.Length < 500 && !command.Any(char.IsControl) && RecorderSession.ParseLink(command,out _,out _))
                    Dispatcher.UIThread.Post(() => { if (!ct.IsCancellationRequested) show(command == "show" ? null : command); });
            }
            catch (DecoderFallbackException) { }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { await Task.Delay(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false); }
        }
    }

    public void Dispose()
    {
        owner.Cancel();
        _ = listener.ContinueWith(_ => owner.Dispose(),TaskScheduler.Default);
    }
}

public sealed class FariApplication : Application
{
    // Exercise each view with an isolated, empty profile. Read back only this
    // window's in-memory render target. No desktop capture or image files.
    internal static unsafe bool RendersContent(Window window)
    {
        int width=(int)window.Bounds.Width, height=(int)window.Bounds.Height;
        if (width<300 || height<200 || width>8192 || height>8192) return false;
        using var bitmap=new RenderTargetBitmap(new PixelSize(width,height));
        bitmap.Render(window);
        var pixels=new int[width*height];
        fixed(int* data=pixels)
            bitmap.CopyPixels(new PixelRect(0,0,width,height),(IntPtr)data,pixels.Length*4,width*4);
        int edges=0;
        var colors=new HashSet<int>();
        // Sample below the common top navigation to catch a blank page body.
        for(int i=width*100+1;i<pixels.Length;i+=2)
        {
            int value=pixels[i];
            if (value==pixels[i-1]) continue;
            colors.Add(value);
            if (++edges>250 && colors.Count>=20) return true;
        }
        return false;
    }

    public override void Initialize() => Theme.Initialize(this);
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            bool smoke = args is ["--smoke-test"];
            string? sandbox = smoke ? Directory.CreateTempSubdirectory("Fari-Startup-").FullName : null;
            var host = new SessionHost(sandbox == null ? AppPaths.Current : AppPaths.FromRoot(sandbox),interactive:!smoke);
            int result = smoke ? 1 : 0;
            var main = new MainWindow(host);
            using var icon = AssetLoader.Open(new Uri("avares://Fari/App/Fari.ico"));
            main.Icon = new WindowIcon(icon);
            var menu = new NativeMenu();
            NativeMenuItem Item(string title,Action handler)
            {
                var item = new NativeMenuItem(title);
                item.Click += (_,_) => handler();
                menu.Items.Add(item);
                return item;
            }
            Item("Открыть Fari",main.Reveal);
            menu.Items.Add(new NativeMenuItemSeparator());
            var record = Item("Начать запись",() => host.OnCommand(PlatformCommand.RecordToggle));
            var bookmark = Item("Закладка",host.Mark);
            var pause = Item("Приостановить",() => host.OnCommand(PlatformCommand.Pause));
            var stop = Item("Остановить",() => host.OnCommand(PlatformCommand.Stop));
            menu.Items.Add(new NativeMenuItemSeparator());
            Item("История",() => { main.Reveal(); host.OpenLibrary(); });
            Item("Настройки",() => { main.Reveal(); host.Go(Section.Settings); });
            Item("Выйти из Fari",() => main.RequestExit());
            var tray = new TrayIcon { Icon=main.Icon, ToolTipText="Fari", Menu=menu, IsVisible=true };
            tray.Clicked += (_,_) => main.Reveal();
            TrayIcon.SetIcons(this,new TrayIcons { tray });
            RecordingPhase? previous = null;
            bool? voice = null;
            void UpdateTray()
            {
                var phase = host.Status.Phase;
                if (previous == phase && voice == host.Dictating) return;
                previous = phase;
                voice = host.Dictating;
                var recording = phase is RecordingPhase.Recording or RecordingPhase.Paused;
                record.Header = recording ? "Завершить запись" : "Начать запись";
                record.IsEnabled = !host.Dictating && !host.VirtualMicActive && phase is not (RecordingPhase.Starting or RecordingPhase.Stopping);
                bookmark.IsEnabled = pause.IsEnabled = recording;
                pause.Header = phase == RecordingPhase.Paused ? "Продолжить" : "Приостановить";
                stop.IsEnabled = host.Dictating || phase != RecordingPhase.Idle;
                tray.ToolTipText = host.Dictating ? "Fari · Диктовка" : phase switch
                {
                    RecordingPhase.Buffering => "Fari · Буфер в памяти",
                    RecordingPhase.Monitoring => "Fari · Передача звука",
                    RecordingPhase.Recording => "Fari · Идет запись",
                    RecordingPhase.Paused => "Fari · Пауза",
                    _ => "Fari"
                };
            }
            host.Changed += UpdateTray;
            UpdateTray();
            var bridge = smoke ? null : new LaunchBridge(main.AcceptLaunch);
            main.Exited += () =>
            {
                bridge?.Dispose();
                tray.IsVisible = false;
                tray.Dispose();
                if (sandbox != null)
                {
                    if (!File.Exists(host.Paths.Settings)) result = 1;
                    try { Directory.Delete(sandbox, true); } catch { result = 1; }
                }
                desktop.Shutdown(result);
            };
            desktop.ShutdownRequested += (_,e) =>
            {
                if (!host.Closing) { e.Cancel = true; main.RequestExit(true); }
            };
            // Use explicit shutdown so login startup never flashes a window.
            if (smoke)
            {
                main.ShowActivated = false;
                main.ShowInTaskbar = false;
            }
            if (args is not ["--background"]) main.Show();
            Dispatcher.UIThread.Post(() => host.Guard(async () =>
            {
                try
                {
                    await host.InitializeAsync();
                    main.Ready();
                    if (smoke)
                    {
                        if (!host.LibraryAvailable || !host.AvailableModels.Contains("tiny")) return;
                        foreach (var section in Enum.GetValues<Section>())
                        {
                            host.Go(section);
                            await Dispatcher.UIThread.InvokeAsync(main.UpdateLayout,DispatcherPriority.Background);
                            if (main.Current != section || !main.IsVisible || !RendersContent(main)) return;
                        }
                        result = 0;
                    }
                    else if (args.Length != 0 && args is not ["--background"]) main.AcceptLaunch(DesktopLaunch.Encode(args));
                }
                finally { if (smoke) main.RequestExit(true); }
            }));
        }
        base.OnFrameworkInitializationCompleted();
    }
}
