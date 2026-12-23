using System.Text.Json;

namespace Nothing;

internal static class OfficeContent
{
    private static readonly string[] BodyFields = ["items", "paragraphs", "content", "body", "text", "bullets", "details"];

    public static string[] Read(JsonElement section) =>
        BodyFields.Where(name => section.TryGetProperty(name, out _))
            .SelectMany(name => ReadValue(section.GetProperty(name), 0))
            .Distinct(StringComparer.Ordinal).ToArray();

    private static IEnumerable<string> ReadValue(JsonElement value, int depth)
    {
        if (depth >= 8) yield break;
        if (value.ValueKind == JsonValueKind.String)
        {
            string text = PresetJson.Scalar(value, int.MaxValue);
            if (!IsPlaceholder(text)) yield return text;
        }
        if (value.ValueKind == JsonValueKind.Array)
            foreach (JsonElement part in value.EnumerateArray())
                foreach (string item in ReadValue(part, depth + 1)) yield return item;
        if (value.ValueKind != JsonValueKind.Object) yield break;

        string label = First(value, "label", "heading", "title", "name");
        string[] entries = BodyFields.Concat(["description", "explanation", "paragraph", "value"])
            .Where(name => value.TryGetProperty(name, out _))
            .SelectMany(name => ReadValue(value.GetProperty(name), depth + 1)).Distinct(StringComparer.Ordinal).ToArray();
        for (int index = 0; index < entries.Length; index++)
            yield return index == 0 && label.Length > 0 && !entries[0].StartsWith(label, StringComparison.OrdinalIgnoreCase)
                ? $"**{label.TrimEnd(':', '.')}**. {entries[0]}" : entries[index];
    }

    public static string First(JsonElement source, params string[] keys)
    {
        foreach (string key in keys)
            if (source.TryGetProperty(key, out JsonElement field) && field.ValueKind == JsonValueKind.String &&
                PresetJson.Scalar(field, int.MaxValue) is { Length: > 0 } candidate && !IsPlaceholder(candidate))
                return candidate;
        return "";
    }

    private static bool IsPlaceholder(string text) => text.TrimEnd('.').ToLowerInvariant() is "" or "none" or "null" or
        "n/a" or "tbd" or "..." or "…" or "todo" or "placeholder";
}
