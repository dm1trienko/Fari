namespace Fari.Tests;

/// <summary>Exercise the real desktop host, recorder and mixer against two in-memory endpoints.</summary>
internal static class StudioVirtualHostTests
{
    private sealed class Port(Action close, TaskCompletionSource? signal = null) : IAudioOutput
    {
        public void Write(ReadOnlySpan<float> samples)
        {
            foreach (float sample in samples)
                if (Math.Abs(sample) > .001f) { signal?.TrySetResult(); break; }
        }

        public ValueTask DisposeAsync() { close(); return ValueTask.CompletedTask; }
    }

    private sealed class Devices : IAudioPlatform
    {
        internal readonly TaskCompletionSource Heard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal AudioDevices Current = new([StudioFixture.Mic, StudioFixture.VirtualMic],
            [StudioFixture.Phones, StudioFixture.Cable], [StudioFixture.App], true);
        internal Action<AudioPacket>? Send;
        internal string? Microphone, Cable;
        internal int Opens;

        public Task<AudioDevices> DevicesAsync(CancellationToken ct = default) => Task.FromResult(Current);

        public Task<IAsyncDisposable> StartInputAsync(RecorderSource source, Action<AudioPacket> receive,
            Action<string> failed, CancellationToken ct = default)
        {
            Opens++;
            Microphone = source.Uid;
            Send = receive;
            return Task.FromResult<IAsyncDisposable>(new Port(() => { Send = null; Microphone = null; }));
        }

        public Task<IAudioOutput> StartOutputAsync(string uid, Action<string> failed, CancellationToken ct = default)
        {
            Opens++;
            Cable = uid;
            return Task.FromResult<IAudioOutput>(new Port(() => Cable = null, Heard));
        }
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException("Virtual mic: " + reason);
    }

    internal static async Task Run()
    {
        string root = Directory.CreateTempSubdirectory("Fari-VirtualMic-").FullName;
        try
        {
            var paths = AppPaths.FromRoot(root);
            var devices = new Devices();
            var mic = RecorderSource.Mic(StudioFixture.Mic.Uid) with
            {
                Record = false, Transcribe = false, Effects = RecorderEffects.Voice,
                OutputUids = [StudioFixture.Cable.Uid]
            };
            await using (var host = new SessionHost(paths, devices, resources: root, interactive: false))
            {
                await host.InitializeAsync();
                host.UseMode(RecorderMode.Custom);
                host.SetProfile(host.Profile.DeepCopy() with
                {
                    Name = "Сохраненная схема",
                    Sources = [RecorderSource.Mic(), RecorderSource.App(StudioFixture.App.Uid, StudioFixture.App.Name)]
                });
                var original = host.Profile;
                async Task Reject(RecorderSource input, AudioEndpoint output)
                {
                    try { await host.StartVirtualMicAsync(input, output); }
                    catch (IOException) { return; }
                    throw new InvalidOperationException("Unsafe endpoint accepted");
                }
                await Reject(mic, StudioFixture.Phones with { IsVirtual = true });
                await Reject(mic with { Uid = StudioFixture.VirtualMic.Uid }, StudioFixture.Cable);
                Check(devices.Opens == 0 && !host.VirtualMicActive, "Untrusted endpoint opened");

                await host.StartVirtualMicAsync(mic, StudioFixture.Cable);
                var route = host.Profile.Sources.Single();
                Check(host.VirtualMicActive && host.Status.Phase == RecordingPhase.Monitoring && route.Id == mic.Id
                    && !route.Record && !route.Transcribe && route.Effects.Enabled && devices.Opens == 2 &&
                    devices.Microphone == StudioFixture.Mic.Uid && devices.Cable == StudioFixture.Cable.Uid,
                    "Monitoring did not isolate the selected physical microphone and cable");
                host.SetProfile(original);
                Check(host.Profile.Sources.Count == 1 && host.StartProblem != null, "Active route can be replaced");
                bool blocked = false;
                try { await host.StartAsync(); }
                catch (InvalidOperationException) { blocked = true; }
                Check(blocked && host.Status.Phase == RecordingPhase.Monitoring, "Temporary route converted to recording");

                // Inject test samples directly into the engine callback and wait for
                // real DSP output. Nothing is sent to the operating system.
                float[] tone = Enumerable.Range(0, 4800).Select(i => .15f * MathF.Sin(i * .05f)).ToArray();
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    while (!devices.Heard.Task.IsCompleted)
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        devices.Send!(new(AudioClock.Now, tone));
                        await Task.WhenAny(devices.Heard.Task, Task.Delay(100, timeout.Token));
                    }
                }
                await host.StopAsync();
                Check(!host.VirtualMicActive && ReferenceEquals(host.Profile, original) &&
                    devices.Microphone == null && devices.Cable == null, "Stopping did not restore the saved profile");

                var initial = devices.Current;
                await host.StartVirtualMicAsync(mic, StudioFixture.Cable);
                devices.Current = initial with { Outputs = [StudioFixture.Cable with { IsVirtual = false }] };
                await host.RefreshDevicesAsync();
                Check(!host.VirtualMicActive && host.Status.Phase == RecordingPhase.Idle && devices.Cable == null,
                    "A cable that became a physical endpoint was not stopped");

                devices.Current = initial;
                await host.StartVirtualMicAsync(mic, StudioFixture.Cable);
                devices.Current = initial with { Inputs = [StudioFixture.VirtualMic] };
                await host.RefreshDevicesAsync();
                Check(!host.VirtualMicActive && host.Status.Phase == RecordingPhase.Idle && devices.Microphone == null,
                    "Disconnected microphone was silently replaced");
                Check(host.Library.Sessions.Count == 0, "A session was saved during monitoring");
            }
            var saved = new PreferencesStore(paths).Read();
            Check(saved.Mode == RecorderMode.Custom &&
                saved.Profiles.Single(p => p.Mode == RecorderMode.Custom).Name == "Сохраненная схема" &&
                saved.Profiles.Single(p => p.Mode == RecorderMode.Voice).Sources.Single().Uid == null &&
                !Directory.EnumerateFiles(paths.DefaultLibrary, "*.wav", SearchOption.AllDirectories).Any(),
                "Temporary routing leaked into preferences or the recording library");
        }
        finally { Directory.Delete(root, true); }
    }
}
