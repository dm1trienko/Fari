namespace Fari;

// Keep native Windows identifiers in the recognizer and on disk. Existing
// macOS scripts and MCP clients may use their longer names interchangeably.
internal static class TranscriptModels
{
    // A 32-bit process under WOW64 shares settings and history with the x64
    // app. Apply restrictions to execution, never to the serialized records.
    internal static bool TinyOnly => !Environment.Is64BitProcess;
    internal const string TinyOnlyMessage = "В 32-разрядной версии Fari доступна только tinyASR.";
    internal static IReadOnlyList<string> Supported { get; } = TinyOnly ? ["tiny"] : ["tiny", "giga", "gigaMultilingual"];

    internal static string Preferred(string saved) => TinyOnly && saved is "giga" or "gigaMultilingual" ? "tiny" : saved;

    internal static void RequireOptional()
    {
        if (TinyOnly) throw new InvalidOperationException(TinyOnlyMessage);
    }

    internal static void Validate(string model, bool speakers = false)
    {
        if (model is not ("tiny" or "giga" or "gigaMultilingual"))
            throw new ArgumentOutOfRangeException(nameof(model), "Неизвестная модель распознавания.");
        if (model != "tiny" || speakers) RequireOptional();
    }

    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["gigaam-v4"] = "giga",
        ["gigaam-multilingual-v2"] = "gigaMultilingual"
    };

    internal static string Canonical(string model) => Names.GetValueOrDefault(model, model);
    internal static string[] Aliases(string model) => Names.Where(pair => pair.Value == model).Select(pair => pair.Key).ToArray();
}
