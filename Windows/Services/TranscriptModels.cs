namespace Fari;

// Keep native Windows identifiers in the recognizer and on disk. Existing
// macOS scripts and MCP clients may use their longer names interchangeably.
internal static class TranscriptModels
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["gigaam-v4"] = "giga",
        ["gigaam-multilingual-v2"] = "gigaMultilingual"
    };

    internal static string Canonical(string model) => Names.GetValueOrDefault(model, model);
    internal static string[] Aliases(string model) => Names.Where(pair => pair.Value == model).Select(pair => pair.Key).ToArray();
}
