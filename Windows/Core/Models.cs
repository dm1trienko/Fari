using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fari;

public enum RecorderMode { Voice, Conversation, Custom }
public enum RecorderQuality { Compact, Speech, High, Lossless, Wav }
public enum RecorderSourceKind { Microphone, Application, System }
public enum RecorderStage { HighPass, NoiseReduction, Tone, Compression }

public sealed record RecorderEffects
{
    public bool Enabled { get; set; }
    public bool NoiseReduction { get; set; }
    public bool HighPass { get; set; }
    public bool Compression { get; set; }
    public double Bass { get; set; }
    public double Treble { get; set; }
    public List<RecorderStage>? Order { get; set; }
    [JsonIgnore] public IReadOnlyList<RecorderStage> Stages => (Order ?? []).Concat(Enum.GetValues<RecorderStage>()).Distinct().ToList();
    public static RecorderEffects Voice => new() { Enabled = true, HighPass = true, Compression = true, NoiseReduction = true };
    public RecorderEffects DeepCopy() => this with { Order = Order?.ToList() };
}

public sealed record RecorderSource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public RecorderSourceKind Kind { get; set; }
    public string? Uid { get; set; }
    public string Name { get; set; } = "";
    [JsonPropertyName("excludeIDs")] public List<string> ExcludeIds { get; set; } = [];
    public bool Redirect { get; set; }
    public double Gain { get; set; } = 1;
    public bool Record { get; set; } = true;
    public bool Transcribe { get; set; } = true;
    public bool Muted { get; set; }
    [JsonPropertyName("outputUIDs")] public List<string> OutputUids { get; set; } = [];
    public RecorderEffects Effects { get; set; } = new();
    [JsonIgnore] public string Filename => Id.ToString("D") + ".wav";
    public static RecorderSource Mic(string? uid = null, string name = "Системный микрофон") => new() { Kind = RecorderSourceKind.Microphone, Uid = uid, Name = name };
    public static RecorderSource App(string uid, string name) => new() { Kind = RecorderSourceKind.Application, Uid = uid, Name = name };
    public static RecorderSource System => new() { Kind = RecorderSourceKind.System, Name = "Звук компьютера" };
    public RecorderSource DeepCopy() => this with { ExcludeIds = [.. ExcludeIds], OutputUids = [.. OutputUids], Effects = Effects.DeepCopy() };
}

public sealed record RecorderProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public RecorderMode Mode { get; set; }
    public List<RecorderSource> Sources { get; set; } = [];
    [JsonPropertyName("folderID")] public Guid? FolderId { get; set; }
    public RecorderQuality Quality { get; set; } = RecorderQuality.Lossless;
    public bool AutoTranscribe { get; set; }
    public bool SmartName { get; set; } = true;
    public bool FallbackMic { get; set; }
    [JsonIgnore] internal bool VirtualMic { get; set; }
    public int BufferSeconds { get; set; } = 30;
    public RecorderProfile DeepCopy() => this with { Sources = Sources.Select(s => s.DeepCopy()).ToList() };
}

public sealed record RecorderFolder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    [JsonPropertyName("parentID")] public Guid? ParentId { get; set; }
}

public sealed record RecorderBookmark
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public double Time { get; set; }
    public string Title { get; set; } = "";
}

public sealed record RecorderEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public double Time { get; set; }
    [JsonPropertyName("sourceID")] public Guid? SourceId { get; set; }
    public string Message { get; set; } = "";
}

public sealed record RecorderPhrase
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [JsonPropertyName("sourceID")] public Guid SourceId { get; set; }
    public double Start { get; set; }
    public double End { get; set; }
    public string Text { get; set; } = "";
    public int? Speaker { get; set; }
}

public sealed record RecorderTrack
{
    public RecorderSource Source { get; set; } = new();
    [JsonIgnore] public Guid Id => Source.Id;
    public string File { get; set; } = "";
    public long Bytes { get; set; }
    public double Duration { get; set; }
    public float[] Waveform { get; set; } = [];
    public string? Issue { get; set; }
    public string? Sha256 { get; set; }
    public RecorderTrack DeepCopy() => this with { Source = Source.DeepCopy(), Waveform = [.. Waveform] };
}

// The shared v1 archive uses SpeechModel.rawValue. Translate at the boundary
// so either desktop can resume a queued job, including older Windows archives.
internal sealed class RecordingModelName : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && reader.GetString() is string name
            ? TranscriptModels.Canonical(name) : throw new JsonException("Проверь идентификатор модели.");
    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(TranscriptModels.Aliases(value).FirstOrDefault() ?? value);
}

public sealed record RecorderPreparation
{
    public bool Convert { get; set; }
    [JsonConverter(typeof(RecordingModelName))]
    public string? Model { get; set; }
    public bool Speakers { get; set; }
    public bool SmartName { get; set; }
}

public sealed record RecorderSession
{
    public int Version { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public DateTimeOffset Date { get; set; } = DateTimeOffset.Now;
    public RecorderMode Mode { get; set; }
    [JsonPropertyName("folderID")] public Guid? FolderId { get; set; }
    public double Duration { get; set; }
    public List<RecorderTrack> Tracks { get; set; } = [];
    public List<RecorderBookmark> Bookmarks { get; set; } = [];
    public List<RecorderEvent> Events { get; set; } = [];
    public string Notes { get; set; } = "";
    public bool Pinned { get; set; }
    public bool Interrupted { get; set; }
    public bool Finished { get; set; }
    public RecorderQuality Quality { get; set; } = RecorderQuality.Lossless;
    [JsonConverter(typeof(RecordingModelName))]
    public string Model { get; set; } = "";
    public List<RecorderPhrase> Phrases { get; set; } = [];
    public string? SuggestedTitle { get; set; }
    public RecorderPreparation? Pending { get; set; }
    public bool ManuallyNamed { get; set; }
    [JsonIgnore] public long Bytes => Tracks.Sum(t => t.Bytes);
    [JsonIgnore] public string Transcript => string.Join("\n\n", Phrases.Select(p => $"[{Clock(p.Start)}] {SpeakerName(p)}\n{p.Text}"));
    public string SpeakerName(RecorderPhrase p) => (Tracks.FirstOrDefault(t => t.Id == p.SourceId)?.Source.Name ?? "Звук") +
        (p.Speaker is int n ? " · Голос " + n : "");
    public static string Clock(double t)
    {
        int seconds = double.IsFinite(t) ? (int)Math.Clamp(t, 0, 999999999) : 0;
        return seconds >= 3600 ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}" : $"{seconds / 60:00}:{seconds % 60:00}";
    }
    public RecorderSession DeepCopy() => this with
    {
        Tracks = Tracks.Select(t => t.DeepCopy()).ToList(),
        Bookmarks = Bookmarks.Select(b => b with { }).ToList(),
        Events = Events.Select(e => e with { }).ToList(),
        Phrases = Phrases.Select(p => p with { }).ToList(),
        Pending = Pending is null ? null : Pending with { }
    };
    public string Link(double time) => $"fari://recording/{Id:D}?t={Math.Clamp(double.IsFinite(time) ? time : 0, 0, Duration).ToString("R", CultureInfo.InvariantCulture)}";
    public static bool ParseLink(string text, out Guid id, out double time)
    {
        id = Guid.Empty;
        time = 0;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme != "fari" || u.Host != "recording" ||
            u.UserInfo.Length != 0 || !u.IsDefaultPort || u.Fragment.Length != 0 ||
            u.AbsolutePath.Length != 37 || !Guid.TryParseExact(u.AbsolutePath[1..], "D", out id)) return false;
        return u.Query.Length == 0 || u.Query.StartsWith("?t=", StringComparison.Ordinal) &&
            double.TryParse(u.Query.AsSpan(3), NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture, out time) &&
            double.IsFinite(time) && time is >= 0 and <= 999999999;
    }
}

public static class RecorderCodec
{
    // Same field spelling, dates and UTF-8 JSON as the Swift v1 archive.
    private sealed class UnixMilliseconds : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            // Swift encodes fractional milliseconds. Preserve them down to
            // DateTimeOffset's 100 ns precision without rounding the epoch.
            if (reader.TokenType != JsonTokenType.Number || !reader.TryGetDecimal(out var ms) ||
                ms < -62135596800000m || ms >= 253402300800000m)
                throw new JsonException("Некорректная дата записи.");
            long ticks = (long)decimal.Round(ms * TimeSpan.TicksPerMillisecond);
            if (ticks > DateTimeOffset.MaxValue.Ticks - DateTimeOffset.UnixEpoch.Ticks)
                throw new JsonException("Некорректная дата записи.");
            return DateTimeOffset.UnixEpoch.AddTicks(ticks);
        }
        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteNumberValue((value.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / (decimal)TimeSpan.TicksPerMillisecond);
    }
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new UnixMilliseconds(), new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };
    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);
    public static T Deserialize<T>(ReadOnlySpan<byte> bytes) =>
        JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new JsonException("Пустой документ.");
}
