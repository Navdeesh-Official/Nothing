using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing;

internal enum OfficeLayout { Standard, Cover, Columns, Cards, Quote, Process, Timeline, Data, ImageLeft, ImageRight, Gallery }

internal sealed record OfficeTheme(string Name, string Paper, string Ink, string Muted, string Accent,
    string AccentLight, string Surface, string Line, string Hero, string HeroInk, string HeadingFont, string BodyFont)
{
    public static readonly OfficeTheme[] All =
    [
        new("studio", "FBFAF7", "25211D", "5F554D", "9B4030", "E89B82", "F4EAE3", "E6D8CD", "30241F", "FFF3EB", "Georgia", "Aptos"),
        new("midnight", "101C36", "F3F6FF", "BCCBE5", "8BBEFD", "A2D9FF", "1C2F50", "47618B", "0B1326", "F3F6FF", "Aptos Display", "Aptos"),
        new("botanical", "F8FAF6", "1A3026", "465D50", "20664A", "A9D6B7", "E4EFE6", "C8DBCE", "1B3C30", "EAF8EE", "Georgia", "Aptos"),
        new("editorial", "FCF8EE", "332626", "675557", "8E3557", "F0ABC8", "F4E5E7", "E7D1D7", "472535", "FFF1F7", "Georgia", "Cambria"),
        new("ocean", "F3F9FC", "163145", "405E70", "17688A", "99D7EB", "E0F0F7", "C1DCE8", "153F56", "EBFAFF", "Aptos Display", "Aptos"),
        new("ember", "FFFAF2", "3C2B21", "655044", "A04C1C", "FFCA8B", "F9EBD8", "EBD7BF", "4C281D", "FFF5E7", "Aptos Display", "Aptos"),
        new("violet", "FAF8FF", "282139", "584D6D", "6243A2", "CDBBFF", "EFE8FA", "DED2F3", "352550", "F7F1FF", "Aptos Display", "Aptos"),
        new("monochrome", "FAFAFA", "181818", "5B5B5B", "343434", "C9C9C9", "EEEEEE", "D6D6D6", "242424", "FFFFFF", "Aptos Display", "Aptos"),
    ];

    public static OfficeTheme Find(string name) => All.FirstOrDefault(theme => theme.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public OfficeTheme ForPrint() => Name == "midnight"
        ? this with { Paper = "FFFFFF", Ink = "142540", Muted = "486079", Accent = "275A9A", Surface = "EAF1FB", Line = "C8D8EB" }
        : this with { Paper = "FFFFFF" };
}

internal sealed record OfficePage(int Width, int Height, uint MarginX, int MarginY, bool Landscape = false)
{
    public int InnerWidth => Width - (int)MarginX * 2;
    public static OfficePage Find(string name) => name.ToLowerInvariant() switch
    {
        "brief" => new(11906, 16838, 850, 900),
        "handout" => new(11906, 16838, 1440, 1300),
        "landscape" => new(16838, 11906, 960, 920, true),
        "letter" => new(12240, 15840, 1120, 1110),
        _ => new(11906, 16838, 1120, 1110),
    };
}

internal sealed record OfficeImage(string Path, ImageEncoding Encoding, int Width, int Height, string Description);
internal sealed record OfficeImageBatch(Dictionary<string, OfficeImage> Images, int Failed, string? Note = null);
internal delegate Task<OfficeImageBatch> OfficeImageGenerator(string[] prompts, DirectoryInfo scratch,
    Action<int> starting, Action<string> progress, CancellationToken cancellation);

internal sealed record OutlineSection(string Heading, string[] Items, OfficeLayout Layout, PresetData? Visual,
    string[] Images, bool PageBreak)
{
    public PresetData? EffectiveVisual => Visual ?? (Items.Length > 0 && Layout is OfficeLayout.Process or OfficeLayout.Timeline
        ? new(Layout == OfficeLayout.Process ? "steps" : "timeline", "", "", [], [], [], [], [],
            Items.Select(text =>
            {
                int divider = text.IndexOf(" — ", StringComparison.Ordinal);
                return divider > 0 ? new PresetItem(text[..divider], text[(divider + 3)..]) : new PresetItem(text, "");
            }).ToArray()) : null);

    public OfficeLayout LayoutFor(int imageCount) => Layout != OfficeLayout.Standard ? Layout :
        Visual?.Preset switch
        {
            "steps" or "flowchart" => OfficeLayout.Process,
            "timeline" => OfficeLayout.Timeline,
            "metrics" => OfficeLayout.Cards,
            not null => OfficeLayout.Data,
            _ => imageCount > 1 ? OfficeLayout.Gallery : imageCount == 1 ? OfficeLayout.ImageRight : OfficeLayout.Standard,
        };
}

internal sealed partial record ArtifactOutline(string Title, string Subtitle, OfficeTheme Theme, OfficePage Page,
    OutlineSection[] Sections, int OmittedArtwork = 0)
{
    public string[] ImagePrompts => Sections.SelectMany(section => section.Images).Distinct(StringComparer.Ordinal).ToArray();

    public static ArtifactOutline Parse(JsonElement source, bool honorPageBreaks = true, bool isPresentation = false)
    {
        string title = PresetJson.Text(source, "title", 400);
        string subtitle = PresetJson.Text(source, "subtitle", 500);
        var sections = new List<OutlineSection>();
        var missing = new List<string>();
        int omittedArtwork = 0;
        if (title.Length == 0) throw new InferenceException("Provide a document or presentation title.");
        foreach (JsonElement section in PresetJson.Array(source, "sections", int.MaxValue))
        {
            if (section.ValueKind != JsonValueKind.Object) continue;
            string heading = PresetJson.Clean(OfficeContent.First(section, "heading", "title", "name"), 300);
            if (isPresentation) heading = SlideNumberPrefix().Replace(heading, "");
            string[] items = OfficeContent.Read(section).Where(item => !string.Equals(item, heading, StringComparison.OrdinalIgnoreCase)).ToArray();
            string layoutName = PresetJson.Text(section, "layout", 30).Replace("-", "");
            if (!Enum.TryParse(layoutName, ignoreCase: true, out OfficeLayout layout) || !Enum.IsDefined(layout))
                layout = OfficeLayout.Standard;
            if (isPresentation && sections.Count == 0 && layout is OfficeLayout.Standard or OfficeLayout.Cover &&
                CoverHeading().IsMatch(heading))
            {
                layout = OfficeLayout.Cover;
                heading = "";
            }
            if (isPresentation && layout == OfficeLayout.Cover)
                items = items.Where(item => !string.Equals(item, title, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(item, subtitle, StringComparison.OrdinalIgnoreCase) && !UnfilledByline().IsMatch(item)).ToArray();
            PresetData? visual = null;
            if (section.TryGetProperty("visual", out JsonElement data) && data.ValueKind != JsonValueKind.Null &&
                (data.ValueKind != JsonValueKind.String || OfficeContent.First(section, "visual").Length > 0))
                visual = PresetData.Parse(data, office: true);
            (string[] images, string[] rejected) = OfficeArtwork.Read(section);
            omittedArtwork += rejected.Length;
            if (visual is null && items.Length > 0 && layout is OfficeLayout.Standard or OfficeLayout.Process)
                visual = OfficeArtwork.ReadLabeledFlow(rejected);
            string name = heading.Length > 0 ? heading : $"Section {sections.Count + 1}";
            bool pageBreak = honorPageBreaks && section.TryGetProperty("page_break", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;
            bool artLayout = layout is OfficeLayout.ImageLeft or OfficeLayout.ImageRight or OfficeLayout.Gallery;
            if (isPresentation && !artLayout && layout != OfficeLayout.Cover &&
                (visual is { IsChart: false } || layout is OfficeLayout.Process or OfficeLayout.Timeline))
            {
                // Preserve slide space for the native visual. A requested gallery or image layout can still use artwork.
                omittedArtwork += images.Length;
                images = [];
            }
            if (items.Length == 0 && visual is null && layout != OfficeLayout.Cover && !(artLayout && images.Length > 0))
                missing.Add(name);
            sections.Add(new(heading, items, layout, visual, images, pageBreak));
        }
        if (sections.Count == 0)
        {
            string[] body = OfficeContent.Read(source);
            if (body.Length == 0)
                throw new InferenceException("Provide sections with full editable paragraphs in items. A list of headings is not a completed file.");
            sections.Add(new("", body, OfficeLayout.Standard, null, [], false));
        }
        if (missing.Count > 0)
            throw new InferenceException($"Add the full editable paragraphs in items or use a native visual for {SectionNames(missing)}. Submit the complete file again.");
        bool repeatImages = source.TryGetProperty("repeat_images", out JsonElement repeat) && repeat.ValueKind == JsonValueKind.True;
        OutlineSection[] final = repeatImages ? sections.ToArray() : PlaceImages(sections);
        if (final.Any(section => section.Items.Length == 0 && section.Visual is null && section.Images.Length == 0 &&
            section.Layout != OfficeLayout.Cover))
            throw new InferenceException("An image-only section has no unique illustration. Add editable text or use a separate artwork prompt.");
        return new(title, subtitle,
            OfficeTheme.Find(PresetJson.Text(source, "theme", 30)), OfficePage.Find(PresetJson.Text(source, "page", 30)), final, omittedArtwork);
    }

    private static string SectionNames(List<string> names) => string.Join(", ", names.Take(3).Select(name => $"\"{name}\"")) +
        (names.Count > 3 ? $" and {names.Count - 3} more sections" : "");

    private static OutlineSection[] PlaceImages(List<OutlineSection> sections)
    {
        // Small models sometimes copy a single prompt into several sections. Prefer a layout designed to display the image.
        var placement = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < sections.Count; index++)
            foreach (string prompt in sections[index].Images)
                if (!placement.TryGetValue(prompt, out int previous) || ImagePriority(sections[index]) > ImagePriority(sections[previous]))
                    placement[prompt] = index;

        return sections.Select((section, index) => section with
        {
            Images = section.Images.Where(prompt => placement[prompt] == index).Distinct(StringComparer.Ordinal).ToArray(),
        }).ToArray();
    }

    private static int ImagePriority(OutlineSection section) => section.Layout switch
    {
        OfficeLayout.ImageLeft or OfficeLayout.ImageRight or OfficeLayout.Gallery => 3,
        OfficeLayout.Cover => 2,
        OfficeLayout.Standard when section.Visual is null => 1,
        _ => 0,
    };

    [GeneratedRegex(@"^\s*slide\s+\d+\s*[:.)–—-]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlideNumberPrefix();

    [GeneratedRegex(@"^(?:(?:title|cover)(?: slide)?|slide\s+1)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoverHeading();

    [GeneratedRegex(@"^\s*(?:(?:by|presented by)\s*:?\s*)?\[(?:your name|name|presenter|date)\]\s*[.]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnfilledByline();
}
