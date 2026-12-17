using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System.Text;
using static Fari.StudioVisuals;

namespace Fari;

public sealed class StyleWindow : Window
{
    private readonly LocalEditor editor;
    private readonly Action<StyleProfile> save;
    private readonly StyleProfile original;
    private TranscriptStyle selected;
    private readonly ContentControl tabs = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ContentControl model = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock explanation = Note("");
    private readonly TextBlock message = Note("");
    private readonly HyperlinkButton help = new()
    {
        Content = "Microsoft Visual C++", NavigateUri = new Uri(LocalEditor.VisualCppHelp),
        Foreground = Fari.Theme.Accent, Padding = new Thickness(0), IsVisible = false
    };
    private readonly TextBlock count = Note("");
    private readonly TextBox rules;
    private readonly Border personal;
    private readonly Button apply;
    private CancellationTokenSource? operation;
    private bool closed;

    public StyleWindow(LocalEditor editor, StyleProfile profile, Action<StyleProfile> save)
    {
        this.editor = editor;
        this.save = save;
        original = profile with { };
        Title = "Стиль текста";
        Width = 586;
        Height = 554;
        MinWidth = 490;
        MinHeight = 400;
        Background = Fari.Theme.Base;
        Foreground = Fari.Theme.Ink;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        rules = Identify(new TextBox
        {
            Text = profile.Rules, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 104,
            Watermark = "Например, обращайся на вы и дели текст на абзацы.",
            FontSize = 13, Foreground = Fari.Theme.Ink, Background = Fari.Theme.Raised,
            Padding = new Thickness(10, 7), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0)
        }, "style.rules", "Мои правила");
        rules.TextChanged += (_, _) => MeasureRules();
        var caption = GridOf("*,Auto");
        caption.Put(Txt("Мои правила", 14, bold: true));
        caption.Put(count, 1);
        personal = Surface(Stack(8, caption, rules));
        var page = GridOf("*", "Auto,*,Auto", 14);
        page.Margin = new Thickness(22, 18, 22, 16);
        page.Put(Txt(Title, 21, bold: true));
        page.Put(Scroll(Stack(13, tabs, explanation, personal, model,
            Note("Исходный текст всегда остается в истории. Модель работает на этом компьютере."))), row: 1);
        var footer = GridOf("*,Auto,Auto", space: 10);
        ToolTip.SetTip(help, LocalEditor.VisualCppHelp);
        footer.Put(Stack(3, Identify(message, "style.notice", "Состояние редактора"), help));
        footer.Put(ActionButton("Закрыть", "style.close", Close, quiet: true), 1);
        apply = footer.Put(ActionButton("Сохранить", "style.save", Apply, primary: true), 2);
        page.Put(footer, row: 2);
        Content = page;
        Select(Enum.IsDefined(profile.Style) ? profile.Style : TranscriptStyle.Original);
        ShowModel();
        Closed += (_, _) => { closed = true; operation?.Cancel(); };
        KeyDown += (_, e) =>
        {
            if (!e.Handled && e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; Close(); }
        };
    }

    private void Select(TranscriptStyle style)
    {
        selected = style;
        tabs.Content = Segments("style.mode", ["Исходный текст", "Чистовая", "Мой стиль"], (int)style,
            changed => Select((TranscriptStyle)changed));
        explanation.Text = style switch
        {
            TranscriptStyle.Clean => "Gemma исправит пунктуацию и уберет речевые повторы. Проверяй правки перед отправкой.",
            TranscriptStyle.Personal => "Gemma учтет твои правила при обработке диктовок и расшифровок.",
            _ => "Диктовки и расшифровки сохраняются без редактирования. Дополнительная модель не нужна."
        };
        personal.IsVisible = style == TranscriptStyle.Personal;
        MeasureRules();
        Notice("");
    }

    private void MeasureRules()
    {
        var bytes = Encoding.UTF8.GetByteCount(rules.Text ?? "");
        count.Text = $"{bytes} / 3 000 байт";
        count.Foreground = bytes > LocalEditor.MaximumRuleBytes ? Fari.Theme.Error : Fari.Theme.Secondary;
    }

    private void Notice(string text, bool error = false)
    {
        help.IsVisible = text.Contains(LocalEditor.VisualCppHelp, StringComparison.Ordinal);
        message.Text = text.Replace(LocalEditor.VisualCppHelp, "", StringComparison.Ordinal);
        message.Foreground = error ? Fari.Theme.Error : Fari.Theme.Secondary;
    }

    private void Apply()
    {
        if (operation != null) return;
        var text = rules.Text?.Trim() ?? "";
        if (selected == TranscriptStyle.Personal && text.Length == 0)
        { Notice("Добавь правила для своего стиля.", true); return; }
        if (Encoding.UTF8.GetByteCount(text) > LocalEditor.MaximumRuleBytes)
        { Select(TranscriptStyle.Personal); Notice("Сократи правила до 3 000 байт.", true); return; }
        if (selected != TranscriptStyle.Original && !editor.Installed)
        { Notice("Сначала загрузи Gemma.", true); return; }
        save(new StyleProfile { Style = selected, Rules = text });
        Close();
    }

    private void ShowModel(bool confirm = false)
    {
        bool installed = editor.Installed;
        bool partial = !installed && editor.HasFiles;
        var row = GridOf("*,Auto", space: 10);
        row.Put(Txt("Gemma 4 E4B", 15, bold: true));
        row.Put(Txt(installed ? "Установлена" : $"{LocalEditor.DownloadBytes / 1e9:0.00} ГБ", 13,
            installed ? Fari.Theme.Accent : Fari.Theme.Secondary), 1);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        if (confirm)
        {
            actions.Children.Add(ActionButton("Удалить", "style.confirm", () => _ = ChangeModelAsync(true), tint: Fari.Theme.Error));
            actions.Children.Add(ActionButton("Отмена", "style.keep", () => ShowModel(), quiet: true));
        }
        else
        {
            if (!installed)
                actions.Children.Add(ActionButton(partial ? "Продолжить загрузку" : "Загрузить", "style.install", () => _ = ChangeModelAsync(false)));
            if (installed || partial)
                actions.Children.Add(ActionButton(installed ? "Удалить модель" : "Удалить файлы", "style.remove", () => ShowModel(true), quiet: partial));
        }
        string note = confirm ? "Удалить файлы модели и выключить редактор? Тексты и правила сохранятся."
            : installed ? "Редактор готов. Для работы интернет не нужен."
            : "Для чистовой версии и своих правил загрузи модель и llama.cpp с Hugging Face и GitHub.";
        model.Content = Surface(Stack(10, row, Note(note), actions));
    }

    private async Task ChangeModelAsync(bool remove)
    {
        if (operation != null) return;
        using var current = new CancellationTokenSource();
        operation = current;
        apply.IsEnabled = false;
        var label = Txt(remove ? "Удаление модели" : "Загрузка модели", 14, bold: true);
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, IsIndeterminate = remove, Height = 5, Foreground = Fari.Theme.Accent };
        var stop = ActionButton("Отменить", "style.stop", current.Cancel, quiet: true);
        stop.IsVisible = !remove;
        model.Content = Surface(Stack(10, label, bar, stop));
        Notice("");
        try
        {
            if (remove)
            {
                await editor.RemoveAsync(current.Token);
                if (original.Style != TranscriptStyle.Original) save(original with { Style = TranscriptStyle.Original });
                if (!closed) Select(TranscriptStyle.Original);
            }
            else
            {
                var progress = new Progress<double>(p =>
                {
                    if (closed || operation != current) return;
                    bar.Value = p;
                    label.Text = p >= 0.999 ? "Проверка модели" : $"Загрузка Gemma  ·  {p:P0}";
                });
                await editor.InstallAsync(progress, current.Token);
            }
        }
        catch (OperationCanceledException)
        {
            if (!closed) Notice("Загрузку можно продолжить.");
        }
        catch (Exception ex)
        {
            if (!closed) Notice(ex is InvalidOperationException or InvalidDataException or PlatformNotSupportedException
                ? ex.Message : "Не удалось изменить файлы Gemma. Проверь подключение и свободное место.", true);
        }
        finally
        {
            operation = null;
            if (!closed) { apply.IsEnabled = true; ShowModel(); }
        }
    }
}
