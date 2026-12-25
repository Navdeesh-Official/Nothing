using System;
using System.Linq;
using System.Text.Json.Serialization;

namespace Nothing;

internal sealed record DocumentAttachment(Guid Id, string Name, string Unit, DocumentSection[] Sections)
{
    [JsonIgnore]
    public int? TotalSections { get; init; }

    [JsonIgnore]
    public bool HasVisuals => Sections.Any((DocumentSection section) => section.Visual != null);

    [JsonIgnore]
    public int SectionCount => TotalSections ?? Sections.Length;

    [JsonIgnore]
    public string Caption => $"{Name} · {SectionCount} {Unit}{((SectionCount == 1) ? "" : "s")}";

    public string Label(DocumentSection section)
    {
        return $"[{Name}, {Unit} {section.Number} of {SectionCount}]";
    }

    public string Content(DocumentSection section)
    {
        return Label(section) + "\n" + section.Text;
    }

    public DocumentAttachment Excerpt(DocumentSection[] sections)
    {
        return this with
        {
            Sections = sections,
            TotalSections = SectionCount
        };
    }
}
