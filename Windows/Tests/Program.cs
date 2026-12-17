using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Fari.Tests;

public sealed class TestApplication : Application
{
    public override void Initialize() => Theme.Initialize(this);
}

public static class Program
{
    private static async Task Test(string name,Func<Task> run)
    {
        var clock=Stopwatch.StartNew();
        Console.WriteLine("RUN  "+name);
        await run();
        Console.WriteLine($"PASS {name} ({clock.Elapsed.TotalSeconds:0.00}s)");
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Console.WriteLine($"Fari {RuntimeInformation.FrameworkDescription} {RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}");
        try
        {
            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FARI_ARCH") is { } target &&
                !string.Equals(target, RuntimeInformation.ProcessArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Expected a {target} test process.");
            if (args is ["--inspect-cable"])
            {
                RecordingTests.CheckCable(new WindowsAudioPlatform()).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--probe-endpoints"])
            {
                RecordingTests.ProbeEndpoints().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--configure-cable"])
            {
                RecordingTests.ConfigureCable().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--compare-cpu"])
            {
                Test("tinyASR CPU variants", RecordingTests.CompareCpu).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--play-cable-speech"])
            {
                RecordingTests.PlayCableSpeech().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--call-cable-input"])
            {
                RecordingTests.CaptureForCall().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--test-cable"])
            {
                Test("WASAPI multitrack recording", RecordingTests.VirtualCable).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--test-models", var portable, var russian, var formant, var dialogue])
            {
                Test("Optional Windows models", () => ModelReleaseTests.Run(portable, russian, formant, dialogue))
                    .GetAwaiter().GetResult();
                return 0;
            }
            if (args.Contains("--test-models")) throw new ArgumentException("Expected portable ZIP and three speech fixtures.");
            if (!args.Contains("--ui") && !args.Contains("--shell"))
            {
                Test("Library & MCP",LibraryTests.Run).GetAwaiter().GetResult();
                Test("Audio",AudioTests.Run).GetAwaiter().GetResult();
                Test("Recorder",RecordingTests.Run).GetAwaiter().GetResult();
                Test("Platform",PlatformTests.Run).GetAwaiter().GetResult();
                Test("Styles",StyleTests.Run).GetAwaiter().GetResult();
                Test("Speech",SpeechTests.Run).GetAwaiter().GetResult();
                Test("Dictation",DictationTests.Run).GetAwaiter().GetResult();
                Test("Media",MediaTests.Run).GetAwaiter().GetResult();
                Test("CLI",CliTests.Run).GetAwaiter().GetResult();
            }
            if (args.Contains("--core")) return 0;
            AppBuilder.Configure<TestApplication>().UseSkia().WithInterFont()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions {UseHeadlessDrawing=false}).SetupWithoutStarting();
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(7));
            Exception? failure=null;
            bool complete=false;
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    if (!args.Contains("--shell"))
                    {
                        await Test("Recording studio",StudioTests.Run);
                        await Test("Files and history",FileTests.Run);
                        await Test("External transcripts",CliTests.RefreshHistory);
                        await Test("Storage",()=>{ StorageTests.Run(); return Task.CompletedTask; });
                        await Test("Automation views",()=>{ PlatformViewTests.Run(); return Task.CompletedTask; });
                        await Test("Settings",()=>{ SettingsTests.Run(); return Task.CompletedTask; });
                    }
                    await Test("Desktop integration",ShellTests.Run);
                    complete=true;
                }
                catch(Exception e) { failure=e; }
                finally { timeout.Cancel(); }
            });
            Dispatcher.UIThread.MainLoop(timeout.Token);
            if (failure!=null) throw new Exception("UI tests failed",failure);
            if (!complete) throw new TimeoutException("Headless desktop tests exceeded seven minutes.");
            return 0;
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            if (OperatingSystem.IsWindows())
            {
                using var process = Process.GetCurrentProcess();
                Console.WriteLine($"test_memory arch={RuntimeInformation.ProcessArchitecture} " +
                    $"peak_working_set_bytes={process.PeakWorkingSet64} peak_paged_bytes={process.PeakPagedMemorySize64}");
            }
        }
    }
}
