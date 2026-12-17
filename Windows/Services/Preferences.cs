using System.Text.Json;

namespace Fari;

public enum DictationStorage { UntilTranscript, Always, TextOnly }
public enum AppThemeMode { System, Light, Dark }

public sealed record AppPaths(string Data, string DefaultLibrary)
{
    public string Models => Path.Combine(Data, "Speech");
    public string Temporary => Path.Combine(Data, "Temp");
    public string Settings => Path.Combine(Data, "settings.json");

    public static AppPaths Current
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(local)) local = Path.Join(home, "AppData", "Local");
            string music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (string.IsNullOrWhiteSpace(music)) music = Path.Combine(home, "Music");
            return new(Path.Combine(local, "Fari"), Path.Combine(music, "Fari"));
        }
    }

    public static AppPaths FromRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        return new(Path.GetFullPath(Path.Combine(root,"Data")), Path.GetFullPath(Path.Combine(root,"Library")));
    }
}

public sealed class Preferences
{
    public int Version { get; set; } = 1;
    public string? LibraryPath { get; set; }
    public AppThemeMode Theme { get; set; }
    public string Model { get; set; } = "tiny";
    public string Language { get; set; } = SpeechService.DefaultLanguage;
    public bool AutoSpeakers { get; set; }
    public DictationStorage DictationStorage { get; set; }
    public double DictationGain { get; set; } = 1;
    public bool CloseToTray { get; set; } = true;
    public double? DictationPanelX { get; set; }
    public double? DictationPanelY { get; set; }
    public List<RecorderSource> DictationInputs { get; set; } = [RecorderSource.Mic()];
    public StyleProfile Style { get; set; } = new();
    public AutomationSettings Automation { get; set; } = new();
    public RecorderMode Mode { get; set; } = RecorderMode.Voice;
    public List<RecorderProfile> Profiles { get; set; } = Defaults();
    public List<RecorderProfile> Presets { get; set; } = [];
    public double WindowWidth { get; set; } = 1240;
    public double WindowHeight { get; set; } = 800;
    public bool Maximized { get; set; }

    private static List<RecorderProfile> Defaults() =>
    [
        new() { Name = "Диктофон", Mode = RecorderMode.Voice, Sources = [RecorderSource.Mic()] },
        new() { Name = "Разговор", Mode = RecorderMode.Conversation, Sources = [RecorderSource.Mic(),RecorderSource.System], AutoTranscribe = true },
        new() { Name = "Моя схема", Mode = RecorderMode.Custom, Sources = [RecorderSource.Mic()] }
    ];

    internal void Validate()
    {
        if (Version != 1) throw new InvalidDataException("Версия настроек не поддерживается.");
        if (LibraryPath != null && !Path.IsPathFullyQualified(LibraryPath))
            throw new InvalidDataException("Неверный путь к библиотеке.");
        if (Model is not ("tiny" or "giga" or "gigaMultilingual")) throw new InvalidDataException("Неизвестная модель.");
        if (Language is not ("auto" or "ru" or "en" or "uk" or "ru,en")) throw new InvalidDataException("Неизвестный язык.");
        if (!Enum.IsDefined(DictationStorage) || !double.IsFinite(DictationGain) || DictationGain is < 0 or > 2)
            throw new InvalidDataException("Проверь хранение и усиление диктовки.");
        if (DictationPanelX is < 0 or > 1 || DictationPanelY is < 0 or > 1) DictationPanelX = DictationPanelY = null;
        if (DictationInputs is not { Count: > 0 and <= 64 } ||
            DictationInputs.Any(input => input?.Name == null || input.Effects == null ||
                input.OutputUids == null || input.ExcludeIds == null))
            throw new InvalidDataException("Проверь источники диктовки.");
        ArgumentNullException.ThrowIfNull(Style?.Rules);
        ArgumentNullException.ThrowIfNull(Automation?.Hotkeys);
        ArgumentNullException.ThrowIfNull(Automation.Calls);
        ArgumentNullException.ThrowIfNull(Automation.Schedules);
        ArgumentNullException.ThrowIfNull(Profiles);
        ArgumentNullException.ThrowIfNull(Presets);
        if (Profiles.Count != 3 || Profiles.Select(p => p.Mode).Distinct().Count() != 3 ||
            Profiles.Concat(Presets).Select(p => p.Id).Distinct().Count() != 3 + Presets.Count ||
            Automation.Hotkeys.Any(pair => pair.Value == null) ||
            Automation.Calls.Any(c => c?.Uid == null || c.Profile == null || c.Name == null) ||
            Automation.Schedules.Any(s => s?.Profile == null))
            throw new InvalidDataException("Проверь схемы записи и автоматизацию.");
        foreach (var p in Profiles.Concat(Presets).Concat(Automation.Calls.Select(r => r.Profile))
                     .Concat(Automation.Schedules.Select(r => r.Profile)))
        {
            if (p?.Sources == null || p.Name == null || p.Sources.Any(s => s?.Name == null || s.Effects == null ||
                s.ExcludeIds == null || s.OutputUids == null || s.OutputUids.Contains(null!)) ||
                p.Sources.Select(s => s.Id).Distinct().Count() != p.Sources.Count)
                throw new InvalidDataException("Проверь источники звука.");
        }
    }
}

/// <summary>One writer per desktop session. A CLI reader only sees complete documents.</summary>
public sealed class PreferencesStore(AppPaths paths)
{
    public Preferences Read()
    {
        if (!File.Exists(paths.Settings)) return new();
        try
        {
            var result = RecorderCodec.Deserialize<Preferences>(LibraryFiles.Read(paths.Settings, 4_194_304));
            result.Validate();
            return result;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException or NullReferenceException)
        {
            throw new InvalidDataException("Не удалось прочитать настройки Fari. Исходный файл сохранен.", ex);
        }
    }

    public void Save(Preferences value)
    {
        value.Validate();
        Directory.CreateDirectory(paths.Data);
        LibraryFiles.WriteAtomic(paths.Settings, RecorderCodec.Serialize(value));
    }
}
