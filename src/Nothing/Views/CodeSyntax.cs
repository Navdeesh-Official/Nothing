using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;

namespace Nothing;

internal static partial class CodeSyntax
{
    private static readonly Brush Comments = Color(0xA2, 0xBE, 0x91);
    private static readonly Brush Strings = Color(0xF3, 0xB1, 0x97);
    private static readonly Brush Numbers = Color(0xB7, 0xDA, 0xAD);
    private static readonly Brush Keywords = Color(0xCA, 0xB4, 0xFF);
    private static readonly Brush Names = Color(0x91, 0xDB, 0xF5);
    private static readonly Brush Directives = Color(0xF2, 0xD3, 0x83);

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["python"] = ".py", ["py"] = ".py", ["python3"] = ".py",
        ["csharp"] = ".cs", ["c#"] = ".cs", ["cs"] = ".cs", ["csx"] = ".cs",
        ["javascript"] = ".js", ["js"] = ".js", ["jsx"] = ".js", ["javascriptreact"] = ".js",
        ["typescript"] = ".ts", ["ts"] = ".ts", ["tsx"] = ".ts",
        ["shell"] = ".sh", ["bash"] = ".sh", ["sh"] = ".sh", ["zsh"] = ".sh",
        ["powershell"] = ".ps1", ["ps"] = ".ps1", ["pwsh"] = ".ps1",
        ["html"] = ".html", ["xml"] = ".xml", ["xaml"] = ".xaml", ["svg"] = ".xml",
        ["json"] = ".json", ["jsonc"] = ".json", ["yaml"] = ".yaml", ["yml"] = ".yaml",
        ["c"] = ".c", ["cpp"] = ".cpp", ["c++"] = ".cpp", ["java"] = ".java", ["kotlin"] = ".kt",
        ["go"] = ".go", ["rust"] = ".rs", ["rs"] = ".rs", ["ruby"] = ".rb", ["rb"] = ".rb",
        ["sql"] = ".sql", ["css"] = ".css", ["scss"] = ".css",
    };

    public static RichTextBox View(string text, string language)
    {
        Brush ink = Resource<Brush>("Ink");
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0), FontFamily = Resource<FontFamily>("MonoFont"),
            FontSize = 12.5, Foreground = ink, LineHeight = 20,
        };
        var paragraph = new Paragraph { Margin = new Thickness(0) };
        document.Blocks.Add(paragraph);
        string id = language.Trim().Split(' ', '\t', ',')[0];
        HighlightingManager manager = HighlightingManager.Instance;
        IHighlightingDefinition? definition = Extensions.TryGetValue(id, out string? extension)
            ? manager.GetDefinitionByExtension(extension) : manager.GetDefinition(id);
        if (definition is not null)
            AddHighlightedLines(paragraph, text, definition);
        else if (Extensions.ContainsKey(id))
            AddCommonTokens(paragraph, text);
        else
            paragraph.Inlines.Add(new Run(text));

        var viewer = new RichTextBox(document)
        {
            IsReadOnly = true, Padding = new Thickness(9, 7, 9, 8), BorderThickness = new Thickness(0),
            Background = Resource<Brush>("Panel"), Foreground = ink, SelectionBrush = ink, SelectionOpacity = 0.33,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null,
        };
        AutomationProperties.SetName(viewer, $"{language} code");
        return viewer;
    }

    private static void AddHighlightedLines(Paragraph paragraph, string text, IHighlightingDefinition definition)
    {
        var code = new TextDocument(text);
        using var highlighter = new DocumentHighlighter(code, definition);
        foreach (DocumentLine line in code.Lines)
        {
            if (line.LineNumber > 1) paragraph.Inlines.Add(new LineBreak());
            var colors = new Brush?[line.Length];
            foreach (HighlightedSection section in highlighter.HighlightLine(line.LineNumber).Sections)
            {
                Brush? brush = TokenColor(section.Color);
                if (brush is not null)
                    Array.Fill(colors, brush, section.Offset - line.Offset, section.Length);
            }
            for (int start = 0; start < colors.Length;)
            {
                int end = start + 1;
                while (end < colors.Length && colors[end] == colors[start]) end++;
                AddRun(paragraph, text.Substring(line.Offset + start, end - start), colors[start]);
                start = end;
            }
        }
    }

    private static Brush? TokenColor(HighlightingColor color)
    {
        string name = color.Name?.ToLowerInvariant() ?? "";
        if (name.Contains("comment")) return Comments;
        if (name.Contains("string") || name.Contains("char")) return Strings;
        if (name.Contains("number") || name.Contains("digit") || name.Contains("constant")) return Numbers;
        if (name.Contains("keyword") || name.Contains("flow") || name.Contains("control")) return Keywords;
        if (name.Contains("type") || name.Contains("function") || name.Contains("method") ||
            name.Contains("position") || name.Contains("element") || name.Contains("variable")) return Names;
        if (name.Contains("preprocess") || name.Contains("attribute") || name.Contains("operator")) return Directives;
        System.Windows.Media.Color? raw = color.Foreground?.GetColor(null);
        if (raw is not { } value) return null;
        if (value.G > value.R * 1.18 && value.G > value.B * 1.18) return Comments;
        if (value.R > value.G * 1.2 && value.R > value.B * 1.08) return Strings;
        if (value.B > value.R * 1.15) return Keywords;
        return value.R == value.G && value.G == value.B ? null : Names;
    }

    private static void AddCommonTokens(Paragraph paragraph, string text)
    {
        int cursor = 0;
        foreach (Match match in Tokens().Matches(text))
        {
            AddRun(paragraph, text[cursor..match.Index], null);
            Brush color = match.Groups["comment"].Success ? Comments
                : match.Groups["text"].Success ? Strings
                : match.Groups["number"].Success ? Numbers : Keywords;
            AddRun(paragraph, match.Value, color);
            cursor = match.Index + match.Length;
        }
        AddRun(paragraph, text[cursor..], null);
    }

    private static void AddRun(Paragraph paragraph, string text, Brush? color)
    {
        if (text.Length == 0) return;
        var run = new Run(text);
        if (color is not null) run.Foreground = color;
        paragraph.Inlines.Add(run);
    }

    private static T Resource<T>(string key) => (T)Application.Current.FindResource(key);

    private static Brush Color(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    [GeneratedRegex("""(?<comment>//[^\r\n]*|\#[^\r\n]*|/\*[\s\S]*?\*/|<!--[ \s\S]*?-->)|(?<text>"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*')|(?<number>\b(?:0x[0-9a-fA-F]+|\d+(?:\.\d+)?)\b)|(?<keyword>\b(?:abstract|async|await|bool|break|case|catch|class|const|continue|def|default|do|echo|else|enum|export|false|fn|for|foreach|from|func|function|if|impl|import|in|interface|lambda|let|match|mod|new|None|null|package|pass|private|pub|public|raise|return|self|static|string|struct|switch|then|this|throw|true|try|type|use|var|void|while|yield)\b)""")]
    private static partial Regex Tokens();
}
