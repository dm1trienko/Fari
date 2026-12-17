namespace Fari;

public sealed class SpeechService : IDisposable
{
    private readonly string root;
    private readonly GigaModels giga;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken stopping;
    private string language = DefaultLanguage;

    // Keep auto genuinely unrestricted. Russian and Ukrainian can receive
    // similar scores on a short Russian utterance, even with a Russian hint.
    public static string DefaultLanguage =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? "ru,en" : "auto";

    public string Language
    {
        get => Volatile.Read(ref language);
        set
        {
            if (value is not ("auto" or "ru" or "en" or "uk" or "ru,en"))
                throw new ArgumentException("Выбери доступный язык tinyASR.", nameof(value));
            Volatile.Write(ref language, value);
        }
    }

    public SpeechService(string? baseDirectory = null, string? modelDirectory = null)
    {
        root = Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory);
        giga = new(root, Path.GetFullPath(modelDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fari", "Speech")));
        stopping = lifetime.Token;
    }

    public IReadOnlyList<string> AvailableModels
    {
        get
        {
            var result = new List<string>(3);
            if (TinySession.Available(root)) result.Add("tiny");
            foreach (string model in GigaModels.Names)
                if (giga.Available(model)) result.Add(model);
            return result;
        }
    }

    public SpeechStream OpenStream()
    {
        ObjectDisposedException.ThrowIf(stopping.IsCancellationRequested, this);
        return new(root, Language);
    }

    public Task<IReadOnlyList<RecorderPhrase>> RecognizeAsync(string wavPath, Guid sourceId,
        string model = "tiny", IProgress<double>? progress = null, CancellationToken ct = default,
        IProgress<string>? partial = null) =>
        RecognizeCoreAsync(() => new SpeechWave(wavPath, wideBand: model != "tiny"), sourceId, model, progress, ct, partial);

    internal Task<IReadOnlyList<RecorderPhrase>> RecognizePrivateAsync(PrivateSpeechBuffer source,
        Guid sourceId, string model, CancellationToken ct) =>
        RecognizeCoreAsync(() => new SpeechWave(source, wideBand: model != "tiny"), sourceId, model, null, ct, null);

    private async Task<IReadOnlyList<RecorderPhrase>> RecognizeCoreAsync(Func<SpeechWave> open, Guid sourceId,
        string model, IProgress<double>? progress, CancellationToken ct, IProgress<string>? partial)
    {
        ObjectDisposedException.ThrowIf(stopping.IsCancellationRequested, this);
        ct.ThrowIfCancellationRequested();
        TranscriptModels.Validate(model);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        var token = linked.Token;
        string selectedLanguage = Language;
        return await Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(0);
            using var wave = open();
            token.ThrowIfCancellationRequested();
            var phrases = model == "tiny"
                ? RecognizeTiny(wave, sourceId, selectedLanguage, progress, partial, token)
                : await giga.RecognizeAsync(model, wave, sourceId, progress, partial, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            progress?.Report(1);
            return phrases;
        }, token).ConfigureAwait(false);
    }

    // Use independent sessions, including for two tracks recorded at the same
    // instant. A silent track yields no phrases; callers keep the other tracks.
    private IReadOnlyList<RecorderPhrase> RecognizeTiny(SpeechWave wave, Guid sourceId, string selectedLanguage,
        IProgress<double>? progress, IProgress<string>? partial, CancellationToken token)
    {
        var timeline = new SpeechTimeline(sourceId, wave.Duration, TinySession.LeadSeconds);
        using var session = new TinySession(root, timeline, partial != null, selectedLanguage);
        var buffer = new float[SpeechWave.Block];
        string previous = "";
        int n;
        while ((n = wave.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            session.Push(buffer.AsSpan(0, n));
            if (partial != null && previous != session.Text) partial.Report(previous = session.Text);
            progress?.Report(wave.Fraction * 0.98);
        }
        token.ThrowIfCancellationRequested();
        string final = session.Finish();
        if (partial != null && previous != final) partial.Report(final);
        return timeline.Finish();
    }

    // Only explicit installation may use the network. The recognizers have no
    // download path and cannot silently fall back to another model.
    public async Task InstallModelAsync(string model, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(stopping.IsCancellationRequested, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        await Task.Run(() => giga.InstallAsync(model, progress, linked.Token), linked.Token).ConfigureAwait(false);
    }

    public async Task RemoveModelAsync(string model, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(stopping.IsCancellationRequested, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        await Task.Run(() => giga.Remove(model, linked.Token), linked.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (stopping.IsCancellationRequested) return;
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "а", "да", "нет", "ну", "как", "там", "тут", "про", "это", "этот", "эта", "что", "или", "так",
        "было", "сейчас", "будет", "будем", "хорошо", "привет", "всем", "здравствуйте", "спасибо", "давай",
        "давайте", "обсудим", "говорить", "короче", "типа", "слышно", "значит", "алло", "вот", "когда",
        "the", "and", "for", "but", "that", "was", "have", "you", "this", "can", "hello", "thank", "thanks"
    };

    // Choose a contiguous quote with recurring topic words. No inferred names,
    // fabricated dates or network inference, including on very short clips.
    public static string? SuggestTitle(IEnumerable<RecorderPhrase> phrases)
    {
        var items = phrases.Where(p => !string.IsNullOrWhiteSpace(p.Text)).ToArray();
        if (items.Length == 0) return null;
        static string[] Terms(string text) => new string(text.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int count = Math.Min(32, items.Length);
        var excerpts = Enumerable.Range(0, count)
            .Select(i => items[(int)((long)i * (items.Length - 1) / Math.Max(1, count - 1))].Text)
            .Select(text => text[..Math.Min(text.Length, 256)]).Distinct().ToArray();
        var terms = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var excerpt in excerpts)
            foreach (var word in Terms(excerpt).Distinct(StringComparer.OrdinalIgnoreCase))
                if (word.Length >= 3 && !Common.Contains(word)) terms[word] = terms.GetValueOrDefault(word) + 1;
        string? best = null;
        double high = 0;
        foreach (var excerpt in excerpts)
        foreach (string sentence in excerpt.Split(['.', '!', '?', ';', ',', ':', '\n', '…'], StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = "";
            foreach (string part in sentence.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (candidate.Length == 0 && Common.Contains(Terms(part).FirstOrDefault() ?? "")) continue;
                if (part.IndexOfAny(['/', '\\', '|', '[', ']', '<', '>', '*', '#']) >= 0) break;
                if (candidate.Length + part.Length + 1 > 69) break;
                candidate = candidate.Length == 0 ? part : candidate + " " + part;
                if (candidate.Count(c => c == ' ') == 7) break;
            }
            candidate = candidate.Trim(' ', '"', '\'', '«', '»', '“', '”', ',', ':', '-', '—');
            string[] words = Terms(candidate);
            if (words.Length == 0 || !char.IsLetterOrDigit(candidate[0])) continue;
            double score = words.Distinct(StringComparer.OrdinalIgnoreCase).Sum(w => terms.GetValueOrDefault(w)) /
                           Math.Sqrt(words.Length);
            if (score <= high) continue;
            high = score;
            best = candidate.Length > 1 && char.IsUpper(candidate[1])
                ? candidate : char.ToUpperInvariant(candidate[0]) + candidate[1..];
        }
        return best;
    }
}
