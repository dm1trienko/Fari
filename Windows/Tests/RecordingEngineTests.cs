using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static Fari.RecordingClock;

namespace Fari.Tests;

public static partial class RecordingTests
{
    private sealed class Clock
    {
        private long current = 100L * Rate;
        internal double Time => Seconds(Interlocked.Read(ref current));
        internal void Advance(long frames) => Interlocked.Add(ref current, frames);
    }

    private sealed class Input(RecorderSource source, Action<AudioPacket> receive, Action<string> fail) : IAsyncDisposable
    {
        public RecorderSource Source { get; } = source;
        public bool Closed { get; private set; }
        public void Send(double at, float value, int length = 960) =>
            receive(new(at, Enumerable.Repeat(value, length).ToArray()));
        public void Fail(string message) => fail(message);
        public ValueTask DisposeAsync() { Closed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Output(Action<string> fail) : IAudioOutput
    {
        public readonly ConcurrentQueue<float[]> Blocks = new();
        public bool Closed { get; private set; }
        public void Write(ReadOnlySpan<float> samples) => Blocks.Enqueue(samples.ToArray());
        public void Fail(string message) => fail(message);
        public ValueTask DisposeAsync() { Closed = true; return ValueTask.CompletedTask; }
    }

    private sealed class Hardware : IAudioPlatform
    {
        public readonly Dictionary<Guid, Input> Inputs = [];
        public readonly Dictionary<string, Output> Outputs = [];
        public readonly Dictionary<string, string> Errors = [];
        public readonly List<string> Attempts = [];
        public bool ProcessLoopback = true;
        public int Enumerations;
        public Func<AudioDevices, AudioDevices>? Catalog;
        public Task<AudioDevices> DevicesAsync(CancellationToken ct = default)
        {
            Enumerations++;
            var devices = new AudioDevices(
                [new("default", "Internal", IsDefault: true), new("usb", "USB"),
                 new("in", "CABLE Output", IsVirtual: true)],
                [new("speakers", "Speakers", IsDefault: true), new("cable", "CABLE Input", IsVirtual: true)],
                [new("call", "Call", 123), new("music", "Player", 124)], ProcessLoopback);
            return Task.FromResult(Catalog?.Invoke(devices) ?? devices);
        }

        public Task<IAsyncDisposable> StartInputAsync(RecorderSource source, Action<AudioPacket> receive,
            Action<string> failed, CancellationToken ct = default)
        {
            string key = source.Uid ?? source.Kind.ToString();
            Attempts.Add(key);
            if (Errors.TryGetValue(key, out string? message)) throw new IOException(message);
            if (Inputs.TryGetValue(source.Id, out var old)) Check(old.Closed, "old stream released before replacement");
            var input = new Input(source, receive, failed);
            Inputs[source.Id] = input;
            return Task.FromResult<IAsyncDisposable>(input);
        }

        public Task<IAudioOutput> StartOutputAsync(string uid, Action<string> failed, CancellationToken ct = default)
        {
            var output = new Output(failed);
            Outputs[uid] = output;
            return Task.FromResult<IAudioOutput>(output);
        }
    }

    private static short[] Samples(RecordingLibrary library, RecorderSession session, Guid id)
    {
        var track = session.Tracks.Single(t => t.Id == id);
        byte[] file = File.ReadAllBytes(Path.Combine(library.DirectoryFor(session.Id), track.File));
        Check(file.Length == track.Bytes && file.AsSpan(0, 80).SequenceEqual(RecordingWav.Header((file.Length - 80) / 2)),
            "track metadata and PCM16 length");
        return MemoryMarshal.Cast<byte, short>(file.AsSpan(80)).ToArray();
    }

    private static async Task LiveSession(string root)
    {
        var hardware = new Hardware();
        var clock = new Clock();
        using var store = new RecordingLibrary(root);
        await using var engine = new RecordingEngine(hardware, store, () => clock.Time, false);
        var mic = RecorderSource.Mic("usb") with { OutputUids = ["speakers", "cable", "speakers"], Gain = .5 };
        var app = RecorderSource.App("call", "Call") with { OutputUids = ["speakers"] };
        var profile = new RecorderProfile
        {
            Mode = RecorderMode.Conversation, Sources = [mic, app], Quality = RecorderQuality.Speech
        };
        await engine.StartAsync(profile);
        Check(engine.Status.Phase == RecordingPhase.Recording && store.Sessions.Count == 0,
            "unfinished recording remains private");
        var first = hardware.Inputs[mic.Id];
        for (int i = 1; i <= 20; i++)
        {
            mic.Gain = i / 40.0;
            await engine.ApplyAsync(profile);
        }
        Check(hardware.Enumerations == 1 && !first.Closed, "fader edits do not re-scan or reopen devices");
        first.Send(clock.Time, .25f);
        hardware.Inputs[app.Id].Send(clock.Time, .5f);
        clock.Advance(3840);
        await engine.TickAsync();
        Check(hardware.Outputs["speakers"].Blocks.Any(block => block.All(x => x == .625f)) &&
              hardware.Outputs["cable"].Blocks.Any(block => block.All(x => x == .125f)),
            "separate mixes with one application of source gain");
        Check(engine.Status.Levels.All(s => s.Peak > 0 && !s.Silent && !s.Fault), "meter status");
        await engine.PauseAsync(true);
        Check(hardware.Outputs.Values.All(o => o.Closed), "pause silences monitoring");
        first.Send(clock.Time - .01, -.5f); // delivered after pause, only the first half belongs
        clock.Advance(4800);
        engine.Mark("  Ключевой момент ");
        Check(engine.Status.Bookmarks.Single().Time == .08, "bookmark freezes during pause");
        await engine.PauseAsync(false);
        first.Send(clock.Time - .05, .875f, 480); // from the pause, delivered after resume
        first.Send(clock.Time - .01, .5f); // only the second half belongs
        clock.Advance(960);
        await engine.TickAsync();
        Check(hardware.Outputs["cable"].Blocks.TryPeek(out var initial) && initial.All(x => x == 0),
            "paused samples cannot leak through the monitor delay on resume");
        mic.Muted = true;
        var extra = RecorderSource.Mic("default");
        profile.Sources.Add(extra);
        await engine.ApplyAsync(profile);
        Check(first.Closed, "muted input is closed");
        hardware.Inputs[extra.Id].Send(clock.Time, .75f);
        first.Send(clock.Time, .99f);
        clock.Advance(960);
        mic.Muted = false;
        mic.Effects = RecorderEffects.Voice;
        await engine.ApplyAsync(profile);
        hardware.Inputs[mic.Id].Send(clock.Time, .125f);
        first.Send(clock.Time, -.99f);
        first.Fail("stale driver");
        clock.Advance(960);
        var saved = (await engine.StopAsync())!;
        Check(saved.Finished && !saved.Interrupted && saved.Quality == RecorderQuality.Speech &&
              saved.Bookmarks.Single().Title == "Ключевой момент", "saved session metadata");
        Check(saved.Duration == Seconds(6720) && saved.Tracks.Count == 3 &&
              saved.Tracks.All(t => t.Duration == saved.Duration && t.Waveform.Max() > 0), "shared timeline");
        var original = Samples(store, saved, mic.Id);
        Check(original[0] == 8192 && original[3359] == 0 && original[3360] == -16384 &&
              original[3839] == -16384 && original[3840] == 16384 && original[4319] == 16384 &&
              original[4320] == 0 && original[4800] == 0 && original[5760] == 4096,
            "unprocessed original, pause edges, mute and stale callbacks");
        var late = Samples(store, saved, extra.Id);
        Check(late.Take(4800).All(x => x == 0) && late[4800] == 24576, "late input has silent prefix");
        Check(hardware.Inputs.Values.All(i => i.Closed) && hardware.Outputs.Values.All(o => o.Closed) &&
              engine.Status.Phase == RecordingPhase.Idle && await engine.StopAsync() == null, "idempotent stop");
        store.Load();
        Check(store.Sessions.Single().Tracks.Count == 3, "recording reopens in the actual library");
    }

    private static async Task MemoryOnly(string root)
    {
        var hardware = new Hardware();
        var clock = new Clock();
        using var store = new RecordingLibrary(root);
        await using var engine = new RecordingEngine(hardware, store, () => clock.Time, false);
        var mic = RecorderSource.Mic("usb") with { OutputUids = ["cable"] };
        var app = RecorderSource.App("call", "Call");
        var profile = new RecorderProfile { Sources = [mic, app], BufferSeconds = 30 };
        await engine.MonitorAsync(profile);
        Check(hardware.Inputs.Count == 1, "monitor does not open record-only sources");
        hardware.Inputs[mic.Id].Send(clock.Time, .125f);
        clock.Advance(Rate);
        Check(await engine.StopAsync() == null && !Directory.Exists(root), "monitor creates no files");
        await engine.ArmAsync(profile);
        hardware.Inputs[mic.Id].Send(clock.Time, .75f);
        clock.Advance(Rate);
        Check(await engine.StopAsync() == null && !Directory.Exists(root), "discarding the RAM buffer");
        await engine.ArmAsync(profile);
        await RejectAsync<InvalidOperationException>(() => engine.SaveBufferAsync(), "empty RAM buffer");
        hardware.Inputs[mic.Id].Send(clock.Time, .1f);
        clock.Advance(Rate * 2);
        hardware.Inputs[app.Id].Send(clock.Time, .25f);
        clock.Advance(Rate * 29);
        await engine.TickAsync();
        Check(engine.Status.Buffered == 29 && !Directory.Exists(root), "bounded retro window");
        store.MinimumFreeBytes = long.MaxValue;
        await RejectAsync<IOException>(() => engine.StartAsync(profile), "disk admission failure");
        Check(engine.Status.Phase == RecordingPhase.Buffering && store.Sessions.Count == 0,
            "failed admission preserves the buffer");
        store.MinimumFreeBytes = 0;
        var clip = (await engine.SaveBufferAsync())!;
        Check(clip.Duration == 29 && engine.Status.Phase == RecordingPhase.Idle &&
            Samples(store, clip, app.Id)[0] == 8192 && Samples(store, clip, mic.Id).All(x => x == 0),
            "clip-only save, expired history absent");

        await engine.ArmAsync(profile);
        hardware.Inputs[mic.Id].Send(clock.Time, -.25f);
        clock.Advance(Rate / 2);
        await engine.StartAsync(profile);
        hardware.Inputs[app.Id].Send(clock.Time, .5f);
        clock.Advance(Rate);
        await engine.TickAsync();
        Check(engine.Status.Saved == 1.5 && engine.Status.Elapsed == 1.5, "durable checkpoint and retro elapsed");
        var full = (await engine.StopAsync())!;
        Check(Samples(store, full, mic.Id)[0] == -8192 && Samples(store, full, app.Id)[Rate / 2] == 16384,
            "buffer promoted into a recording");
        await engine.MonitorAsync(profile);
        hardware.Inputs[mic.Id].Send(clock.Time, 1);
        clock.Advance(Rate);
        await engine.StartAsync(profile);
        hardware.Inputs[mic.Id].Send(clock.Time, -.125f);
        clock.Advance(960);
        var promoted = (await engine.StopAsync())!;
        Check(engine.Status.Warning?.Contains("Call") == true, "missing audio also reported on stop");
        Check(promoted.Duration == .02 && Samples(store, promoted, mic.Id).All(x => x == -4096),
            "monitor audio is never retroactively recorded");
    }
    private static async Task Faults(string root)
    {
        var hardware = new Hardware();
        var clock = new Clock();
        using var store = new RecordingLibrary(root);
        await using var engine = new RecordingEngine(hardware, store, () => clock.Time, false);
        var mic = RecorderSource.Mic("usb") with { OutputUids = ["speakers"] };
        var app = RecorderSource.App("call", "Call");
        var profile = new RecorderProfile { Sources = [mic, app], FallbackMic = true };
        hardware.Errors["usb"] = "USB unavailable";
        await engine.StartAsync(profile);
        Check(hardware.Inputs[mic.Id].Source.Uid == "default" && mic.Uid == "usb" &&
            engine.Status.Warning?.Contains("Резервный") == true, "opt-in physical fallback without mutating profile");
        var backup = hardware.Inputs[mic.Id];
        backup.Send(clock.Time, .25f);
        clock.Advance(960);
        hardware.Errors.Clear();
        await engine.RetryAsync(mic.Id);
        Check(backup.Closed && hardware.Inputs[mic.Id].Source.Uid == "usb", "manual primary reconnect");
        hardware.Inputs[mic.Id].Send(clock.Time, -.25f);
        hardware.Inputs[app.Id].Fail("Call closed");
        hardware.Outputs["speakers"].Fail("Speakers disconnected");
        await engine.TickAsync();
        Check(engine.Status.Levels.Single(x => x.Id == app.Id).Fault, "failed app signalled");
        var broken = hardware.Inputs[app.Id];
        clock.Advance(Rate * 4);
        hardware.Inputs[mic.Id].Send(clock.Time, .125f);
        await engine.TickAsync();
        Check(broken.Closed && !hardware.Inputs[app.Id].Closed && !hardware.Outputs["speakers"].Closed,
            "automatic independent input and output recovery");
        hardware.Inputs[app.Id].Send(clock.Time, .5f);
        clock.Advance(960);
        var saved = (await engine.StopAsync())!;
        Check(Samples(store, saved, mic.Id)[0] == 8192 && Samples(store, saved, mic.Id)[960] == -8192 &&
              Samples(store, saved, app.Id)[^1] == 16384 && saved.Events.Any(e => e.Message.Contains("Call closed")),
            "other tracks survive device failures, recovery journal retained");

        hardware.Errors["usb"] = "Доступ запрещен. Проверь разрешения.";
        hardware.Attempts.Clear();
        await engine.StartAsync(profile);
        clock.Advance(Rate * 5);
        hardware.Inputs[app.Id].Send(clock.Time, .25f);
        await engine.TickAsync();
        Check(!hardware.Attempts.Contains("default") && hardware.Attempts.Count(x => x == "usb") == 1,
            "no fallback or automatic retry after permission denial");
        clock.Advance(960);
        var partial = (await engine.StopAsync())!;
        Check(partial.Interrupted && partial.Tracks.Single(t => t.Id == mic.Id).Issue != null &&
            Samples(store, partial, app.Id)[^1] == 8192, "failed microphone leaves an explicit warning");
        hardware.Errors.Clear();
        await engine.StartAsync(profile);
        hardware.Inputs[mic.Id].Fail("USB removed mid-session");
        await engine.TickAsync();
        Check(hardware.Inputs[mic.Id].Source.Uid == "default" && engine.Status.Warning?.Contains("Резервный") == true,
            "automatic live fallback without waiting for the primary reconnect interval");
        await engine.StopAsync();
        profile.FallbackMic = false;
        await engine.StartAsync(profile);
        clock.Advance(10 * Rate);
        hardware.Inputs[mic.Id].Send(clock.Time, 0);
        hardware.Inputs[app.Id].Send(clock.Time, .25f);
        await engine.TickAsync();
        var level = engine.Status.Levels.Single(s => s.Id == mic.Id);
        Check(level.Silent && level.Fault && level.Detail == "Тишина" && engine.Status.Warning != null,
            "silent packets are distinguished from device failure");
        hardware.Inputs[mic.Id].Send(clock.Time, .2f);
        await engine.TickAsync();
        Check(!engine.Status.Levels.Single(s => s.Id == mic.Id).Fault, "silence warning clears");
        clock.Advance(Rate * 4);
        await engine.TickAsync();
        Check(engine.Status.Levels.Single(s => s.Id == mic.Id).Detail == "Нет данных", "stalled microphone detected");
        await engine.StopAsync();
    }

    private static async Task ConversationAdmission(string root)
    {
        var hardware = new Hardware();
        var clock = new Clock();
        using var store = new RecordingLibrary(root);
        await using var engine = new RecordingEngine(hardware, store, () => clock.Time, false);
        var mic = RecorderSource.Mic("usb");
        var app = RecorderSource.App("call", "Call");
        var profile = new RecorderProfile { Sources = [mic, app], Mode = RecorderMode.Conversation };

        async Task Missing(Func<Task> start, string name)
        {
            try { await start(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(name) && ex.Message.Contains("Своя схема"))
            {
                return;
            }
            throw new InvalidOperationException("Incomplete conversation was admitted: " + name);
        }

        hardware.Errors["usb"] = "USB unavailable";
        var memo=new RecorderProfile { Sources=[mic], Mode=RecorderMode.Voice };
        await RejectAsync<InvalidOperationException>(()=>engine.StartAsync(memo),"voice recorder entirely offline");
        await RejectAsync<InvalidOperationException>(()=>engine.ArmAsync(memo),"voice buffer entirely offline");
        var outputsOnly=app with { Record=false, OutputUids=["speakers"] };
        await RejectAsync<InvalidOperationException>(()=>engine.StartAsync(new()
            { Sources=[mic,outputsOnly],Mode=RecorderMode.Custom }),"monitor masqueraded as recording input");
        Check(engine.Status.Phase==RecordingPhase.Idle && !Directory.Exists(root) && hardware.Inputs[app.Id].Closed,
            "completely failed recording created empty files or left streams running");
        await Missing(() => engine.StartAsync(profile), "микрофон");
        Check(engine.Status.Phase == RecordingPhase.Idle && hardware.Inputs[app.Id].Closed &&
              !Directory.Exists(root), "missing microphone aborts before any files are created");
        hardware.Errors.Clear();
        hardware.Errors["call"] = "Application unavailable";
        await Missing(() => engine.ArmAsync(profile), "звук собеседника");
        Check(engine.Status.Phase == RecordingPhase.Idle && hardware.Inputs[mic.Id].Closed &&
              !Directory.Exists(root), "missing app refuses conversation buffer");
        hardware.Errors.Clear();
        hardware.Errors["usb"] = "USB unavailable";
        profile.FallbackMic = true;
        await engine.StartAsync(profile);
        Check(engine.Status.Phase == RecordingPhase.Recording && hardware.Inputs[mic.Id].Source.Uid == "default",
            "connected physical backup satisfies microphone requirement");
        hardware.Inputs[mic.Id].Send(clock.Time, .125f);
        hardware.Inputs[app.Id].Fail("Disconnected after admission");
        clock.Advance(960);
        await engine.TickAsync();
        Check(engine.Status.Phase == RecordingPhase.Recording, "late failure does not stop a live conversation");
        await engine.StopAsync();

        hardware.Errors.Clear();
        profile.FallbackMic = false;
        await engine.ArmAsync(profile);
        var old = hardware.Inputs[mic.Id];
        var remote = hardware.Inputs[app.Id];
        old.Send(clock.Time, .25f);
        remote.Send(clock.Time, -.25f);
        clock.Advance(Rate);
        await engine.TickAsync();
        old.Fail("Microphone disconnected");
        hardware.Errors["usb"] = "USB unavailable";
        await Missing(() => engine.StartAsync(profile), "микрофон");
        Check(engine.Status.Phase == RecordingPhase.Buffering && engine.Status.Buffered == 1 &&
              store.Sessions.Count == 1 && !remote.Closed, "admission failure preserves the previous buffer");
        hardware.Errors.Clear();
        await engine.StartAsync(profile);
        hardware.Inputs[mic.Id].Send(clock.Time, .5f);
        clock.Advance(960);
        var result = (await engine.StopAsync())!;
        Check(store.Sessions.Count == 2 && result.Tracks.Count == 2 &&
            Directory.EnumerateFiles(root, "*.wav", SearchOption.AllDirectories).Count() == 4 &&
            Samples(store, result, mic.Id)[0] == 8192 && Samples(store, result, mic.Id)[Rate] == 16384 &&
            Samples(store, result, app.Id)[0] == -8192, "one session after retry, both histories intact");
    }

    private static async Task Routes(string root)
    {
        var hardware = new Hardware();
        var clock = new Clock();
        using var store = new RecordingLibrary(root);
        await using var engine = new RecordingEngine(hardware, store, () => clock.Time, false);
        var loop = RecorderSource.Mic("in") with { OutputUids = ["cable"] };
        var app = RecorderSource.App("call", "Call");
        var system = RecorderSource.System;
        await RejectAsync<InvalidOperationException>(() => engine.MonitorAsync(new() { Sources = [loop] }),
            "feedback through paired virtual endpoints");
        await RejectAsync<InvalidOperationException>(() => engine.StartAsync(new()
            { Mode = RecorderMode.Conversation, Sources = [app] }), "conversation without microphone");
        hardware.ProcessLoopback = false;
        await RejectAsync<InvalidOperationException>(() => engine.StartAsync(new() { Sources = [app] }),
            "process capture unavailable");
        hardware.ProcessLoopback = true;
        await RejectAsync<InvalidOperationException>(() => engine.StartAsync(new()
            { Sources = [app, system, RecorderSource.App("music", "Player")] }), "unsupported multiple exclusions");
        Check(!Directory.Exists(root) && hardware.Inputs.Count == 0, "route errors precede side effects");

        await engine.StartAsync(new() { Sources = [system] });
        var original = hardware.Inputs[system.Id];
        await engine.ApplyAsync(new() { Sources = [system, app] });
        var excluded = hardware.Inputs[system.Id];
        Check(original.Closed && excluded.Source.ExcludeIds.SequenceEqual(["call"]), "system exclusion restarts stream");
        app.Muted = true;
        await engine.ApplyAsync(new() { Sources = [system, app] });
        Check(!excluded.Closed && hardware.Inputs[app.Id].Closed, "muted application stays excluded");
        await RejectAsync<InvalidOperationException>(() => engine.ApplyAsync(new()
            { Sources = [system with { OutputUids = ["speakers"] }, app] }), "monitoring would leak into system track");
        Check(!excluded.Closed && engine.Status.Phase == RecordingPhase.Recording,
            "rejected edit does not alter a live session");
        excluded.Send(clock.Time, .25f);
        clock.Advance(960);
        var saved = (await engine.StopAsync())!;
        Check(Samples(store, saved, system.Id).All(x => x == 8192), "system recording continues");
    }

    private static async Task VirtualMic(string root)
    {
        var hardware = new Hardware();
        var clock = new Clock();
        using var store = new RecordingLibrary(root);
        await using var engine = new RecordingEngine(hardware, store, () => clock.Time, false);
        var mic = RecorderSource.Mic("usb") with { Record = false, Transcribe = false, OutputUids = ["cable"] };
        var profile = new RecorderProfile { Mode = RecorderMode.Custom, Sources = [mic], VirtualMic = true };
        var catalog = await hardware.DevicesAsync();
        static AudioDevices Speakers(AudioDevices devices) =>
            devices with { Outputs = [new("cable", "Speakers", IsDefault: true)] };

        Check(RecordingEngine.ValidVirtualMic(profile, catalog), "one physical microphone and one virtual cable");
        foreach (var route in new[]
        {
            profile with { FallbackMic = true }, profile with { AutoTranscribe = true },
            profile with { Sources = [mic, RecorderSource.Mic("default")] },
            profile with { Sources = [mic with { Record = true }] },
            profile with { Sources = [mic with { Transcribe = true }] },
            profile with { Sources = [mic with { Redirect = true }] },
            profile with { Sources = [mic with { Muted = true }] },
            profile with { Sources = [mic with { Uid = null }] },
            profile with { Sources = [mic with { Kind = RecorderSourceKind.Application }] },
            profile with { Sources = [mic with { OutputUids = [""] }] },
            profile with { Sources = [mic with { OutputUids = ["cable", "CABLE"] }] },
            profile with { Sources = [mic with { OutputUids = ["cable", "speakers"] }] }
        })
            await RejectAsync<InvalidOperationException>(() => engine.MonitorAsync(route), "unsafe virtual mic profile");
        await RejectAsync<InvalidOperationException>(() => engine.StartAsync(profile), "record virtual mic");
        await RejectAsync<InvalidOperationException>(() => engine.ArmAsync(profile), "buffer virtual mic");
        foreach (var devices in new[]
        {
            catalog with { Inputs = [] }, catalog with { Outputs = [] }, Speakers(catalog),
            catalog with { Inputs = [new("usb", "Virtual Mic", IsVirtual: true)] },
            catalog with { Inputs = [.. catalog.Inputs, new("USB", "Another microphone")] },
            catalog with { Outputs = [.. catalog.Outputs, new("CABLE", "Speakers")] }
        })
        {
            hardware.Catalog = _ => devices;
            await RejectAsync<InvalidOperationException>(() => engine.MonitorAsync(profile), "unsafe or ambiguous pair");
        }
        Check(hardware.Attempts.Count == 0 && hardware.Outputs.Count == 0, "preflight rejects before opening streams");

        int next = hardware.Enumerations + 1;
        hardware.Catalog = d => hardware.Enumerations == next ? d : Speakers(d);
        await RejectAsync<InvalidOperationException>(() => engine.MonitorAsync(profile), "cable changed during opening");
        Check(engine.Status.Phase == RecordingPhase.Idle && hardware.Inputs[mic.Id].Closed &&
              hardware.Outputs["cable"].Closed && hardware.Outputs["cable"].Blocks.IsEmpty, "no unverified startup audio");
        hardware.Catalog = null;
        hardware.Errors["usb"] = "USB unavailable";
        await RejectAsync<InvalidOperationException>(() => engine.MonitorAsync(profile), "selected mic unavailable");
        Check(!hardware.Attempts.Contains("default") && hardware.Outputs["cable"].Closed, "no implicit backup");
        hardware.Errors.Clear();

        await engine.MonitorAsync(profile);
        await RejectAsync<InvalidOperationException>(() => engine.StartAsync(new() { Sources = [RecorderSource.Mic()] }),
            "cannot promote virtual mic to recording");
        await RejectAsync<InvalidOperationException>(() => engine.ApplyAsync(profile with { VirtualMic = false }),
            "cannot remove virtual mic protection while live");
        await engine.ApplyAsync(profile with { Sources = [mic with { Gain = .5 }] });
        var input = hardware.Inputs[mic.Id];
        var cable = hardware.Outputs["cable"];
        input.Send(clock.Time, .5f);
        clock.Advance(3840);
        await engine.TickAsync();
        Check(cable.Blocks.Any(block => block.All(x => x == .25f)), "verified pair receives processed voice");

        int attempts = hardware.Attempts.Count, frames = cable.Blocks.Count;
        hardware.Catalog = Speakers;
        await RejectAsync<InvalidOperationException>(() => engine.RetryAsync(mic.Id), "manual retry refuses speakers");
        input.Send(clock.Time, .875f);
        clock.Advance(3 * Rate);
        await engine.TickAsync();
        Check(input.Closed && cable.Closed && cable.Blocks.Count == frames && hardware.Attempts.Count == attempts &&
              engine.Status.Levels.Single().Fault && engine.Status.Warning != null, "automatic retry also fails closed");

        hardware.Catalog = null;
        clock.Advance(Rate);
        await engine.TickAsync();
        var restored = hardware.Outputs["cable"];
        Check(!restored.Closed && restored != cable && !hardware.Inputs[mic.Id].Closed, "verified pair can recover");
        restored.Fail("Cable disconnected");
        next = hardware.Enumerations + 1;
        hardware.Catalog = d => hardware.Enumerations == next ? d : Speakers(d);
        clock.Advance(3 * Rate);
        hardware.Inputs[mic.Id].Send(clock.Time - .02, .75f);
        await engine.TickAsync();
        var invalid = hardware.Outputs["cable"];
        Check(invalid != restored && invalid.Closed && invalid.Blocks.IsEmpty && hardware.Inputs[mic.Id].Closed,
            "replacement device is rechecked before automatic playback");
        Check(await engine.StopAsync() == null && !Directory.Exists(root), "virtual mic has no recording library");
    }

    private static async Task ConcurrentInputs(string root)
    {
        var hardware = new Hardware();
        var clock = new Clock();
        using var store = new RecordingLibrary(root);
        var engine = new RecordingEngine(hardware, store, () => clock.Time, false);
        const int streamCount = 8, passes = 4;
        var sources = Enumerable.Range(0, streamCount).Select(n => RecorderSource.Mic("device-" + n)).ToList();
        await engine.StartAsync(new() { Sources = sources });
        for (int pass = 0; pass < passes; pass++)
        {
            double start = clock.Time;
            clock.Advance(4 * Rate);
            await Task.WhenAll(sources.Select((s, i) => Task.Run(() =>
            {
                var device = hardware.Inputs[s.Id];
                for (int k = 0; k < 400; k++)
                    device.Send(start + Seconds(k * 480), (i + 1) * .0625f, 480);
                if (pass == 0) engine.Mark("Marker " + i);
            })));
            if (pass != passes - 1) await engine.TickAsync();
        }
        await engine.DisposeAsync();
        var saved = store.Sessions.Single();
        Check(saved.Duration == 4 * passes && saved.Bookmarks.Count == streamCount, "dispose finalizes pending packets and markers");
        for (int i = 0; i < sources.Count; i++)
            Check(Samples(store, saved, sources[i].Id).All(v => v == (i + 1) * 2048),
                "parallel streams preserve every sample");
        await engine.DisposeAsync();
        await RejectAsync<ObjectDisposedException>(() => engine.StartAsync(new() { Sources = sources }),
            "disposed engine");

        await using var bounded = new RecordingTake(store, 30, 0);
        bounded.Submit(sources[0].Id, new float[8 * Rate + 1], 0);
        bounded.Submit(sources[1].Id, [.5f], 0);
        var report = await bounded.PollAsync(Rate);
        Check(report.Errors.Count == 1 && report.Errors.ContainsKey(sources[0].Id) && report.Buffered == Rate,
            "a saturated source does not starve healthy inputs");
    }
}
