using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using static Fari.StudioVisuals;

namespace Fari;

internal sealed partial class FilePane
{
    private Control Details(FileTranscript row)
    {
        string prefix = history ? "fari.transcripts." : "fari.files.";
        var grid = GridOf("*", "Auto,Auto,*,Auto", compact ? 9 : 15);
        var heading = grid.Put(GridOf("Auto,*,Auto", "Auto", 6));
        if (narrow) heading.Put(IconButton(Symbol.Return, "К списку", prefix + "back", Back));
        var title = Txt(row.Name, compact ? 16 : 20, Fari.Theme.Ink, true);
        ToolTip.SetTip(title, row.Name);
        var subtitle = Txt((history ? Date(row) : row.Status) + "  ·  " + ModelName(row.Model),
            compact ? 12 : 13, Fari.Theme.Secondary);
        heading.Put(Stack(4, title, subtitle), 1);
        heading.Put(PopupButton("Действия", prefix + "menu", button => Menu(button, row), Symbol.Menu), 2)
            .Content = Icon(Symbol.Menu, Fari.Theme.Secondary, 20);

        if (!row.Ready)
        {
            grid.Put(Rule(), 0, 1);
            var icon = Icon(row.Active ? Symbol.Wave : row.Phase == FilePhase.Cancelled ? Symbol.Stop : Symbol.Warning,
                row.Active || row.Phase == FilePhase.Cancelled ? Fari.Theme.Accent : Fari.Theme.Error, 30);
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            var message = Note(row.Error ?? (row.Phase switch {
                FilePhase.Running => workspace.Cancelling ? "Останавливаю…" : "Распознаю речь",
                FilePhase.Waiting => workspace.Paused ? "Очередь на паузе" : "Файл ждет своей очереди",
                FilePhase.Interrupted => "Задание было прервано.",
                _ => "Расшифровка остановлена."
            }), 14);
            message.TextAlignment = TextAlignment.Center;
            message.MaxLines = 5;
            if (row.Error != null) ToolTip.SetTip(message, row.Error);
            var status = Stack(14, icon, message);
            status.VerticalAlignment = VerticalAlignment.Center;
            status.HorizontalAlignment = HorizontalAlignment.Center;
            status.MaxWidth = 490;
            if (row.Phase == FilePhase.Running)
            {
                progressBar = Identify(new ProgressBar { Maximum = 1, MinWidth = 230, Height = 5,
                    Value = workspace.Progress, Foreground = Fari.Theme.Accent }, prefix + "progress", "Ход расшифровки");
                status.Children.Add(progressBar);
            }
            if (row.Active)
            {
                var cancel = ActionButton("Отменить", prefix + "cancel", () => workspace.Cancel(row.Id), Symbol.Stop);
                cancel.HorizontalAlignment = HorizontalAlignment.Center;
                cancel.IsEnabled = row.Phase != FilePhase.Running || !workspace.Cancelling;
                status.Children.Add(cancel);
            }
            else
            {
                var retry = ActionButton("Повторить", prefix + "retry", () => workspace.Retry(row.Id), Symbol.Reset);
                retry.HorizontalAlignment = HorizontalAlignment.Center;
                status.Children.Add(retry);
                if (!row.Dictation)
                {
                    var replace = ActionButton("Выбрать другой файл…", prefix + "replace",
                        () => _ = Pick(row.Id), quiet: true, tint: Fari.Theme.Accent);
                    replace.HorizontalAlignment = HorizontalAlignment.Center;
                    status.Children.Add(replace);
                }
            }
            grid.Put(new ScrollViewer { Content = status, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, 0, 2);
            return grid;
        }

        var modes = grid.Put(GridOf("*,Auto", "Auto", 8), 0, 1);
        bool hasTiming = row.Phrases.Length > 0;
        var choices = new List<string> { "Исходный" };
        if (hasTiming) choices.Add("Таймкоды");
        if (row.Revision != null) choices.Add("Обработанный");
        if (choices.Count > 1)
        {
            var switcher = Segments(prefix + "version", choices, edited ? choices.Count - 1 : timed ? 1 : 0, index =>
            {
                timed = hasTiming && index == 1;
                edited = index != 0 && !timed;
                Select(row);
            });
            switcher.HorizontalAlignment = HorizontalAlignment.Left;
            modes.Put(switcher);
        }
        else modes.Put(Rule());
        if (workspace.EditText != null)
        {
            bool busy = workspace.Editing == row.Id;
            var action = IconButton(busy ? Symbol.Stop : Symbol.Sliders, busy ? "Отменить обработку" : "Обработать исходный текст",
                prefix + "style", () => { if (busy) workspace.Cancel(row.Id); else _ = workspace.EditAsync(row.Id); }, Fari.Theme.Accent);
            action.IsEnabled = busy || workspace.Editing == null;
            modes.Put(action, 1);
        }
        var body = grid.Put(GridOf("*", "Auto,*", 5), 0, 2);
        if (!string.IsNullOrEmpty(row.Error))
        {
            var warning = Note(row.Error);
            warning.Foreground = Fari.Theme.Error;
            body.Put(warning);
        }
        if (timed && hasTiming) body.Put(Timeline(row, prefix), 0, 1);
        else
        {
            var text = Identify(new SelectableTextBlock {
                Text = edited ? row.Revision : row.Text, TextWrapping = TextWrapping.Wrap, Foreground = Fari.Theme.Ink,
                FontSize = textSize, LineHeight = compact ? 22 : textSize * 1.55, SelectionBrush = Fari.Theme.Selection,
                Margin = new Thickness(0, 5, 10, 5)
            }, prefix + "text", "Текст расшифровки");
            body.Put(new ScrollViewer { Content = text, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 0, 1);
        }
        var footer = grid.Put(GridOf("Auto,Auto,*,Auto", "Auto", compact ? 7 : 12), 0, 3);
        Button? copy = null;
        copy = footer.Put(ActionButton("Скопировать", prefix + "copy", () => _ = Copy(copy!, row), Symbol.Text));
        footer.Put(PopupButton("Экспорт", prefix + "export", button => ExportMenu(button, row),
            Symbol.Down, Fari.Theme.Accent), 1);
        if (workspace.Listen != null)
        {
            canListen = !row.Dictation || row.Retained;
            listenButton = footer.Put(IconButton(Symbol.Resume, "Слушать с начала", prefix + "listen", () =>
            {
                if (workspace.StopListening != null && workspace.IsPlaying?.Invoke() == true)
                    workspace.StopListening();
                else if (canListen) Listen(row, 0);
                UpdateListen();
            }, Fari.Theme.Accent), 3);
            UpdateListen(force: true);
        }
        return grid;
    }

    private void UpdateListen(bool force = false)
    {
        if (listenButton == null) return;
        bool playing = workspace.StopListening != null && workspace.IsPlaying?.Invoke() == true;
        if (!force && playing == stoppingPlayback) return;
        stoppingPlayback = playing;
        listenButton.IsVisible = playing || canListen;
        var title = playing ? "Остановить воспроизведение" : "Слушать с начала";
        listenButton.Content = Icon(playing ? Symbol.Stop : Symbol.Resume, Fari.Theme.Accent);
        ToolTip.SetTip(listenButton, title);
        Avalonia.Automation.AutomationProperties.SetName(listenButton, title);
    }

    private static string ModelName(string key) => key switch
    {
        "tiny" => "tinyASR", "giga" => "GigaAM", _ => key
    };

    private ListBox Timeline(FileTranscript row, string prefix)
    {
        var timeline = Identify(NativeList(), prefix + "timeline", "Таймкоды расшифровки");
        bool canListen = workspace.Listen != null && (!row.Dictation || row.Retained);
        timeline.ItemTemplate = new FuncDataTemplate<RecorderPhrase>((phrase, _) =>
        {
            if (phrase == null) return null;
            var line = GridOf("Auto,*", "Auto", compact ? 7 : 12);
            string time = Clock(phrase.Start);
            Control tag;
            if (canListen)
            {
                var cue = ActionButton(time, prefix + "cue." + phrase.Id, () => Listen(row, phrase.Start),
                    quiet: true, tint: Fari.Theme.Accent);
                ToolTip.SetTip(cue, "Прослушать с " + time);
                tag = cue;
            }
            else tag = Txt(time, 13, Fari.Theme.Secondary);
            tag.VerticalAlignment = VerticalAlignment.Top;
            var text = Note(FileFormats.Caption(phrase), compact ? 14 : 15);
            text.Foreground = Fari.Theme.Ink;
            text.Margin = new Thickness(0, canListen ? 5 : 0, 5, 6);
            line.Put(tag);
            line.Put(text, 1);
            return line;
        });
        timeline.ItemsSource = row.Phrases;
        return timeline;
    }

    private void Listen(FileTranscript row, double seconds)
    {
        try { workspace.Listen?.Invoke(workspace.AudioPath(row), seconds); UpdateListen(); }
        catch (Exception ex) { workspace.Alert("Не удалось открыть оригинал. " + ex.Message); }
    }

    private void Menu(Button anchor, FileTranscript row)
    {
        var options = Stack(4);
        var flyout = new Flyout { Content = options };
        void Add(string label, string key, Action action)
        {
            var button = ActionButton(label, "fari.file." + key, () => { flyout.Hide(); action(); }, quiet: true);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            options.Children.Add(button);
        }
        if (row.Ready && workspace.EditText != null && workspace.Editing == null)
            Add("Обработать исходный текст", "style", () => _ = workspace.EditAsync(row.Id));
        if (row.Dictation && row.Audio != null && (!row.Ready || row.Retained))
            Add("Сохранить звук…", "audio", () => _ = SaveAudio(row));
        if (row.Active) Add("Отменить задание", "cancel", () => workspace.Cancel(row.Id));
        else if (workspace.Editing != row.Id)
        {
            if (!history) Add("Убрать из очереди", "remove", () => workspace.RemoveFromQueue(row.Id));
            else Add("Удалить из истории…", "delete", () => ConfirmDelete(anchor, row));
        }
        if (options.Children.Count == 0) options.Children.Add(Note("Идет обработка текста"));
        flyout.ShowAt(anchor);
    }

    private void ConfirmDelete(Button anchor, FileTranscript row)
    {
        var flyout = new Flyout();
        string warning = row.Dictation && row.Audio != null && (row.Retained || !row.Ready)
            ? "Удалить диктовку вместе с ее аудиозаписью?" : "Удалить расшифровку из истории?";
        var body = Stack(12, Note(warning, 14), Row(8,
            ActionButton("Отмена", "fari.file.keep", flyout.Hide),
            ActionButton("Удалить", "fari.file.confirm", () => { flyout.Hide(); workspace.Delete(row.Id); }, tint: Fari.Theme.Error)));
        body.MaxWidth = 300;
        flyout.Content = body;
        flyout.Opened += (_, _) => workspace.ConfirmingDeletion = true;
        flyout.Closed += (_, _) => workspace.ConfirmingDeletion = false;
        flyout.ShowAt(anchor);
    }

    private void ExportMenu(Button anchor, FileTranscript row)
    {
        var options = Stack(3);
        var flyout = new Flyout { Content = options };
        foreach (var format in Enum.GetValues<FileExportFormat>())
        {
            if ((edited || row.Phrases.Length == 0) && format is FileExportFormat.Srt or FileExportFormat.Vtt) continue;
            string label = format switch { FileExportFormat.Txt => "Текст (.txt)", FileExportFormat.Markdown => "Markdown (.md)",
                FileExportFormat.Json => "JSON", FileExportFormat.Srt => "Субтитры SRT", _ => "Субтитры WebVTT" };
            options.Children.Add(ActionButton(label, "fari.file." + format.Extension(), () =>
            {
                flyout.Hide(); _ = Save(row, format, edited, timed);
            }, quiet: true));
        }
        flyout.ShowAt(anchor);
    }

    private async Task Copy(Button button, FileTranscript row)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new IOException("Буфер обмена недоступен.");
            await clipboard.SetTextAsync(FileFormats.Render(row, FileExportFormat.Txt, edited, timed));
            var previous = button.Content;
            button.Content = Txt("Скопировано", 13, Fari.Theme.Accent);
            button.IsEnabled = false;
            await Task.Delay(1400);
            button.Content = previous;
            button.IsEnabled = true;
        }
        catch (Exception ex) { workspace.Alert(ex.Message); }
    }

    private async Task Pick(Guid? replace = null)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } picker) return;
            var picked = await picker.OpenFilePickerAsync(new FilePickerOpenOptions {
                Title = "Выбери аудио или видео", AllowMultiple = !replace.HasValue, FileTypeFilter = [
                    new FilePickerFileType("Аудио и видео") { Patterns = MediaTools.Extensions.Select(x => "*" + x).ToList() }
                ]
            });
            var local = picked.Select(x => x.TryGetLocalPath()).OfType<string>().ToArray();
            if (picked.Count != local.Length) workspace.Alert("Выбери локальные файлы.");
            if (replace is Guid id && local.Length > 0) workspace.Retry(id, local[0]);
            else
            {
                if (history && local.Length > 0) showRequested = true;
                workspace.Add(local);
            }
        }
        catch (Exception ex) { workspace.Alert("Не удалось добавить файл. " + ex.Message); }
    }

    private async Task<string?> Destination(string name, string extension)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanSave: true } picker) return null;
        string stem = Path.GetFileNameWithoutExtension(name);
        string suffix = "." + extension;
        var target = await picker.SaveFilePickerAsync(new FilePickerSaveOptions {
            Title = "Сохранить", SuggestedFileName = stem + suffix, DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(extension.ToUpperInvariant()) { Patterns = ["*" + suffix] }]
        });
        if (target == null) return null;
        string path = target.TryGetLocalPath() ?? throw new IOException("Укажи локальную папку.");
        if (!Path.HasExtension(path)) path += suffix;
        return path;
    }

    private async Task Save(FileTranscript row, FileExportFormat format, bool revision, bool withTime)
    {
        try
        {
            var target = await Destination(row.Name, format.Extension());
            if (target != null) await workspace.SaveAsync(target, row, format, revision, withTime);
        }
        catch (Exception ex) { workspace.Alert("Не удалось сохранить текст. " + ex.Message); }
    }

    private async Task SaveAudio(FileTranscript row)
    {
        try
        {
            var target = await Destination("Диктовка", "wav");
            if (target == null) return;
            if (!target.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) throw new IOException("Выбери расширение WAV.");
            workspace.ValidateExport(target);
            await using var input = File.OpenRead(workspace.AudioPath(row));
            await FileFormats.Write(target, stream => input.CopyToAsync(stream));
        }
        catch (Exception ex) { workspace.Alert("Не удалось сохранить звук. " + ex.Message); }
    }

    private async Task Batch(FileTranscript[] items)
    {
        try
        {
            var target = await Destination("Расшифровки", "txt");
            if (target == null) return;
            if (!target.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) throw new IOException("Выбери расширение TXT.");
            workspace.ValidateExport(target);
            await FileFormats.Write(target, async output =>
            {
                await using var writer = new StreamWriter(output, leaveOpen: true);
                foreach (var row in items.Where(x => x.Ready))
                {
                    await writer.WriteLineAsync(row.Name);
                    await writer.WriteLineAsync(row.Text);
                    await writer.WriteLineAsync();
                }
            });
        }
        catch (Exception ex) { workspace.Alert("Не удалось сохранить расшифровки. " + ex.Message); }
    }
}
