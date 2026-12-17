using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static Fari.StudioVisuals;

namespace Fari;

internal static class StudioFlyouts
{
    internal static Button Option(string title, string id, Action choose, bool selected = false)
    {
        var option = ActionButton(title, id, choose, quiet: true);
        option.HorizontalAlignment = HorizontalAlignment.Stretch;
        option.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        option.Padding = new Thickness(8, 5);
        var row = GridOf("*,20");
        row.Put(Txt(title, 13, selected ? Theme.Accent : Theme.Ink));
        if (selected) row.Put(Icon(Symbol.Check, Theme.Accent), 1);
        option.Content = row;
        ToolTip.SetTip(option, title);
        return option;
    }

    internal static void Prompt(Control anchor, string title, string accept, Action<string> commit)
    {
        var field = Identify(new TextBox { MaxLength = 100, Watermark = "Название" }, "studio.name", title);
        Flyout? dialog = null;
        void Save()
        {
            if (string.IsNullOrWhiteSpace(field.Text)) return;
            string name = field.Text.Trim();
            dialog?.Hide();
            commit(name);
        }
        var submit = ActionButton(accept, "studio.submit", Save, primary: true);
        submit.IsEnabled = false;
        field.TextChanged += (_, _) => submit.IsEnabled = !string.IsNullOrWhiteSpace(field.Text);
        field.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Save(); } };
        var body = Stack(12, Txt(title, 15, bold: true), field, submit);
        body.Width = 283;
        dialog = ShowFlyout(anchor, body);
        Dispatcher.UIThread.Post(() => field.Focus(), DispatcherPriority.Loaded);
    }

    internal static void Confirm(Control anchor, string title, string detail, string accept, Action commit)
    {
        Flyout? dialog = null;
        var body = Stack(12, Txt(title, 14, bold: true), Note(detail, 13),
            Row(8, ActionButton("Отмена", "studio.cancel", () => dialog?.Hide()),
                ActionButton(accept, "studio.confirm", () => { dialog?.Hide(); commit(); }, primary: true)));
        body.Width = 325;
        dialog = ShowFlyout(anchor, body);
    }

    internal static void Sources(Control anchor, StudioSession session, Guid? replaceMic = null)
    {
        var search = Identify(new TextBox(), "studio.source.search", "Поиск источника");
        var hint = Note("");
        var options = Stack(1);
        var scroll = Scroll(options);
        scroll.MaxHeight = 282;
        Flyout? popup = null;
        void Update()
        {
            options.Children.Clear();
            var devices = session.Host.Devices;
            var current = session.Profile;
            search.Watermark = replaceMic.HasValue ? "Микрофон"
                : devices.ProcessLoopback ? "Микрофон или приложение" : "Микрофон или звук компьютера";
            hint.Text = replaceMic.HasValue ? "Выключение микрофона в звонке не выключает его в Fari."
                : devices.ProcessLoopback
                    ? "Браузер может передавать звук нескольких вкладок. Микрофон Fari работает независимо от звонка."
                    : StudioRouting.RequiresApps;
            void Add(RecorderSource input)
            {
                if (!input.Name.Contains(search.Text?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)) return;
                var reason = StudioRouting.CanAdd(current, devices, input, replaceMic);
                var option = Option(input.Name, $"studio.source.{input.Kind}.{input.Uid}", () =>
                {
                    if (StudioRouting.CanAdd(session.Profile, session.Host.Devices, input, replaceMic) is { } why)
                    {
                        popup?.Hide();
                        session.ShowError(why);
                        return;
                    }
                    popup?.Hide();
                    if (replaceMic is Guid id)
                        session.Edit(id, s => { s.Uid = input.Uid; s.Name = input.Name; });
                    else session.Edit(p => p.Sources.Add(input));
                }, reason == StudioRouting.AlreadyConnected);
                option.IsEnabled = reason == null;
                if (reason != null) ToolTip.SetTip(option, reason);
                options.Children.Add(option);
                if (reason != null && reason != StudioRouting.AlreadyConnected) options.Children.Add(Note(reason));
            }
            Add(RecorderSource.Mic());
            if (string.IsNullOrWhiteSpace(search.Text) && devices.Inputs.FirstOrDefault(m => m.IsDefault) is { } systemInput)
            {
                var currentName = Note("Сейчас в Windows · " + systemInput.Name);
                currentName.Margin = new Thickness(8, 0, 5, 6);
                options.Children.Add(currentName);
            }
            foreach (var mic in devices.Inputs) Add(RecorderSource.Mic(mic.Uid, mic.Name));
            if (!replaceMic.HasValue)
            {
                Add(RecorderSource.System);
                if (devices.ProcessLoopback)
                    foreach (var app in devices.Applications.DistinctBy(a => a.Uid, StringComparer.OrdinalIgnoreCase))
                        Add(RecorderSource.App(app.Uid, app.Name));
            }
            if (options.Children.Count == 0) options.Children.Add(Note("Нет подходящих источников"));
            scroll.Offset = default;
        }
        async Task Refresh()
        {
            await session.Run(session.Host.RefreshDevicesAsync);
            Update();
        }
        var refresh = IconButton(Symbol.Reset, "Обновить список", "studio.refresh", () => _ = Refresh());
        var header = GridOf("*,32", space: 6);
        header.Put(search);
        header.Put(refresh, 1);
        var content = Stack(10, header, scroll, hint);
        if (replaceMic is Guid id)
        {
            content.Children.Add(Rule());
            content.Children.Add(Option("Убрать микрофон", "studio.input.remove", () =>
            {
                popup?.Hide();
                session.Edit(p => p.Sources.RemoveAll(s => s.Id == id));
            }));
        }
        content.Width = 325;
        search.TextChanged += (_, _) => Update();
        Update();
        popup = ShowFlyout(anchor, content);
        Dispatcher.UIThread.Post(() => search.Focus(), DispatcherPriority.Loaded);
        _ = Refresh();
    }

    internal static void Connect(Control anchor, StudioSession session, Guid id, StudioPort port)
    {
        if (session.Source(id) is not { } input || session.Locked) return;
        string? blocked = StudioRouting.CanToggle(session.Profile, session.Host.Devices, id, port);
        if (blocked != null) { session.ShowError(blocked); return; }
        if (port.Confirmation(input) is { } message)
        {
            Confirm(anchor, $"Подключить «{port.Name}»?", message, "Подключить", () =>
            {
                if (session.Source(id) is { } current && !port.Connected(current)) session.Toggle(id, port);
            });
        }
        else session.Toggle(id, port);
    }

    internal static void Outputs(Control anchor, StudioSession session, Guid id)
    {
        if (session.Source(id) is not { } source) return;
        var items = Stack(2);
        Flyout? popup = null;
        string? group = null;
        foreach (var port in StudioRouting.Ports(session.Profile, session.Host.Devices).Where(p => p.Bus == StudioBus.Device)
                     .OrderBy(p => p.Missing).ThenByDescending(p => p.IsVirtual))
        {
            if (port.Missing && !port.Connected(source)) continue;
            string section = port.Missing ? "Отключенные устройства" : port.IsVirtual ? "Виртуальные кабели" : "Устройства Windows";
            if (group != section)
            {
                group = section;
                var heading = Txt(section, 12, Theme.Secondary, true);
                heading.Margin = new Thickness(8, 7, 0, 3);
                items.Children.Add(heading);
            }
            var reason = StudioRouting.CanToggle(session.Profile, session.Host.Devices, id, port);
            var option = Option(port.Name, $"studio.output.{port.Key}", () =>
            {
                popup?.Hide();
                Dispatcher.UIThread.Post(() => Connect(anchor, session, id, port));
            }, port.Connected(source));
            option.IsEnabled = reason == null;
            ToolTip.SetTip(option, reason ?? port.Description);
            items.Children.Add(option);
            if (reason != null) items.Children.Add(Note(reason));
        }
        if (items.Children.Count == 0) items.Children.Add(Note("Выходы не найдены"));
        var scroll = Scroll(items);
        scroll.MaxHeight = 265;
        var content = Stack(9, Txt("Дополнительные выходы", 14, bold: true), scroll,
            Note("Обычный выход Windows продолжит воспроизведение. Fari передает копию звука."));
        content.Width = 295;
        popup = ShowFlyout(anchor, content);
    }

    internal static void SourceActions(Control anchor, StudioSession session, Guid id)
    {
        if (session.Source(id) is not { } source) return;
        Flyout? popup = null;
        var items = Stack(2);
        items.Width = 260;
        foreach (var port in StudioRouting.Ports(session.Profile, session.Host.Devices).Take(2))
        {
            items.Children.Add(Option(port.Name, $"studio.toggle.{port.Key}", () =>
            {
                popup?.Hide();
                session.Toggle(id, port);
            }, port.Connected(source)));
        }
        if (source.Redirect)
        {
            items.Children.Add(Note("В Windows доступна только передача копии. Обычный выход продолжит работать."));
            items.Children.Add(Option("Передавать копию", "studio.copy", () =>
            {
                popup?.Hide();
                session.Edit(id, s => s.Redirect = false);
            }));
        }
        items.Children.Add(Option("Вывод звука…", "studio.outputs", () =>
        {
            popup?.Hide();
            Dispatcher.UIThread.Post(() => Outputs(anchor, session, id));
        }));
        if (session.Status.Phase != RecordingPhase.Idle)
            items.Children.Add(Option("Переподключить", "studio.retry", () =>
            {
                popup?.Hide();
                _ = session.Run(() => session.Host.RetryAsync(id));
            }));
        items.Children.Add(Rule());
        items.Children.Add(Option("Убрать источник", "studio.remove", () =>
        {
            popup?.Hide();
            session.Edit(profile => profile.Sources.RemoveAll(s => s.Id == id));
        }));
        popup = ShowFlyout(anchor, items);
    }
}
