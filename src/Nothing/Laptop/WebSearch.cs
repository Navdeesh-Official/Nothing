using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Nothing;

internal sealed record SearchResults(string Provider, SearchHit[] Hits)
{
    public string Context => string.Join("\n\n", Hits.Select((result, index) =>
        $"[{index + 1}] {result.Title}\n{result.Url.AbsoluteUri}\n{result.Snippet}"));
}

internal sealed partial class WebSearch : IDisposable
{
    public const int MaximumResults = 20;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<SearchResults> FindAsync(string query, int limit, CancellationToken cancellation)
    {
        query = Whitespace().Replace(query, " ").Trim();
        if (query.Length == 0)
            throw new InferenceException("Provide a nonempty search query.");
        if (query.Length > 500)
            throw new InferenceException("Use a shorter web search query.");

        string encoded = Uri.EscapeDataString(query);
        var sources = new (string Name, string Url, Func<string, IEnumerable<SearchHit>> Read)[]
        {
            ("DuckDuckGo", "https://html.duckduckgo.com/html/?q=" + encoded, ReadHtml),
            ("Bing", "https://www.bing.com/search?format=rss&q=" + encoded, ReadRss),
        };
        foreach (var source in sources)
        {
            try
            {
                string? body = await Download(source.Url, cancellation).ConfigureAwait(false);
                if (body is null) continue;
                SearchHit[] hits = source.Read(body).DistinctBy(hit => hit.Url).Take(limit).ToArray();
                if (hits.Length > 0) return new(source.Name, hits);
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested &&
                error is HttpRequestException or IOException or OperationCanceledException or XmlException or RegexMatchTimeoutException)
            {
                // Each public endpoint may be temporarily unavailable.
            }
        }
        cancellation.ThrowIfCancellationRequested();
        throw new InferenceException("Web search returned no usable results. Check the connection or try a different query.");
    }

    private async Task<string?> Download(string url, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(11));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var text = new StringBuilder();
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false)) > 0)
        {
            if (text.Length + count > 1_500_000) return null;
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    private static IEnumerable<SearchHit> ReadHtml(string html)
    {
        SearchHit? pending = null;
        foreach (Match node in Anchor().Matches(html))
        {
            string attributes = node.Groups["attr"].Value;
            if (TitleClass().IsMatch(attributes))
            {
                if (pending is not null) yield return pending;
                string title = Plain(node.Groups["text"].Value, 170);
                Uri? link = ParseLink(Href().Match(attributes).Groups[1].Value);
                pending = title.Length > 0 && link is not null ? new(title, "", link) : null;
            }
            else if (pending is not null && SnippetClass().IsMatch(attributes))
            {
                yield return pending with { Snippet = Plain(node.Groups["text"].Value, 340) };
                pending = null;
            }
        }
        if (pending is not null) yield return pending;
    }

    private static IEnumerable<SearchHit> ReadRss(string xml)
    {
        using var source = new StringReader(xml);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_500_000,
        });
        foreach (XElement item in XDocument.Load(reader).Descendants("item"))
        {
            string title = Plain((string?)item.Element("title") ?? "", 170);
            Uri? target = ParseLink((string?)item.Element("link") ?? "");
            if (title.Length == 0 || target is null) continue;
            yield return new(title, Plain((string?)item.Element("description") ?? "", 340), target);
        }
    }

    private static Uri? ParseLink(string value)
    {
        string decoded = WebUtility.HtmlDecode(value);
        if (decoded.StartsWith("//", StringComparison.Ordinal)) decoded = "https:" + decoded;
        if (!Uri.TryCreate(decoded, UriKind.Absolute, out Uri? link)) return null;
        if (link.Host.EndsWith("duckduckgo.com", StringComparison.OrdinalIgnoreCase) && link.AbsolutePath == "/l/")
        {
            string? redirect = link.Query.TrimStart('?').Split('&')
                .FirstOrDefault(item => item.StartsWith("uddg=", StringComparison.Ordinal));
            if (redirect is null || !Uri.TryCreate(WebUtility.UrlDecode(redirect[5..]), UriKind.Absolute, out link)) return null;
        }
        return link.Scheme is "https" or "http" && link.UserInfo.Length == 0 ? link : null;
    }

    private static string Plain(string value, int maximum)
    {
        string text = Whitespace().Replace(WebUtility.HtmlDecode(Tag().Replace(value, "")), " ").Trim();
        return text.Length <= maximum ? text : text[..maximum].TrimEnd() + "…";
    }

    public void Dispose() => _http.Dispose();

    [GeneratedRegex("""<a\b(?<attr>[^>]{1,3500})>(?<text>[\s\S]{0,6000}?)</a>""", RegexOptions.IgnoreCase, 1500)]
    private static partial Regex Anchor();
    [GeneratedRegex("""\bclass\s*=\s*["'][^"']*\bresult__a\b""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex TitleClass();
    [GeneratedRegex("""\bclass\s*=\s*["'][^"']*\bresult__snippet\b""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex SnippetClass();
    [GeneratedRegex("""\bhref\s*=\s*["']([^"']+)""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Href();
    [GeneratedRegex("<[^>]*>", RegexOptions.None, 1000)]
    private static partial Regex Tag();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
