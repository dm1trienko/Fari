using System.Diagnostics;
using System.Runtime.Versioning;

namespace Fari.DeviceCheck;

/// Private, short-lived renderer launched from this executable only. Commands
/// and acknowledgments go through inherited pipes. No signal is read from stdin.
[SupportedOSPlatform("windows")]
internal sealed class Tone : IAsyncDisposable
{
    internal const string PrivateFlag = "--internal-render";
    private const string Nonce = "FARI_DEVICECHECK_PIPE";
    private readonly Process child;
    internal int Pid => child.Id;

    private Tone(Process child) => this.child = child;

    internal static async Task<Tone> Create(CancellationToken ct, bool idle = false)
    {
        ct.ThrowIfCancellationRequested();
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException();
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Same protocol for the self-contained exe, apphost and 'dotnet ...dll'.
        if (Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
        info.ArgumentList.Add(idle ? "--test-session" : "--test-app");
        info.ArgumentList.Add(PrivateFlag);
        var key = Guid.NewGuid().ToString("N");
        info.Environment[Nonce] = key;
        var process = Process.Start(info) ?? throw new InvalidOperationException();
        var tone = new Tone(process);
        try
        {
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            await tone.Send(key, "READY", ct);
            return tone;
        }
        catch { await tone.DisposeAsync(); throw; }
    }

    private async Task Send(string command, string expected, CancellationToken ct)
    {
        await child.StandardInput.WriteLineAsync(command.AsMemory(), ct);
        await child.StandardInput.FlushAsync(ct);
        var response = await child.StandardOutput.ReadLineAsync(ct);
        if (response == "SKIP") throw new MissingEndpoint();
        if (response != expected) throw new InvalidOperationException();
    }

    internal Task Play(CancellationToken ct) => Send("PLAY", "DONE", ct);

    public async ValueTask DisposeAsync()
    {
        using (child)
        {
            try { child.StandardInput.Close(); } catch (IOException) { }
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException)
            {
                if (!child.HasExited)
                {
                    try { child.Kill(); } catch (InvalidOperationException) { }
                }
            }
        }
    }

    internal static async Task<int> RenderChild(bool idle)
    {
        string? key = Environment.GetEnvironmentVariable(Nonce);
        if (!Guid.TryParseExact(key, "N", out _) || !Console.IsInputRedirected || !Console.IsOutputRedirected)
            return Program.Usage;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        try
        {
            if (await Console.In.ReadLineAsync(ct) != key) return Program.Usage;
            if (idle)
            {
                // Exercise process loopback on a machine without speakers.
                // This child cannot create any playback or microphone stream.
                Console.WriteLine("READY");
                return await Console.In.ReadLineAsync(ct) is null ? Program.Success : Program.Usage;
            }
            await using var output = await WasapiOutput.Start("", _ => limit.Cancel(), ct);
            var samples = new float[Signal.Block * Signal.Blocks];
            // Opening the client does not guarantee that the endpoint has
            // consumed any samples yet. Prime it silently before reporting READY.
            await output.PlayAsync(samples.AsMemory(0, Signal.Rate / 10), ct);
            for (int i = 0; i < Signal.Blocks; i++)
                Signal.Fill(samples.AsSpan(i * Signal.Block, Signal.Block), i);
            Console.WriteLine("READY");
            if (await Console.In.ReadLineAsync(ct) != "PLAY") return Program.Usage;
            await output.PlayAsync(samples, ct);
            // Leave time for the endpoint and loopback buffers to drain too.
            await Task.Delay(250, ct);
            Console.WriteLine("DONE");
            // Keep the process alive until its loopback has been stopped.
            await Console.In.ReadLineAsync(ct);
            return Program.Success;
        }
        catch (Exception ex) when (Program.Unavailable(ex))
        {
            Console.WriteLine("SKIP");
            return Program.Skipped;
        }
        catch { return Program.Failure; }
    }
}
