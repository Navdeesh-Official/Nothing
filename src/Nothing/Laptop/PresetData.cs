using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nothing;

internal sealed record PresetItem(string Label, string Text);

internal sealed record PresetData(
    string Preset, string Title, string Unit, string[] Labels, double[] Values, double[] X,
    string[] Columns, string[][] Rows, PresetItem[] Items)
{
    [JsonIgnore]
    public bool IsChart => Preset is "bar" or "line" or "area" or "pie" or "donut" or "scatter";
    [JsonIgnore]
    public bool IsCircular => Preset is "pie" or "donut";
    [JsonIgnore]
    public bool IsNumeric => IsChart || Preset == "progress";

    public static PresetData Parse(JsonElement source, bool office = false)
    {
        if (source.ValueKind != JsonValueKind.Object) throw new InferenceException("Provide a preset object.");
        string preset = PresetJson.Text(source, "preset", 24).ToLowerInvariant();
        var data = new PresetData(preset, PresetJson.Text(source, "title", 100),
            PresetJson.Text(source, "unit", 24), [], [], [], [], [], []);
        if (data.IsNumeric)
        {
            int limit = office ? data.IsCircular ? 12 : 60 : data.IsCircular ? 10 : 24;
            double[] values = Numbers(source, "values", limit);
            double[] x = preset == "scatter" ? Numbers(source, "x", limit) : [];
            string[] labels = PresetJson.Strings(source, "labels", limit, 60);
            if (preset == "scatter" && labels.Length == 0)
                labels = Enumerable.Range(1, x.Length).Select(index => $"Point {index}").ToArray();
            if (labels.Length == 0 || labels.Length != values.Length || labels.Any(label => label.Length == 0) ||
                (preset == "scatter" && x.Length != values.Length))
                throw new InferenceException("Use matching labels and numeric values. Scatter also needs matching numeric x values.");
            if (data.IsCircular && (values.Any(value => value < 0) || values.All(value => value == 0)))
                throw new InferenceException("Pie and donut charts need nonnegative values with a positive total.");
            if (preset == "progress" && values.Any(value => value is < 0 or > 100))
                throw new InferenceException("Progress values must be between 0 and 100.");
            return data with { Labels = labels, Values = values, X = x };
        }

        if (preset == "table")
        {
            string[] columns = PresetJson.Strings(source, "columns", 8, 64);
            string[][] rows = PresetJson.Array(source, "rows", office ? 250 : 24)
                .Select(row => PresetJson.Array(row, 8).Select(value => PresetJson.Scalar(value, office ? 450 : 220)).ToArray())
                .ToArray();
            if (columns.Length == 0 || columns.Any(column => column.Length == 0) || rows.Length == 0 ||
                rows.Any(row => row.Length != columns.Length))
                throw new InferenceException("Provide column headings and rows with a matching number of cells.");
            return data with { Columns = columns, Rows = rows };
        }

        bool diagram = preset is "metrics" or "steps" or "timeline" || office && preset == "flowchart";
        if (!diagram && (office || preset is not ("checklist" or "tabs" or "accordion" or "choices")))
            throw new InferenceException($"The preset \"{preset}\" is unavailable.");
        PresetItem[] items = PresetJson.Array(source, "items", office ? 100 : 15).Select(item =>
            item.ValueKind == JsonValueKind.String ? new PresetItem(PresetJson.Scalar(item, 80), "") :
            new PresetItem(office && item.ValueKind == JsonValueKind.Object
                    ? PresetJson.Clean(OfficeContent.First(item, "label", "title", "name", "heading"), 80) : PresetJson.Text(item, "label", 80),
                office && item.ValueKind == JsonValueKind.Object
                    ? PresetJson.Clean(OfficeContent.First(item, "text", "description", "body", "content"), 800) : PresetJson.Text(item, "text", 520))).ToArray();
        if (items.Length == 0 || items.Any(item => item.Label.Length == 0))
            throw new InferenceException("Provide at least one item with a label.");
        return data with { Items = items };
    }

    public string FormatValue(int index)
    {
        string number = Values[index].ToString("0.####", CultureInfo.CurrentCulture);
        if (Math.Abs(Values[index]) is > 0 and < 0.0001 or >= 10000000)
            number = Values[index].ToString("G5", CultureInfo.CurrentCulture);
        return Preset == "progress" || Unit == "%" ? number + "%" : Unit.Length == 0 ? number : $"{number} {Unit}";
    }

    private static double[] Numbers(JsonElement source, string name, int limit) =>
        PresetJson.Array(source, name, limit).Select(item =>
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out double value) ||
                !double.IsFinite(value) || Math.Abs(value) > 1e100)
                throw new InferenceException($"Use finite numbers for {name}.");
            return value;
        }).ToArray();
}

internal static class PresetJson
{
    public static string Text(JsonElement parent, string name, int limit) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out JsonElement value)
            ? Scalar(value, limit) : "";

    public static string Scalar(JsonElement value, int limit) => value.ValueKind switch
    {
        JsonValueKind.String => Clean(value.GetString() ?? "", limit),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => Clean(value.GetRawText(), limit),
        _ => "",
    };

    public static string Clean(string value, int limit)
    {
        string clean = string.Concat(value.Trim().Where(character => character is '\n' or '\t' ||
            character >= ' ' && character is not '\ufffe' and not '\uffff'));
        if (clean.Length <= limit) return clean;
        return clean[..(char.IsHighSurrogate(clean[limit - 1]) ? limit - 1 : limit)].TrimEnd();
    }

    public static JsonElement[] Array(JsonElement parent, string name, int limit) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out JsonElement value) ? Array(value, limit) : [];

    public static JsonElement[] Array(JsonElement value, int limit)
    {
        if (value.ValueKind != JsonValueKind.Array) return [];
        if (value.GetArrayLength() > limit) throw new InferenceException($"This preset accepts up to {limit} entries.");
        return value.EnumerateArray().ToArray();
    }

    public static string[] Strings(JsonElement parent, string name, int limit, int length) =>
        Array(parent, name, limit).Select(item => Scalar(item, length)).ToArray();
}
