using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static Fari.StudioVisuals;

namespace Fari;

public sealed class AutomationWindow : Window
{
    private readonly IAutomationHost host;
    private readonly AutomationSettings draft;
    private readonly Dictionary<Guid, (DateTime Next, bool Enabled)> initial;
    private readonly HashSet<Guid> edited = [];
    private readonly ContentControl page = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ContentControl navigation = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock notice = Note("");
    private readonly Button apply;
    private readonly Button cancel;
    private int section;
    private Action? finishEditor;

    public AutomationWindow(IAutomationHost host)
    {
        this.host = host;
        draft = host.Automation.DeepCopy();
        initial = draft.Schedules.DistinctBy(x => x.Id).ToDictionary(x => x.Id, x => (x.NextLocal, x.Enabled));
        Title = "Автоматизация";
        Width = 660;
        Height = 624;
        MinWidth = 590;
        MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Fari.Theme.Base;
        Foreground = Fari.Theme.Ink;
        var grid = GridOf("*", "Auto,Auto,*,Auto", 14);
        grid.Margin = new Thickness(22, 18, 22, 16);
        grid.Put(Txt(Title, 21, Fari.Theme.Ink, true));
        grid.Put(navigation, row: 1);
        grid.Put(page, row: 2);
        var footer = GridOf("*,Auto,Auto", space: 10);
        notice.Foreground = Fari.Theme.Error;
        notice.IsVisible = false;
        footer.Put(Identify(notice, "automation.notice", "Настройки автоматизации"));
        cancel = footer.Put(ActionButton("Отмена", "automation.cancel", Cancel, quiet: true), 1);
        apply = footer.Put(ActionButton("Сохранить", "automation.save", Save, primary: true), 2);
        grid.Put(footer, row: 3);
        Content = grid;
        KeyDown += (_, e) =>
        {
            if (!e.Handled && e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; Cancel(); }
        };
        ShowSection(0);
    }

    private void Notice(string? message = null)
    {
        notice.IsVisible = !string.IsNullOrEmpty(message);
        notice.Text = message;
        AutomationProperties.SetName(notice, message ?? "Настройки автоматизации");
    }

    private void Cancel()
    {
        if (finishEditor != null) ShowSection(section);
        else Close();
    }

    private void Save()
    {
        if (finishEditor != null) { finishEditor(); return; }
        if (ShortcutCatalog.Validate(draft.Hotkeys).FirstOrDefault() is { } problem)
        {
            ShowSection(0);
            Notice(problem);
            return;
        }
        // A schedule can fire in the background while this dialog is open.
        // Preserve the host's advanced date and never re-arm a consumed one-shot.
        foreach (var scheduled in draft.Schedules)
        {
            if (!edited.Contains(scheduled.Id) && initial.TryGetValue(scheduled.Id, out var initialValue)
                && host.Automation.Schedules.FirstOrDefault(x => x.Id == scheduled.Id) is { } live)
            {
                scheduled.NextLocal = live.NextLocal;
                if (scheduled.Enabled == initialValue.Enabled) scheduled.Enabled = live.Enabled;
            }
            if (scheduled.Enabled && (scheduled.NextLocal <= DateTime.Now || RuleValidation.Schedule(scheduled) != null))
            {
                ShowSection(2);
                Notice("Проверь время и схему записи в расписании.");
                return;
            }
        }
        foreach (var rule in draft.Calls)
        {
            if (rule.Enabled && RuleValidation.Call(rule) is { } message)
            {
                ShowSection(1);
                Notice(message);
                return;
            }
        }
        var errors = host.SaveAutomation(draft.DeepCopy());
        if (errors.Count == 0) { Close(); return; }
        draft.RegisterProtocol = host.Automation.RegisterProtocol;
        draft.LaunchAtLogin = host.Automation.LaunchAtLogin;
        ShowSection(section);
        Notice(errors[0]);
    }

    private void ShowSection(int index)
    {
        Notice();
        section = index;
        finishEditor = null;
        navigation.IsVisible = true;
        navigation.Content = Segments("automation.tabs", ["Клавиши", "Звонки", "Расписание", "Windows"], section, ShowSection);
        apply.Content = Txt("Сохранить", 14, Fari.Theme.OnAccent, true);
        AutomationProperties.SetName(apply, "Сохранить");
        cancel.Content = Txt("Отмена");
        page.Content = Scroll(index switch { 0 => Shortcuts(), 1 => Calls(), 2 => Schedules(), _ => SystemSettings() });
    }

    private void Edit(Control editor, Action done)
    {
        Notice();
        finishEditor = done;
        navigation.IsVisible = false;
        apply.Content = Txt("Готово", 14, Fari.Theme.OnAccent, true);
        AutomationProperties.SetName(apply, "Готово");
        page.Content = Scroll(editor);
    }

    private Control Shortcuts()
    {
        var top = GridOf("*,268", space: 8);
        top.Put(Txt("Запуск диктовки", 14, bold: true));
        var mode = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        void Mode(int index)
        {
            draft.HoldToDictate = index == 0;
            mode.Content = Segments("automation.mode", ["Удержание", "Переключение"], index, Mode);
        }
        Mode(draft.HoldToDictate ? 0 : 1);
        top.Put(mode, 1);
        var list = Stack(8, top, Rule());
        foreach (var (command, name) in ShortcutCatalog.Names)
        {
            var current = draft.Hotkeys.GetValueOrDefault(command);
            var defaultKey = command switch
            {
                PlatformCommand.DictateToggle => 0x20, PlatformCommand.Bookmark => 'B', PlatformCommand.Pause => 'P',
                PlatformCommand.MuteMic => 'M', PlatformCommand.Buffer => 'F', PlatformCommand.SaveBuffer => 'S',
                PlatformCommand.Stop => 'T', _ => 'R'
            };
            var row = GridOf("*,174,94", space: 8);
            var label = Txt(name);
            label.TextWrapping = TextWrapping.Wrap;
            label.MaxLines = 2;
            row.Put(label);
            var mods = row.Put(Choice("automation.mods." + command, name + ", модификаторы",
                ["Нет", .. ShortcutCatalog.Modifiers.Select(ShortcutCatalog.ModifierLabel)],
                current == null ? 0 : Array.IndexOf(ShortcutCatalog.Modifiers, current.Modifiers) + 1), 1);
            var key = row.Put(Choice("automation.key." + command, name + ", клавиша",
                ShortcutCatalog.Keys.Select(ShortcutCatalog.Key).ToArray(),
                Math.Max(0, Array.IndexOf(ShortcutCatalog.Keys, current?.VirtualKey ?? defaultKey))), 2);
            void Layout()
            {
                key.IsVisible = mods.SelectedIndex > 0;
                Grid.SetColumnSpan(mods, key.IsVisible ? 1 : 2);
            }
            Layout();
            void Update()
            {
                Layout();
                if (!key.IsVisible) draft.Hotkeys.Remove(command);
                else if (key.SelectedIndex >= 0)
                    draft.Hotkeys[command] = new(ShortcutCatalog.Modifiers[mods.SelectedIndex - 1], ShortcutCatalog.Keys[key.SelectedIndex]);
                Notice(ShortcutCatalog.Validate(draft.Hotkeys).FirstOrDefault());
            }
            mods.SelectionChanged += (_, _) => Update();
            key.SelectionChanged += (_, _) => Update();
            list.Children.Add(row);
        }
        return Stack(12, Surface(list),
            Note("Сочетания работают во всех приложениях. Esc отменяет вставку. Выбери «Нет», чтобы освободить сочетание."));
    }

    private Control Calls()
    {
        var list = Stack(12, Intro("Обнаружение звонков", "Добавить", "addCall", () => EditCall(null)),
            Note("Fari предложит запись, когда выбранное приложение одновременно использует микрофон и выводит звук. В браузере это может быть любая вкладка. Автозапись включается отдельно для каждого приложения."));
        if (!host.Devices.ProcessLoopback)
            list.Children.Add(Note("Для записи отдельных приложений нужна Windows со сборкой 20348 или новее."));
        foreach (var rule in draft.Calls)
        {
            var enabled = Toggle(rule.Name, "automation.call." + draft.Calls.IndexOf(rule), rule.Enabled, value => rule.Enabled = value);
            list.Children.Add(Item(enabled, (rule.Automatic ? "Записывать сразу" : "Сначала спросить") + " · " + ProfileName(rule.Profile),
                "call." + draft.Calls.IndexOf(rule), () => EditCall(rule), () => { draft.Calls.Remove(rule); ShowSection(1); }));
        }
        return list;
    }

    private void EditCall(CallRule? existing)
    {
        var apps = host.Devices.Applications.DistinctBy(x => x.Uid, StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x.Name).ToList();
        if (existing != null && !apps.Any(a => a.Uid.Equals(existing.Uid, StringComparison.OrdinalIgnoreCase)))
            apps.Add(new(existing.Uid, existing.Name, 0));
        if (apps.Count == 0) { Notice("Запусти приложение для звонков и попробуй снова."); return; }
        var selected = existing == null ? -1 : apps.FindIndex(x => x.Uid.Equals(existing.Uid, StringComparison.OrdinalIgnoreCase));
        var app = Choice("automation.call.app", "Приложение", apps.Select(x => x.Name).ToArray(), selected);
        app.PlaceholderText = "Выбери приложение";
        // An explicit call-only option derives its microphone from an already
        // enabled conversation track. Never unmute a disabled microphone or
        // capture system audio just because an application was selected.
        var conversation = host.Profiles.FirstOrDefault(x => x.Mode == RecorderMode.Conversation);
        var mic = conversation?.Sources.FirstOrDefault(x => x.Kind == RecorderSourceKind.Microphone && x.Record && !x.Muted);
        RecorderProfile? direct = null;
        if (mic != null && conversation != null)
        {
            var copy = mic.DeepCopy();
            copy.OutputUids.Clear();
            copy.Redirect = false;
            direct = conversation.DeepCopy() with
            {
                Id = Guid.NewGuid(), Name = "Микрофон и выбранное приложение", Sources = [copy]
            };
        }
        var profile = ProfilePicker(existing?.Profile, out var getProfile, direct);
        var automatic = existing?.Automatic ?? false;
        var auto = Toggle("Начинать запись без подтверждения", "automation.call.auto", automatic, value => automatic = value);
        var editor = Stack(14, Surface(Stack(12, Txt("Звонок", 15, bold: true), Field("Приложение", app), profile, Rule(), auto)),
            Note("Подойдет схема с микрофоном и выбранным приложением. Для автозаписи отключи остальные источники. Запись завершится, если приложение не использует микрофон 30 секунд."));
        Edit(editor, () =>
        {
            if (app.SelectedIndex < 0) { Notice("Выбери приложение."); return; }
            var choice = apps[app.SelectedIndex];
            if (draft.Calls.Any(x => !ReferenceEquals(x, existing) && x.Uid.Equals(choice.Uid, StringComparison.OrdinalIgnoreCase)))
            { Notice("Для этого приложения уже есть правило."); return; }
            if (getProfile() is not { } snapshot) { Notice("Выбери схему записи."); return; }
            var frozen = snapshot.DeepCopy();
            if (ReferenceEquals(snapshot, direct))
            {
                frozen.Name = "Разговор в " + choice.Name;
                frozen.Sources.Add(RecorderSource.App(choice.Uid, choice.Name));
            }
            var rule = new CallRule { Uid = choice.Uid, Name = choice.Name, Enabled = existing?.Enabled ?? true,
                Automatic = automatic, Profile = frozen };
            if (RuleValidation.Call(rule) is { } issue) { Notice(issue); return; }
            if (existing == null) draft.Calls.Add(rule); else draft.Calls[draft.Calls.IndexOf(existing)] = rule;
            ShowSection(1);
        });
    }

    private Control Schedules()
    {
        var list = Stack(12, Intro("Запись по времени", "Добавить", "addSchedule", () => EditSchedule(null)),
            Note("Время местное. Fari должна быть запущена, а компьютер включен. Пропущенные записи не начинаются после пробуждения."));
        foreach (var rule in draft.Schedules.OrderBy(x => x.NextLocal))
        {
            var title = $"{rule.NextLocal:dd.MM.yyyy  HH:mm}  ·  {rule.Minutes} мин";
            var enabled = Toggle(title, "automation.time." + rule.Id, rule.Enabled, value => rule.Enabled = value);
            list.Children.Add(Item(enabled, RepeatLabel(rule.Repeat) + " · " + ProfileName(rule.Profile), "schedule." + rule.Id,
                () => EditSchedule(rule), () => { draft.Schedules.Remove(rule); ShowSection(2); }));
        }
        return list;
    }

    private void EditSchedule(ScheduleRule? existing)
    {
        var start = existing?.NextLocal ?? DateTime.Now.AddMinutes(10);
        var date = Identify(new CalendarDatePicker
        {
            SelectedDate = start.Date, DisplayDate = start.Date, HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedDateFormat = CalendarDatePickerFormat.Custom, CustomDateFormatString = "dd.MM.yyyy"
        }, "automation.date", "Дата начала");
        var time = Identify(new TimePicker
        {
            SelectedTime = new TimeSpan(start.Hour, start.Minute, 0), ClockIdentifier = "24HourClock",
            HorizontalAlignment = HorizontalAlignment.Stretch
        }, "automation.time", "Время начала");
        var minutes = Identify(new NumericUpDown
        {
            Minimum = 1, Maximum = 1440, Increment = 1, Value = existing?.Minutes ?? 60, FormatString = "0",
            HorizontalAlignment = HorizontalAlignment.Stretch
        }, "automation.minutes", "Длительность в минутах");
        var repeat = Choice("automation.repeat", "Повторять", Enum.GetValues<ScheduleRepeat>().Select(RepeatLabel).ToArray(),
            (int)(existing?.Repeat ?? ScheduleRepeat.Once));
        var grid = GridOf("*,*", "Auto,Auto", 14);
        grid.Put(Field("Дата", date));
        grid.Put(Field("Время", time), 1);
        grid.Put(Field("Длительность, мин", minutes), 0, 1);
        grid.Put(Field("Повторять", repeat), 1, 1);
        var profile = ProfilePicker(existing?.Profile, out var getProfile);
        Edit(Stack(14, Surface(Stack(14, Txt("Автоматический запуск", 15, bold: true), grid, profile)),
            Note("Запись начнется без подтверждения. Сохраняется копия схемы со всеми ее дорожками и настройками.")), () =>
        {
            if (date.SelectedDate == null || time.SelectedTime == null || minutes.Value == null || repeat.SelectedIndex < 0)
            { Notice("Укажи дату, время и длительность."); return; }
            var next = DateTime.SpecifyKind(date.SelectedDate.Value.Date + time.SelectedTime.Value, DateTimeKind.Unspecified);
            if (next <= DateTime.Now || TimeZoneInfo.Local.IsInvalidTime(next))
            { Notice("Выбери доступное время в будущем."); return; }
            if (getProfile() is not { } snapshot) { Notice("Выбери схему записи."); return; }
            var rule = new ScheduleRule { Id = existing?.Id ?? Guid.NewGuid(), NextLocal = next,
                Minutes = (int)minutes.Value.Value, Repeat = (ScheduleRepeat)repeat.SelectedIndex,
                Enabled = existing?.Enabled ?? true, Profile = snapshot.DeepCopy() };
            if (RuleValidation.Schedule(rule) is { } issue) { Notice(issue); return; }
            if (existing == null) draft.Schedules.Add(rule); else draft.Schedules[draft.Schedules.IndexOf(existing)] = rule;
            edited.Add(rule.Id);
            ShowSection(2);
        });
    }

    private Control ProfilePicker(RecorderProfile? saved, out Func<RecorderProfile?> selected, RecorderProfile? direct = null)
    {
        var choices = host.Profiles.ToList();
        if (direct != null) choices.Insert(0, direct);
        if (saved != null) choices.Insert(0, saved);
        var picker = Choice("automation.profile", "Схема записи",
            choices.Select(x => (ReferenceEquals(saved, x) ? "Сохраненная · " : "") + ProfileName(x)).ToArray(), choices.Count == 0 ? -1 : 0);
        picker.PlaceholderText = "Выбери схему";
        RecorderProfile? Current() => choices.ElementAtOrDefault(picker.SelectedIndex);
        selected = Current;
        var detail = Note("");
        void Refresh()
        {
            var tracks = Current()?.Sources.Where(s => s.Record && !s.Muted).Select(s => s.Name).ToList();
            if (direct != null && ReferenceEquals(Current(), direct)) tracks?.Add("Звук приложения");
            detail.Text = tracks?.Count > 0 ? string.Join("  ·  ", tracks) : "Нет включенных дорожек.";
        }
        Refresh();
        picker.SelectionChanged += (_, _) => Refresh();
        return Stack(6, Field("Схема записи", picker), detail);
    }

    private static string ProfileName(RecorderProfile profile) =>
        string.IsNullOrWhiteSpace(profile.Name) ? "Текущая схема" : profile.Name;
    private static string RepeatLabel(ScheduleRepeat repeat) => repeat switch
    {
        ScheduleRepeat.Daily => "Каждый день", ScheduleRepeat.Weekly => "Каждую неделю", _ => "Один раз"
    };

    private Control SystemSettings() => Stack(12, Surface(Stack(10,
        Toggle("Открывать Fari при входе в Windows", "automation.login", draft.LaunchAtLogin, value => draft.LaunchAtLogin = value),
        Note("Fari запустится в фоне для диктовки и работы расписания."), Rule(),
        Toggle("Открывать ссылки fari:// в Fari", "automation.protocol", draft.RegisterProtocol, value => draft.RegisterProtocol = value),
        Note("Ссылка откроет нужное место локальной записи. Настройка действует только для текущего пользователя."))));

    private static Grid Intro(string title, string action, string id, Action add)
    {
        var row = GridOf("*,Auto");
        row.Put(Txt(title, 15, bold: true));
        row.Put(ActionButton(action, "automation." + id, add, Symbol.Add), 1);
        return row;
    }

    private static Control Item(CheckBox enabled, string description, string id, Action edit, Action remove)
    {
        var line = GridOf("*,Auto,Auto", space: 8);
        line.Put(Stack(1, enabled, Note(description)));
        line.Put(ActionButton("Изменить", "automation.edit." + id, edit, quiet: true), 1);
        line.Put(IconButton(Symbol.Close, "Удалить правило", "automation.remove." + id, remove), 2);
        return Surface(line, 12);
    }

    private static ComboBox Choice(string id, string name, string[] choices, int index) => Identify(new ComboBox
    {
        ItemsSource = choices, SelectedIndex = index, HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch, MinWidth = 0, FontSize = 13, MaxDropDownHeight = 300,
        Foreground = Fari.Theme.Ink, Background = Fari.Theme.Raised, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8)
    }, id, name);

    private static CheckBox Toggle(string label, string id, bool initialValue, Action<bool> update)
    {
        var control = Identify(new CheckBox { Content = Txt(label, bold: true), IsChecked = initialValue }, id, label);
        control.IsCheckedChanged += (_, _) => update(control.IsChecked == true);
        return control;
    }

    private static StackPanel Field(string name, Control content) => Stack(5, Txt(name, 12, Fari.Theme.Secondary), content);
}
