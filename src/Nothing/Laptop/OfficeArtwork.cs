using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing;

internal static partial class OfficeArtwork
{
    public static (string[] Approved, string[] Rejected) Read(JsonElement section)
    {
        var accepted = new List<string>();
        var rejected = new List<string>();
        foreach (JsonElement image in Candidates(section))
        {
            bool described = image.ValueKind == JsonValueKind.Object;
            string prompt = described ? PresetJson.Text(image, "prompt", 760) :
                image.ValueKind == JsonValueKind.String ? PresetJson.Scalar(image, 760) : "";
            if (EmptyPrompt().IsMatch(prompt)) continue;
            string purpose = described ? PresetJson.Text(image, "purpose", 40).ToLowerInvariant() : "";
            string requestedImage = Exclusions().Replace(prompt, "");
            if (InstructionalImage().IsMatch(requestedImage) || ExplanatoryComposition().IsMatch(requestedImage) ||
                described && purpose is not ("decoration" or "supplementary" or "background"))
            {
                rejected.Add(requestedImage);
                continue;
            }
            // Older replies send strings. Only accept them when they describe ordinary artwork or photography.
            if (ArtworkSubject().IsMatch(requestedImage) || described && requestedImage.Any(char.IsLetter))
                accepted.Add(prompt);
            else
                rejected.Add(requestedImage);
        }
        return (accepted.ToArray(), rejected.ToArray());
    }

    public static PresetData? ReadLabeledFlow(string[] rejected)
    {
        foreach (string prompt in rejected)
        {
            Match arrow = FlowArrow().Match(prompt);
            if (!arrow.Success) continue;
            int separator = prompt.LastIndexOfAny([':', '\n'], arrow.Index);
            if (separator < 0) continue;
            string[] labels = FlowArrow().Split(prompt[(separator + 1)..])
                .Select(part => part.Trim(' ', '\t', '.', ',', ';', '\'', '"', '“', '”')).ToArray();
            if (labels.Length is < 2 or > 8 || labels.Any(label =>
                label.Length is < 2 or > 64 || !label.Any(char.IsLetter) ||
                label.Contains('\n') || label.Contains(':'))) continue;
            return new("flowchart", "", "", [], [], [], [], [], labels.Select(label => new PresetItem(label, "")).ToArray());
        }
        return null;
    }

    private static IEnumerable<JsonElement> Candidates(JsonElement section)
    {
        JsonElement[] artwork = PresetJson.Array(section, "artwork", int.MaxValue);
        JsonElement[] images = PresetJson.Array(section, "images", int.MaxValue);
        if (section.TryGetProperty("artwork", out JsonElement singleArt) && singleArt.ValueKind == JsonValueKind.Object)
            yield return singleArt;
        if (section.TryGetProperty("image", out JsonElement single) &&
            !images.Any(image => image.ValueKind == single.ValueKind && image.GetRawText() == single.GetRawText()))
            yield return single;
        foreach (JsonElement image in images.Concat(artwork)) yield return image;
    }

    [GeneratedRegex(@"^(?:none|no (?:images?|illustrations?|artwork)(?: (?:needed|required|here|for (?:this|the) slide))?|n/?a|not applicable|null|false|omit|text[ -]only|[-—])?[.!]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyPrompt();

    [GeneratedRegex(@"[→⇒➜⟶]|--?>")]
    private static partial Regex FlowArrow();

    // Strip only explicit exclusions so “no text, but include a diagram” still requests a diagram.
    [GeneratedRegex(@"\b(?:no|without|avoid|exclude|free of)\s+(?:(?:any|all)\s+)?(?:(?:readable\s+)?(?:text|lettering|letters|words|numbers?|captions?|labels?|titles?|annotations?|charts?|diagrams?|logos?|watermarks?)(?:\s*,\s*|\s+and\s+|\s+or\s+)?)+|\b(?:text|label|letter|watermark|word)[ -]free\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Exclusions();

    [GeneratedRegex(@"\b(?:flow[ -]?charts?|diagrams?|schematics?|blueprints?|info[ -]?graphics?|mind[ -]?maps?|concept[ -]?maps?|fishbone|decision[ -]?trees?|data[ -]?visuali[sz]ations?|organi[sz]ation[ -]?charts?|plots?|graphs?|charts?|tables?|slides?|slideshows?|wireframes?|screenshots?|dashboards?|screens? of|UI mockups?|illustrated instructions?|instructional|educational posters?|explain\w*|tutorials?|step[ -]by[ -]step|teaching aid|pictorial guide|visual summar(?:y|ies)|label(?:led|ed|s)|annotations?|text|typography|calligraphy|lettering|quotes?|captions?|headlines?|inscriptions?|emblazoned|signs? (?:saying|reading|with)|words? (?:saying|reading)|printed|(?:draw|write|include|display|show)\s+[“""']|visual(?:ly)? (?:summari[sz]\w*|compare|teach|describe|demonstrat\w*)|(?:show\w*|depict\w*|illustrat\w*|visuali[sz]\w*|representation of)\s+(?:how|(?:the\s+)?(?:workflow|pipeline|process|architecture|algorithm))|مخطط)\b|流程[图圖]|示意[图圖]|フローチャート|\u092b\u094d\u0932\u094b\u091a\u093e\u0930\u094d\u091f|[→⇒➜⟶]|--?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstructionalImage();

    [GeneratedRegex(@"\b(?:photographs?|photography|photo|portrait|paintings?|illustrations?|artwork|abstract|landscape|cityscape|background|backdrop|textures?|gradient|pattern|scene|visual motif|decorative|watercolou?r|gouache|still life|isometric|\dD render)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtworkSubject();

    [GeneratedRegex(@"\blogos?\b|\b(?:show\w*|represent\w*|depict\w*|illustrat\w*|compar\w*|visuali[sz]\w*)\b.{0,110}\b(?:progression|sequences?|workflow|pipelines?|relationships?|(?:the\s+)?(?:different\s+)?(?:types|stages|steps|categories|levels)\s+(?:of|in)|data\s+types|structured\s*,\s*unstructured|beginner\s+to\s+advanced)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplanatoryComposition();
}
