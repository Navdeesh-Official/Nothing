using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Nothing;

internal sealed record OfficeRun(string Text, bool Bold = false, bool Italic = false, bool Code = false, Uri? Link = null);

internal static class OfficeInline
{
    public static IEnumerable<OfficeRun> Read(string text)
    {
        if (text.IndexOfAny(['*', '_', '[', '`', '<', '\\', '&']) < 0) return [new(text)];
        MarkdownDocument parsed = Markdown.Parse(text);
        if (parsed.Count != 1 || parsed[0] is not ParagraphBlock { Inline: { } paragraph }) return [new(text)];
        return Visit(paragraph, new(""));
    }

    private static IEnumerable<OfficeRun> Visit(ContainerInline container, OfficeRun style)
    {
        foreach (Inline inline in container)
        {
            switch (inline)
            {
                case LiteralInline text:
                    yield return style with { Text = text.Content.ToString() };
                    break;
                case CodeInline code:
                    yield return style with { Text = code.Content, Code = true };
                    break;
                case EmphasisInline emphasis:
                    foreach (OfficeRun run in Visit(emphasis, style with
                    {
                        Bold = style.Bold || emphasis.DelimiterCount >= 2,
                        Italic = style.Italic || emphasis.DelimiterCount % 2 != 0,
                    })) yield return run;
                    break;
                case LinkInline link:
                    foreach (OfficeRun run in Visit(link, style with { Link = link.IsImage ? null : WebUri(link.Url) }))
                        yield return run;
                    break;
                case AutolinkInline link:
                    yield return style with { Text = link.Url, Link = WebUri(link.Url) };
                    break;
                case HtmlEntityInline entity:
                    yield return style with { Text = entity.Transcoded.ToString() };
                    break;
                case HtmlInline markup:
                    yield return style with { Text = markup.Tag };
                    break;
                case ContainerInline nested:
                    foreach (OfficeRun run in Visit(nested, style)) yield return run;
                    break;
            }
        }
    }

    private static Uri? WebUri(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme is "https" or "http" ? uri : null;
}
