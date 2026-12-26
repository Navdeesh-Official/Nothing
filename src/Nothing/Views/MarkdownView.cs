using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdTable = Markdig.Extensions.Tables.Table;
using MdRow = Markdig.Extensions.Tables.TableRow;
using MdCell = Markdig.Extensions.Tables.TableCell;
using DocumentList = System.Windows.Documents.List;
using DocumentTable = System.Windows.Documents.Table;
using DocumentBlock = System.Windows.Documents.Block;
using DocumentInline = System.Windows.Documents.Inline;

namespace Nothing;

internal static class MarkdownView
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();
    private static Brush Brush(string value) => (Brush)Application.Current.FindResource(value);
    private static FontFamily Font(string value) => (FontFamily)Application.Current.FindResource(value);

    public static Parsed Prepare(string text) => new(text, Markdown.Parse(text, Pipeline));
    internal sealed record Parsed(string Text, MarkdownDocument Document);

    public static RichTextBox Create(string markdown, bool user, Action<string> copy)
    {
        FlowDocument document = NewDocument();
        AddBlocks(document.Blocks, Markdown.Parse(markdown, Pipeline), copy);
        if (document.Blocks.Count == 0) document.Blocks.Add(new Paragraph(new Run(markdown)));
        if (document.Blocks.LastBlock is { } last) last.Margin = new Thickness(0);
        return NewViewer(document, user ? "Prompt message" : "Response message");
    }

    private static FlowDocument NewDocument() => new()
    {
        PagePadding = new Thickness(0), FontFamily = Font("UiFont"), FontSize = 14,
        Foreground = Brush("Ink"), LineHeight = 21, TextAlignment = TextAlignment.Left,
    };

    private static RichTextBox NewViewer(FlowDocument document, string name)
    {
        var view = new RichTextBox(document)
        {
            IsReadOnly = true, IsDocumentEnabled = true, BorderThickness = new Thickness(0), Padding = new Thickness(0),
            Background = Brushes.Transparent, Foreground = Brush("Ink"), SelectionBrush = Brush("Accent"),
            SelectionOpacity = 0.34, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            AcceptsTab = false, IsUndoEnabled = false, FocusVisualStyle = null,
        };
        AutomationProperties.SetName(view, name);
        return view;
    }

    internal sealed class Live
    {
        private readonly FlowDocument _document = NewDocument();
        private readonly Action<string> _copy;
        private readonly List<PaintedBlock> _painted = [];
        private string _source = "";
        private bool _containsReferences;

        public RichTextBox View { get; }
        public string Text => _source;

        public Live(Action<string> copy, bool thinking = false)
        {
            _copy = copy;
            View = NewViewer(_document, thinking ? "Streaming thinking" : "Streaming response");
            AutomationProperties.SetAutomationId(View, thinking ? "NothingLiveThinking" : "NothingLiveMarkdown");
        }

        public bool Update(Parsed update)
        {
            string markdown = update.Text;
            if (markdown == _source || View.IsMouseCaptureWithin) return false;
            MarkdownDocument parsed = update.Document;
            bool containsReferences = parsed.Any(block => block is LinkReferenceDefinitionGroup);
            int retain = 0;
            if (!_containsReferences && !containsReferences && markdown.StartsWith(_source, StringComparison.Ordinal))
            {
                // The last block may still absorb more text or change type as its Markdown closes.
                int count = Math.Min(_painted.Count - 1, parsed.Count);
                while (retain < count && _painted[retain].Matches(parsed[retain])) retain++;
            }

            View.BeginChange();
            try
            {
                if (_document.Blocks.LastBlock is { } oldTail &&
                    _painted.LastOrDefault(block => block.Element == oldTail) is { } tail)
                    oldTail.Margin = tail.Margin;
                if (_painted.Count == 0) _document.Blocks.Clear();
                for (int index = _painted.Count - 1; index >= retain; index--)
                {
                    if (_painted[index].Element is { } obsolete) _document.Blocks.Remove(obsolete);
                    _painted.RemoveAt(index);
                }
                for (int index = retain; index < parsed.Count; index++)
                {
                    Markdig.Syntax.Block source = parsed[index];
                    DocumentBlock? built = RenderBlock(source, _copy);
                    if (built is not null) _document.Blocks.Add(built);
                    _painted.Add(new(source.GetType(), source.Span, built, built?.Margin ?? new Thickness(0)));
                }
                if (_document.Blocks.LastBlock is { } last) last.Margin = new Thickness(0);
            }
            finally { View.EndChange(); }

            _source = markdown;
            _containsReferences = containsReferences;
            return true;
        }

        private sealed record PaintedBlock(Type Kind, SourceSpan Span, DocumentBlock? Element, Thickness Margin)
        {
            public bool Matches(Markdig.Syntax.Block other) =>
                Kind == other.GetType() && Span.Start == other.Span.Start && Span.End == other.Span.End;
        }
    }

    private static void AddBlocks(BlockCollection destination, ContainerBlock source, Action<string> copy)
    {
        foreach (Markdig.Syntax.Block block in source)
            if (RenderBlock(block, copy) is { } rendered) destination.Add(rendered);
    }

    private static DocumentBlock? RenderBlock(Markdig.Syntax.Block block, Action<string> copy) => block switch
    {
        HeadingBlock heading => ParagraphFor(heading.Inline, size: Math.Max(15, 24 - 2 * heading.Level), strong: true),
        ParagraphBlock paragraph => ParagraphFor(paragraph.Inline),
        CodeBlock code => CodeFor(code, copy),
        ListBlock list => ListFor(list, copy),
        QuoteBlock quote => QuoteFor(quote, copy),
        MdTable table => TableFor(table, copy),
        ThematicBreakBlock => new BlockUIContainer(new Border { Height = 1, Background = Brush("Line") })
            { Margin = new Thickness(0, 6, 0, 10) },
        LinkReferenceDefinitionGroup => null,
        ContainerBlock container => RenderGroup(container, copy),
        LeafBlock leaf => new Paragraph(new Run(leaf.Lines.ToString())) { Margin = new Thickness(0, 0, 0, 8) },
        _ => null,
    };

    private static Section? RenderGroup(ContainerBlock group, Action<string> copy)
    {
        var section = new Section();
        AddBlocks(section.Blocks, group, copy);
        return section.Blocks.Count > 0 ? section : null;
    }

    private static Paragraph ParagraphFor(ContainerInline? content, double size = 14, bool strong = false)
    {
        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 0, 0, 8),
            FontSize = size,
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        };
        if (content is not null) AddInlines(paragraph.Inlines, content);
        return paragraph;
    }

    private static void AddInlines(InlineCollection destination, ContainerInline source)
    {
        for (Markdig.Syntax.Inlines.Inline? node = source.FirstChild; node is not null; node = node.NextSibling)
        {
            DocumentInline? inline = node switch
            {
                LiteralInline text => new Run(text.Content.ToString()),
                CodeInline code => new Run(code.Content)
                {
                    FontFamily = Font("MonoFont"), FontSize = 12.5,
                    Background = Brush("Hover"), Foreground = Brush("Accent"),
                },
                LineBreakInline => new LineBreak(),
                EmphasisInline emphasis => EmphasisFor(emphasis),
                LinkInline link => LinkFor(link),
                AutolinkInline auto => UrlText(auto.Url),
                HtmlEntityInline entity => new Run(entity.Transcoded.ToString()),
                HtmlInline html => new Run(html.Tag),
                _ => null,
            };
            if (inline is not null) destination.Add(inline);
            else if (node is ContainerInline nested) AddInlines(destination, nested);
        }
    }

    private static DocumentInline EmphasisFor(EmphasisInline emphasis)
    {
        var span = new Span();
        if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeights.SemiBold;
        else span.FontStyle = FontStyles.Italic;
        AddInlines(span.Inlines, emphasis);
        return span;
    }

    private static DocumentInline LinkFor(LinkInline link)
    {
        var label = new Span();
        AddInlines(label.Inlines, link);
        if (link.IsImage)
        {
            label.FontStyle = FontStyles.Italic;
            return label;
        }
        if (SafeUrl(link.Url) is not { } address)
            return label;
        return MakeLink(address, label);
    }

    private static DocumentInline UrlText(string text) =>
        SafeUrl(text) is { } uri ? MakeLink(uri, new Run(text)) : new Run(text);

    private static Uri? SafeUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
        (uri.Scheme == "https" || uri.Scheme == "http") ? uri : null;

    private static Hyperlink MakeLink(Uri uri, DocumentInline label)
    {
        var link = new Hyperlink(label) { NavigateUri = uri, ToolTip = uri.AbsoluteUri, Foreground = Brush("Accent") };
        link.RequestNavigate += (_, args) =>
        {
            try { Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { }
            args.Handled = true;
        };
        return link;
    }

    private static DocumentList ListFor(ListBlock source, Action<string> copy)
    {
        var list = new DocumentList
        {
            Margin = new Thickness(0, 1, 0, 9), Padding = new Thickness(source.IsOrdered ? 30 : 20, 0, 0, 0),
            MarkerStyle = source.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
        };
        if (source.IsOrdered && int.TryParse(source.OrderedStart, out int start) && start > 0)
            list.StartIndex = start;
        foreach (ListItemBlock entry in source.OfType<ListItemBlock>())
        {
            var item = new ListItem();
            AddBlocks(item.Blocks, entry, copy);
            if (item.Blocks.LastBlock is { } last) last.Margin = new Thickness(0, 0, 0, 3);
            list.ListItems.Add(item);
        }
        return list;
    }

    private static Section QuoteFor(QuoteBlock quote, Action<string> copy)
    {
        var section = new Section
        {
            Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(10, 0, 0, 0),
            BorderBrush = Brush("Line"), BorderThickness = new Thickness(2, 0, 0, 0), Foreground = Brush("Secondary"),
        };
        AddBlocks(section.Blocks, quote, copy);
        return section;
    }

    private static DocumentTable TableFor(MdTable source, Action<string> copy)
    {
        var table = new DocumentTable { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 10) };
        var rows = new TableRowGroup();
        foreach (MdRow row in source.OfType<MdRow>())
        {
            var targetRow = new System.Windows.Documents.TableRow();
            foreach (MdCell cell in row.OfType<MdCell>())
            {
                var target = new System.Windows.Documents.TableCell
                {
                    Padding = new Thickness(6, 4, 6, 2), BorderThickness = new Thickness(0, 0, 1, 1),
                    BorderBrush = Brush("Line"), Background = Brush(row.IsHeader ? "Raised" : "Panel"),
                    FontWeight = row.IsHeader ? FontWeights.SemiBold : FontWeights.Normal,
                };
                AddBlocks(target.Blocks, cell, copy);
                targetRow.Cells.Add(target);
            }
            rows.Rows.Add(targetRow);
        }
        table.RowGroups.Add(rows);
        return table;
    }

    private static BlockUIContainer CodeFor(CodeBlock code, Action<string> copy)
    {
        string text = code.Lines.ToString();
        string language = code is FencedCodeBlock { Info.Length: > 0 } fence ? fence.Info : "Code";
        var header = new DockPanel { Background = Brush("Raised"), LastChildFill = true, Height = 30 };
        var button = new Button
        {
            Content = "Copy code", Style = (Style)Application.Current.FindResource("ActionButton"),
            MinHeight = 24, Margin = new Thickness(1, 2, 4, 2), ToolTip = "Copy code",
        };
        button.Click += (_, _) => copy(text);
        DockPanel.SetDock(button, Dock.Right);
        header.Children.Add(button);
        header.Children.Add(new TextBlock
        {
            Text = language, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Font("MonoFont"),
            FontSize = 11, Foreground = Brush("Secondary"), Margin = new Thickness(9, 0, 3, 0),
        });
        var surface = new StackPanel();
        surface.Children.Add(header);
        surface.Children.Add(CodeSyntax.View(text, language));
        return new BlockUIContainer(new Border
        {
            BorderBrush = Brush("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Background = Brush("Panel"), Child = surface,
        }) { Margin = new Thickness(0, 2, 0, 9) };
    }
}
