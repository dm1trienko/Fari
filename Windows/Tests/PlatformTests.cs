using System.Reflection;
using System.Runtime.InteropServices;

namespace Fari.Tests;

public static class PlatformTests
{
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("Platform: " + message);
    }

    public static async Task Run()
    {
        NativeLayout();
        Hotkeys();
        RegistrationConflicts();
        Resume();
        Automation();
        DaylightSaving();
        Registration();
        CoexistingCopies();
        LocalPathProbe();
        await Insertion();
    }

    private static void NativeLayout()
    {
        int pointer = IntPtr.Size;
        var message = typeof(GlobalHotkeys).GetNestedType("Message", BindingFlags.NonPublic)!;
        Check(Marshal.OffsetOf(message, "Id") == pointer &&
            Marshal.OffsetOf(message, "WParam") == 2 * pointer &&
            Marshal.OffsetOf(message, "LParam") == 3 * pointer &&
            Marshal.OffsetOf(message, "Time") == 4 * pointer &&
            Marshal.SizeOf(message) >= 4 * pointer + 12, "hotkey MSG ABI");
        var gui = typeof(WindowsTextTarget).GetNestedType("GuiInfo", BindingFlags.NonPublic)!;
        Check(Marshal.OffsetOf(gui, "Focus") == 8 + pointer &&
            Marshal.OffsetOf(gui, "Left") == 8 + 6 * pointer &&
            Marshal.SizeOf(gui) == 24 + 6 * pointer, "GUITHREADINFO ABI");
        Check(Marshal.OffsetOf<UnicodeInput.Keyboard>(nameof(UnicodeInput.Keyboard.Extra)) == (pointer == 8 ? 16 : 12) &&
            Marshal.OffsetOf<UnicodeInput.Mouse>(nameof(UnicodeInput.Mouse.Extra)) == (pointer == 8 ? 24 : 20),
            "ULONG_PTR in KEYBDINPUT and MOUSEINPUT");
    }

    private static void Hotkeys()
    {
        var settings = new AutomationSettings();
        var key = settings.Hotkeys[PlatformCommand.DictateToggle];
        Check(settings.HoldToDictate && !settings.RegisterProtocol && !settings.LaunchAtLogin &&
            settings.Schedules.Count == 0 && settings.Calls.Count == 0 && settings.Hotkeys.Count == 1, "explicit opt-in");
        Check(ShortcutCatalog.Validate(settings.Hotkeys).Count == 0 && key.ToString() == "Ctrl+Shift+Space", "default key");
        settings.Hotkeys[PlatformCommand.Bookmark] = key;
        Check(ShortcutCatalog.Validate(settings.Hotkeys).Count == 1, "collision");
        foreach (var invalid in new[] { new Shortcut(ShortcutModifiers.None, 'A'), new(ShortcutModifiers.Control, 'V'),
            new(ShortcutModifiers.Shift, 'A'), new(ShortcutModifiers.Alt, 0x7B), new(ShortcutModifiers.Alt, 0x73) })
            Check(ShortcutCatalog.Error(PlatformCommand.Pause, invalid) != null, "reserved or unmodified key");
        var state = new DictationGesture();
        Check(state.Press(PlatformCommand.DictateToggle, key, true) == PlatformCommand.DictateStart &&
            state.Press(PlatformCommand.DictateToggle, key, true) == null, "no repeat");
        Check(state.Release() == PlatformCommand.DictateStop && state.Release() == null, "single release");
        state.Press(PlatformCommand.DictateToggle, key, true);
        state.Reset();
        Check(state.Release() == null, "escape suppresses release");
        Check(state.Press(PlatformCommand.DictateToggle, key, false) == PlatformCommand.DictateToggle &&
            state.Release() == null && state.Press(PlatformCommand.Pause, key, true) == PlatformCommand.Pause, "toggle and pause");
    }

    private static void RegistrationConflicts()
    {
        var live = new RegisteredShortcuts();
        var owned = new Dictionary<int, Shortcut>();
        var errors = new List<string>();
        var a = new Shortcut(ShortcutModifiers.Control, 'J');
        var b = new Shortcut(ShortcutModifiers.Control, 'K');
        var blocked = new Shortcut(ShortcutModifiers.Control, 'L');
        bool Register(int id, Shortcut key)
        {
            if (key == blocked || owned.ContainsValue(key)) return false;
            owned.Add(id, key);
            return true;
        }
        bool Change(Dictionary<PlatformCommand, Shortcut> desired)
        {
            errors.Clear();
            return live.Replace(desired, Register, id => owned.Remove(id), errors);
        }
        Check(Change(new() { [PlatformCommand.Pause] = a, [PlatformCommand.Stop] = blocked }) &&
            owned.Count == 1 && errors.Count == 1, "available bindings still work on launch");
        int first = owned.Single().Key;
        Check(!Change(new() { [PlatformCommand.Pause] = b, [PlatformCommand.Bookmark] = blocked }) &&
            owned.Single().Key == first && owned[first] == a && live.Entries[first].Command == PlatformCommand.Pause,
            "conflict keeps previous binding and releases staged keys");
        Check(Change(new() { [PlatformCommand.Bookmark] = a, [PlatformCommand.Stop] = b }) &&
            live.Entries[first].Command == PlatformCommand.Bookmark && owned.Count == 2, "transfer without self-conflict");
        Check(Change([]) && owned.Count == 0, "unbind all");
    }

    private static void Resume()
    {
        var app = new AudioApplication("fixture.exe", "Пример", 12, true, true);
        var profile = new RecorderProfile { Sources = [RecorderSource.Mic(), RecorderSource.App(app.Uid, app.Name)] };
        var settings = new AutomationSettings { Calls = [new CallRule { Uid = app.Uid, Profile = profile }] };
        var engine = new AutomationEngine();
        var start = DateTimeOffset.UtcNow;
        int starts = 0, ends = 0;
        engine.Started += (_, _) => ++starts;
        engine.Ended += _ => ++ends;
        engine.Apply(settings, start);
        void Sample(int sec, double elapsed) => engine.Tick(AudioDevices.Empty with { Applications = [app] },
            start.AddSeconds(sec), elapsed, TimeZoneInfo.Utc);
        Sample(0, 0);
        Sample(4, 4);
        Sample(1500, 5);
        Check(starts == 1 && ends == 1, "sleep interrupts an active call despite a paused monotonic clock");
        Sample(1503, 8);
        Check(starts == 1, "require new activity after waking");
        Sample(1504, 9);
        Check(starts == 2, "new call after wake threshold");
        engine.Apply(new(), start.AddSeconds(1505));
        Check(ends == 2, "disabling active rule ends its session");
    }

    private static void Automation()
    {
        var app = new AudioApplication("fixture.exe", "Пример", 12, true, true);
        var profile = new RecorderProfile { Name = "Созвон", Mode = RecorderMode.Conversation,
            Sources = [RecorderSource.Mic(), RecorderSource.App(app.Uid, app.Name)] };
        var settings = new AutomationSettings { Calls = [new CallRule { Uid = app.Uid, Name = app.Name, Profile = profile }] };
        var rule = settings.Calls.Single();
        Check(!rule.Automatic && RuleValidation.Call(rule) == null, "suggest by default");
        rule.Profile.Sources[0].Muted = true;
        Check(RuleValidation.Call(rule) != null, "muted input");
        rule.Profile.Sources[0].Muted = false;
        rule.Automatic = true;
        rule.Profile.Sources.Add(RecorderSource.System);
        Check(RuleValidation.Call(rule) != null, "no unrelated system capture");
        rule.Profile.Sources.RemoveAt(2);
        DateTimeOffset start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var engine = new AutomationEngine();
        int begins = 0, ends = 0, schedules = 0, writes = 0, warnings = 0;
        engine.Started += (r, a) => { ++begins; r.Profile.Sources.Clear(); Check(a.Pid == app.Pid, "wrong application"); };
        engine.Ended += _ => ends++;
        engine.Scheduled += r => { ++schedules; r.Profile.Sources.Clear(); Check(writes > 0, "persist before trigger"); };
        engine.Changed += () => writes++;
        engine.Warning += _ => warnings++;
        engine.Apply(settings, start);
        void Sample(int sec, AudioApplication? a) => engine.Tick(AudioDevices.Empty with
            { Applications = a == null ? [] : [a] }, start.AddSeconds(sec), sec, TimeZoneInfo.Utc);
        foreach (int i in Enumerable.Range(0, 8)) Sample(i, app with { Rendering = false });
        foreach (int i in Enumerable.Range(8, 8)) Sample(i, app with { Capturing = false });
        foreach (int i in Enumerable.Range(16, 8)) Sample(i, app with { Uid = "foreign.exe" });
        Sample(24, app);
        Sample(48, app);
        Sample(50, app);
        Check(begins == 0, "transient activity or resume");
        Sample(52, app with { Uid = "FIXTURE.EXE" });
        foreach (int i in Enumerable.Range(53, 32)) Sample(i, app with { Rendering = false });
        foreach (int i in Enumerable.Range(85, 29)) Sample(i, null);
        Check(begins == 1 && ends == 0 && profile.Sources.Count == 2, "call grace and copy");
        Sample(114, app);
        foreach (int i in Enumerable.Range(115, 31)) Sample(i, null);
        Check(begins == 1 && ends == 1, "end after stable absence");

        ScheduleRule At(int sec, ScheduleRepeat repeat) => new() { NextLocal = start.AddSeconds(sec).DateTime,
            Repeat = repeat, Profile = profile.DeepCopy() };
        settings.Schedules = [At(150, ScheduleRepeat.Once), At(160, ScheduleRepeat.Daily), At(170, ScheduleRepeat.Weekly)];
        var json = RecorderCodec.Serialize(settings);
        var copy = RecorderCodec.Deserialize<AutomationSettings>(json).DeepCopy();
        copy.Schedules[0].Profile.Sources[1].Name = "Копия";
        Check(copy.Hotkeys.Count == 1 && copy.Calls[0].Automatic && settings.Schedules[0].Profile.Sources[1].Name == "Пример",
            "round trip and frozen profile");
        engine.Apply(settings, start.AddSeconds(146));
        Sample(151, null);
        Sample(151, null);
        Sample(161, null);
        Sample(172, null);
        Check(schedules == 3 && !settings.Schedules[0].Enabled && settings.Schedules[1].NextLocal == start.AddSeconds(160).DateTime.AddDays(1)
            && settings.Schedules[2].NextLocal == start.AddSeconds(170).DateTime.AddDays(7), "recurrence exactly once");
        Sample(86400 + 161, null);
        Check(schedules == 3 && warnings == 1, "skip after sleep");
        var after = new AutomationEngine();
        after.Scheduled += _ => throw new InvalidOperationException("late launch");
        var once = At(250, ScheduleRepeat.Once);
        after.Apply(new() { Schedules = [once] }, start.AddSeconds(251));
        after.Tick(AudioDevices.Empty, start.AddSeconds(252), 252, TimeZoneInfo.Utc);
        Check(!once.Enabled, "expired occurrence consumed");
        Check(RuleValidation.Schedule(once with { Minutes = 0 }) != null &&
            RuleValidation.Schedule(once with { Minutes = 1441 }) != null, "duration limit");
    }

    private static void DaylightSaving()
    {
        var twoAm = new DateTime(1, 1, 1, 2, 0, 0);
        var zone = TimeZoneInfo.CreateCustomTimeZone("Fixture", TimeSpan.Zero, "Fixture", "UTC", "Summer",
            [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2026,1,1), new DateTime(2026,12,31),
                TimeSpan.FromHours(1), TimeZoneInfo.TransitionTime.CreateFixedDateRule(twoAm, 3, 29),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(twoAm, 10, 25))]);
        var profile = new RecorderProfile { Sources = [RecorderSource.Mic()] };
        var spring = new ScheduleRule { Profile = profile, NextLocal = new DateTime(2026,3,28,2,30,0), Repeat = ScheduleRepeat.Daily };
        var fall = new ScheduleRule { Profile = profile, NextLocal = new DateTime(2026,10,25,1,30,0), Repeat = ScheduleRepeat.Daily };
        var engine = new AutomationEngine();
        int starts = 0;
        engine.Scheduled += _ => ++starts;
        var instant = new DateTimeOffset(spring.NextLocal, TimeSpan.Zero);
        engine.Apply(new() { Schedules = [spring] }, instant.AddSeconds(-1));
        engine.Tick(AudioDevices.Empty, instant, 0, zone);
        Check(starts == 1 && spring.NextLocal == new DateTime(2026,3,30,2,30,0), "skip nonexistent wall time");
        engine = new();
        engine.Scheduled += _ => ++starts;
        instant = new DateTimeOffset(fall.NextLocal, TimeSpan.FromHours(1));
        engine.Apply(new() { Schedules = [fall] }, instant.AddSeconds(-1));
        engine.Tick(AudioDevices.Empty, instant, 0, zone);
        engine.Tick(AudioDevices.Empty, instant.AddHours(1), 3600, zone);
        Check(starts == 2 && fall.NextLocal.Day == 26, "do not record twice during fall back");
    }

    private sealed class RegistryFixture : IUserRegistry
    {
        private readonly Dictionary<(string, string), string> values = [];
        public bool Exists(string key) => values.Keys.Any(pair => pair.Item1.StartsWith(key, StringComparison.Ordinal));
        public string? Get(string key, string name) => values.GetValueOrDefault((key, name));
        public string? DenyName;
        public void Set(string key, string name, string value)
        {
            if (name == DenyName) throw new UnauthorizedAccessException("simulated registry rejection");
            values[(key, name)] = value;
        }
        public void Delete(string key, string name) => values.Remove((key, name));
        public void DeleteEmpty(string key) { }
    }

    private static void Registration()
    {
        var reg = new RegistryFixture();
        const string exe = @"C:\Program Files\Fari\Fari.exe";
        var off = new AutomationSettings();
        var on = off with { LaunchAtLogin = true, RegisterProtocol = true };
        Check(UserRegistration.Apply(off, on, exe, reg).Count == 0, "enable login and protocol");
        Check(reg.Get(UserRegistration.Run, "Fari") == $"\"{exe}\" --background"
            && reg.Get(UserRegistration.Command, "") == $"\"{exe}\" \"%1\"", "quoted Windows arguments");
        const string moved = @"D:\Перенос\Fari.exe";
        Check(UserRegistration.Refresh(on, moved, reg, path => path == exe).Count == 0 &&
            reg.Get(UserRegistration.Run, "Fari") == $"\"{moved}\" --background" &&
            reg.Get(UserRegistration.Command, "") == $"\"{moved}\" \"%1\"", "move only owned paths");
        reg.Delete(UserRegistration.Run, "Fari");
        reg.Set(UserRegistration.Command, "", "foreign");
        var afterRemoval = on.DeepCopy();
        Check(UserRegistration.Refresh(afterRemoval, exe, reg, _ => true).Count == 1 && !afterRemoval.LaunchAtLogin &&
            reg.Get(UserRegistration.Run, "Fari") == null && reg.Get(UserRegistration.Command, "") == "foreign",
            "never restore registrations removed or replaced outside the app");
        var denied = new RegistryFixture { DenyName = "URL Protocol" };
        var deniedOn = off with { RegisterProtocol = true };
        Check(UserRegistration.Apply(off, deniedOn, exe, denied).Count == 1 && !deniedOn.RegisterProtocol &&
            !denied.Exists(UserRegistration.Scheme), "protocol denial rolls back partial registration");
        denied.DenyName = "Login";
        deniedOn.LaunchAtLogin = true;
        Check(UserRegistration.Apply(off, deniedOn, exe, denied).Count == 1 && !deniedOn.LaunchAtLogin &&
            denied.Get(UserRegistration.Run, "Fari") == null, "startup receipt denial rolls back registration");
        var foreign = new RegistryFixture();
        foreign.Set(UserRegistration.Run, "Fari", $"\"{moved}\" --background");
        Check(UserRegistration.Refresh(on.DeepCopy(), exe, foreign, _ => true).Count == 0 &&
            foreign.Get(UserRegistration.Run, "Fari") == $"\"{moved}\" --background", "no receipt means no takeover");
        reg.Set(UserRegistration.Run, "Other", "untouched");
        reg.Set(UserRegistration.Command, "", "foreign");
        UserRegistration.Apply(on, off, exe, reg);
        Check(reg.Get(UserRegistration.Run, "Fari") == null && reg.Get(UserRegistration.Run, "Other") == "untouched"
            && reg.Get(UserRegistration.Command, "") == "foreign", "do not remove unrelated entries");
        Check(UserRegistration.Apply(off, on, exe, reg).Count == 1 && !on.RegisterProtocol, "no protocol takeover");
        Check(UserRegistration.Apply(off, on, @"C:\fake.exe", reg).Count == 1 && !on.LaunchAtLogin, "reject non-app executable");
    }

    private static void CoexistingCopies()
    {
        const string installed = @"C:\Users\Tester\AppData\Local\Programs\Fari\Fari.exe";
        const string portable = @"D:\Временная копия\Fari.exe";
        foreach (var (first, second) in new[] { (installed, portable), (portable, installed) })
        {
            var reg = new RegistryFixture();
            var off = new AutomationSettings();
            var on = off with { LaunchAtLogin = true, RegisterProtocol = true };
            static string Login(string path) => $"\"{path}\" --background";
            static string Protocol(string path) => $"\"{path}\" \"%1\"";
            bool PointsTo(string path) => reg.Get(UserRegistration.Run, "Fari") == Login(path)
                && reg.Get(UserRegistration.Command, "") == Protocol(path);
            Check(UserRegistration.Apply(off, on, first, reg).Count == 0 && PointsTo(first), "first copy owns registrations");
            Check(UserRegistration.Refresh(on, second, reg, _ => false).Count == 0 &&
                UserRegistration.Apply(on, on.DeepCopy(), second, reg).Count == 0 && PointsTo(first),
                "launching another copy or saving unrelated settings leaves both registrations intact");
            Check(UserRegistration.Refresh(on, second, reg, _ => throw new UnauthorizedAccessException()).Count == 2 &&
                PointsTo(first) && on.LaunchAtLogin && on.RegisterProtocol, "access denied does not mean moved");
            Check(UserRegistration.Apply(on, off, second, reg).Count == 0 &&
                UserRegistration.Apply(off, on, second, reg).Count == 0 && PointsTo(second),
                "explicit off and on selects the current copy");
            reg.Delete(UserRegistration.Run, "Fari");
            reg.Delete(UserRegistration.Command, "");
            reg.Delete(UserRegistration.Scheme, "");
            reg.Delete(UserRegistration.Scheme, "URL Protocol");
            var restored = on.DeepCopy();
            Check(UserRegistration.Refresh(restored, first, reg, _ => true).Count == 0 &&
                !restored.LaunchAtLogin && !restored.RegisterProtocol && reg.Get(UserRegistration.Run, "Fari") == null &&
                !reg.Exists(UserRegistration.Scheme), "reinstall reflects removed entries instead of silently re-registering");
            Check(UserRegistration.Apply(restored, on, first, reg).Count == 0 && PointsTo(first), "reinstall needs one explicit opt-in");
            Check(UserRegistration.Refresh(on, second, reg, path =>
            {
                Check(path == first, "only inspect the prior executable");
                reg.Set(UserRegistration.Run, "Fari", "changed externally");
                return true;
            }).Count == 0 && reg.Get(UserRegistration.Run, "Fari") == "changed externally" &&
                reg.Get(UserRegistration.Command, "") == Protocol(second), "independent entries and recheck after path probe");
        }
    }

    // Only the Windows runner needs the native path/drive probe. The files are
    // inert fixtures in an isolated folder. No registry or launch is involved.
    private static void LocalPathProbe()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("Fari-Registration-");
        try
        {
            string file = Path.GetFullPath(Path.Combine(root.FullName, "Fari.exe"));
            File.WriteAllText(file, "synthetic");
            Check(!WindowsPlatform.MissingLocalExecutable(file), "do not replace an existing Windows copy");
            File.Delete(file);
            // A redirected temp folder is intentionally ineligible for automatic relocation.
            if (new DriveInfo(root.Root.FullName).DriveType != DriveType.Fixed) return;
            for (DirectoryInfo? dir = root; dir != null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return;
            Check(WindowsPlatform.MissingLocalExecutable(file) &&
                WindowsPlatform.MissingLocalExecutable(Path.GetFullPath(Path.Combine(root.FullName, "missing", "Fari.exe"))),
                "detect a removed file and a moved installation directory");
        }
        finally { root.Delete(true); }
    }

    private sealed class InsertionFixture : ITextTarget
    {
        public FocusIdentity? Identity = new(4, 3, 5, 6, 7);
        public string? Element = "field";
        public List<UnicodeInput[]> Sent = [];
        public uint? Result;
        public bool Busy;
        public bool MoveDuringCheck;
        public TaskCompletionSource<string?>? Wait;
        public FocusIdentity? Current() => Identity;
        public Task<string?> ElementAsync(FocusIdentity identity)
        {
            if (MoveDuringCheck) Identity = null;
            return Wait?.Task ?? Task.FromResult(Element);
        }
        public bool ModifiersDown() => Busy;
        public uint Send(UnicodeInput[] events) { Sent.Add(events); return Result ?? (uint)events.Length; }
    }

    private static async Task Insertion()
    {
        var fixture = new InsertionFixture();
        var original = fixture.Identity!.Value;
        var target = TextInsertion.Capture(fixture);
        const string text = "Лето ☀️ 𐐷";
        Task<string?> Paste(string content = text) => TextInsertion.InsertAsync(fixture, target, content, default);
        Check(Marshal.SizeOf<UnicodeInput>() == (IntPtr.Size == 8 ? 40 : 28), "INPUT stride");
        Check(await Paste() == null, "insert Unicode");
        Check(await Paste() != null && fixture.Sent.Count == 1, "window target can only be used once");
        target = TextInsertion.Capture(fixture);
        var events = fixture.Sent.Single();
        Check(events.Length == text.Length * 2, "UTF-16 pairs");
        var bytes = MemoryMarshal.AsBytes(events.AsSpan());
        int stride = Marshal.SizeOf<UnicodeInput>();
        Check(bytes.Length == events.Length * stride, "blittable SendInput records");
        for (int i = 0; i < events.Length; i++)
        {
            Check(events[i].Type == 1 && events[i].Data.Key.VirtualKey == 0 && events[i].Data.Key.ScanCode == text[i / 2]
                && events[i].Data.Key.Flags == (i % 2 == 0 ? 4u : 6u), "no extra keystrokes");
            var keyboard = bytes[(i * stride + IntPtr.Size)..];
            Check(BitConverter.ToUInt16(keyboard[2..]) == text[i / 2] &&
                BitConverter.ToUInt32(keyboard[4..]) == (i % 2 == 0 ? 4u : 6u), "native UTF-16 SendInput layout");
        }
        foreach (var invalid in new[] { "abc\t", "abc\n", "abc\r", "x\u001B", "\uD800", new string('x', 4097) })
            Check(await Paste(invalid) != null, "avoid control keys and unsafe batches");
        fixture.Identity = original with { ClipboardVersion = 8 };
        Check((await Paste())?.Contains("Буфер обмена") == true, "clipboard conflict");
        fixture.Identity = original;
        target = TextInsertion.Capture(fixture);
        fixture.Identity = original with { Control = 2 };
        Check(await Paste() != null, "window changed");
        fixture.Identity = original;
        target = TextInsertion.Capture(fixture);
        fixture.Element = "other field";
        Check(await Paste() != null, "same HWND, different field");
        fixture.Element = "field";
        target = TextInsertion.Capture(fixture);
        fixture.Element = null;
        Check(await Paste() != null, "secure field");
        fixture.Element = "field";
        target = TextInsertion.Capture(fixture);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        target!.Observe(original with { Window = 9 }, now);
        target.Observe(original, now + 5);
        Check(await Paste() != null, "switching back does not revive revoked focus");
        target = TextInsertion.Capture(fixture);
        target!.Observe(original, now + 20_000);
        Check(await Paste() != null, "no insertion on resume");
        target = TextInsertion.Capture(fixture);
        fixture.Wait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Paste();
        target!.Revoke("Esc");
        fixture.Wait.SetResult("field");
        Check(await pending == "Esc" && fixture.Sent.Count == 1, "cancel during asynchronous focus verification");
        fixture.Wait = null;
        target = TextInsertion.Capture(fixture);
        fixture.MoveDuringCheck = true;
        Check(await Paste() != null && fixture.Sent.Count == 1, "focus moved during UI automation");
        fixture.MoveDuringCheck = false;
        fixture.Identity = original;
        target = TextInsertion.Capture(fixture);
        fixture.Result = 1;
        Check(await Paste() != null && fixture.Sent.Count == 2, "partial sends never retried");
        fixture.Busy = true;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try { await TextInsertion.InsertAsync(fixture, target, text, cts.Token); throw new InvalidOperationException("cancel"); }
        catch (OperationCanceledException) { }
        Check(fixture.Sent.Count == 2, "no send after cancel");
    }
}
