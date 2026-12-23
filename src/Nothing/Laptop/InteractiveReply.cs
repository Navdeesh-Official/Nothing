using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;

namespace Nothing;

internal sealed record ChatWidget(PresetData Data, int[]? Checked = null);

internal sealed partial record InteractiveReply(string Text, ChatWidget[] Widgets)
{
    private static readonly MarkdownPipeline Fences = new MarkdownPipelineBuilder().EnableTrackTrivia().Build();

    public const string Instructions = """
        Write a normal answer. If the user requests a visual or control in chat, include the matching preset. Otherwise use a preset only when helpful.
        Put one preset after the text using the exact nothing-ui fence:
        ```nothing-ui
        {"preset":"bar","title":"Sales","labels":["Jan","Feb"],"values":[3,7],"unit":"kg"}
        ```
        Presets: bar, line, area, pie, donut, scatter, progress use labels and numeric values. Scatter also uses numeric x; progress is 0–100.
        table uses columns and rows. metrics, steps, timeline, checklist, tabs, accordion and choices use items [{"label":"Name","text":"Detail"}].
        Prefer short labels and real data. Keep the answer useful on its own. Use ordinary text when a preset adds little.
        """;

    public static bool AcceptJsonFence(string userPrompt) => VisualRequest().IsMatch(userPrompt) && !CodeRequest().IsMatch(userPrompt);

    public static InteractiveReply Read(string source, bool complete, bool acceptJson = false)
    {
        if (!source.Contains("nothing-ui", StringComparison.OrdinalIgnoreCase) &&
            !(acceptJson && source.Contains("\"preset\"", StringComparison.Ordinal))) return new(source, []);

        var text = new StringBuilder();
        var widgets = new List<ChatWidget>();
        int offset = 0;
        foreach (FencedCodeBlock block in Markdown.Parse(source, Fences).OfType<FencedCodeBlock>())
        {
            bool reserved = string.Equals(block.Info, "nothing-ui", StringComparison.OrdinalIgnoreCase);
            bool generic = acceptJson && string.Equals(block.Info, "json", StringComparison.OrdinalIgnoreCase);
            if (!reserved && !generic) continue;
            int end = block.ClosingFencedCharCount == 0 ? source.Length : Math.Min(source.Length, block.Span.End + 1);
            PresetData? data = generic || complete ? ReadData(block, end - block.Span.Start) : null;
            if (generic && data is null) continue;
            text.Append(source, offset, block.Span.Start - offset);
            offset = end;
            if (complete && widgets.Count < 2 && data is not null) widgets.Add(new(data));
        }
        if (offset == 0) return new(source, []);
        text.Append(source, offset, source.Length - offset);
        string visible = text.ToString().TrimEnd();
        if (complete && string.IsNullOrWhiteSpace(visible) && widgets.Count == 0)
            visible = "The interactive reply couldn't be displayed. Try asking for the information in text.";
        return new(visible, widgets.ToArray());
    }

    private static PresetData? ReadData(FencedCodeBlock block, int length)
    {
        if (length > 16000) return null;
        try
        {
            using JsonDocument objectData = JsonDocument.Parse(block.Lines.ToString());
            return PresetData.Parse(objectData.RootElement);
        }
        catch (Exception error) when (error is JsonException or InferenceException) { return null; }
    }

    public static ChatMessage AddRecentContext(ChatMessage message)
    {
        if (message.Widgets is not { Length: > 0 } widgets) return message;
        string context = string.Join("\n", widgets.Select(widget => Brief(widget.Data)));
        string text = message.Text.Length == 0 ? context : message.Text + "\n\n" + context;
        return message with { Text = text };
    }

    private static string Brief(PresetData data)
    {
        IEnumerable<string> entries = data.IsNumeric ? data.Labels.Select((label, index) =>
                $"{label}: {(data.Preset == "scatter" ? $"x {data.X[index]:G5}, " : "")}{data.FormatValue(index)}") :
            data.Preset == "table" ? new[] { string.Join(" / ", data.Columns) }.Concat(data.Rows.Select(row => string.Join(" / ", row))) :
            data.Items.Select(item => item.Text.Length == 0 ? item.Label : item.Label + ": " + item.Text);
        return $"Shown in the {data.Preset} preset: " + (data.Title.Length == 0 ? "" : data.Title + " · ") +
            PresetJson.Clean(string.Join("; ", entries), 750);
    }

    [GeneratedRegex(@"\b(interactive|charts?|plots?|graphs?|visuali[sz](e|ation)|tables?|checklists?|timelines?|dashboards?|tabs|accordions?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VisualRequest();

    [GeneratedRegex(@"\b(json|code|schema|snippet|serialize|api)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeRequest();
}
