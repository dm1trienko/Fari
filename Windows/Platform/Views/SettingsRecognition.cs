using Avalonia.Controls;
using Avalonia.Threading;
using static Fari.StudioVisuals;

namespace Fari;

public sealed partial class SettingsPage
{
    // Pinned model file sizes in scripts/giga-manifest.json. The two GigaAM
    // downloads share one 184 MB runtime from Windows/Packaging/TinyGiga-runtime.json.
    private sealed record ModelInfo(string Id, string Name, long Bytes, string Description);
    private static readonly ModelInfo[] Speech =
    [
        new("tiny", "tinyASR", 0, "Встроенная модель для диктовок, записей и файлов."),
        new("giga", "GigaAM v4", 491_866_743, "Для распознавания русской речи."),
        new("gigaMultilingual", "GigaAM Multilingual v2", 1_580_407_749, "Для записей на разных языках.")
    ];
    private static readonly ModelInfo Speakers = new("speakers", "Разделение голосов", SpeakerService.DownloadSize,
        "Отмечает, где меняется говорящий. Имена участников не определяет.");

    private Control Recognition()
    {
        var available = host.AvailableModels;
        if (TranscriptModels.TinyOnly)
            return Stack(10, Group("Модель распознавания", ModelRow(Speech[0], available.Contains("tiny"), true)),
                Note("В 32-разрядной версии Fari речь распознает встроенная tinyASR. Выбери язык в меню tinyASR вверху окна."));
        var recognition = Group("Модель распознавания", Speech.Select(model =>
            ModelRow(model, available.Contains(model.Id), model.Id == host.Model)).ToArray());
        var installed = host.SpeakersInstalled;
        var speakers = Group("Участники разговора",
            ModelRow(Speakers, installed, false),
            Switch("Различать голоса автоматически",
                installed ? "Применять при автоматической расшифровке записей." : "Для этого загрузи модуль разделения голосов.",
                "speakers.auto", installed && host.AutoSpeakers, value => host.AutoSpeakers = value, installed));
        var help = Identify(new HyperlinkButton
        {
            Content = "Microsoft Visual C++ Redistributable x64", NavigateUri = new Uri(LocalEditor.VisualCppHelp),
            Foreground = Fari.Theme.Accent, FontSize = 12, Padding = new Avalonia.Thickness(0)
        }, Prefix + "visualCpp", "Открыть документацию Microsoft Visual C++");
        ToolTip.SetTip(help, LocalEditor.VisualCppHelp);
        return Columns(Stack(10, recognition, Stack(0,
            Note("Первая установка GigaAM добавит общие компоненты объемом 184 МБ. Для запуска может понадобиться пакет Microsoft."),
            help)),
            Stack(10, speakers, Note("Модели обрабатывают звук локально. При загрузке Fari проверяет размер и контрольные суммы файлов.")));
    }

    private Control ModelRow(ModelInfo model, bool installed, bool selected)
    {
        var controls = Row(5);
        var label = model.Name;
        if (model.Bytes > 0) label += "  ·  " + SizeText(model.Bytes);
        if (pending == model.Id)
            controls.Children.Add(Txt(removing ? "Удаление…" : "Загрузка…", 12, Fari.Theme.Secondary));
        else if (!installed)
        {
            if (model == Speech[0]) controls.Children.Add(Txt("Нет файлов", 12, Fari.Theme.Error));
            else controls.Children.Add(ActionButton("Загрузить", Prefix + "install." + model.Id, () => _ = ChangeModelAsync(model, false)));
        }
        else
        {
            if (model == Speakers) controls.Children.Add(Txt("Готово", 12, Fari.Theme.Accent, true));
            else if (selected) controls.Children.Add(Row(4, Icon(Symbol.Check, Fari.Theme.Accent, 15), Txt("Выбрана", 12, Fari.Theme.Accent, true)));
            else controls.Children.Add(Action("Выбрать", "select." + model.Id, () => host.Model = model.Id));
            if (model.Bytes != 0)
                controls.Children.Add(IconButton(Symbol.Close, "Удалить " + model.Name, Prefix + "remove." + model.Id,
                    () => _ = ChangeModelAsync(model, true)));
        }
        controls.IsEnabled = operation == null;
        return Setting(label, model.Description, controls);
    }

    private async Task ChangeModelAsync(ModelInfo model, bool remove)
    {
        if (operation != null) return;
        ShowError(null);
        using var cts = new CancellationTokenSource();
        operation = cts;
        pending = model.Id;
        removing = remove;
        fraction = 0;
        bar.Value = 0;
        bar.IsIndeterminate = remove;
        activity.Text = (remove ? "Удаление " : "Загрузка ") + model.Name;
        stop.IsVisible = !remove;
        stop.IsEnabled = true;
        status.IsVisible = true;
        RequestRefresh();
        try
        {
            if (remove) await host.RemoveModelAsync(model.Id, cts.Token);
            else await host.InstallModelAsync(model.Id, new ModelProgress(value =>
            {
                if (operation != cts || !double.IsFinite(value)) return;
                fraction = Math.Clamp(value, 0, 1);
                bar.Value = fraction;
                activity.Text = $"Загрузка {model.Name}  ·  {fraction:P0}";
            }), cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            operation = null;
            pending = null;
            status.IsVisible = false;
            RequestRefresh();
        }
    }

    // One queued UI update at a time even on a fast connection. Keep the model
    // list mounted while progress changes to preserve focus and scroll position.
    private sealed class ModelProgress(Action<double> update) : IProgress<double>
    {
        private int queued;
        private double latest;
        public void Report(double value)
        {
            Volatile.Write(ref latest, value);
            if (Interlocked.Exchange(ref queued, 1) != 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref queued, 0);
                update(Volatile.Read(ref latest));
            }, DispatcherPriority.Background);
        }
    }
}
