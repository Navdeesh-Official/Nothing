using System.Text.RegularExpressions;

namespace Nothing;

internal sealed partial record OfficeRequest(string? Extension, bool ManualPageBreaks)
{
    public static OfficeRequest FromPrompt(string prompt)
    {
        bool create = CreateFile().IsMatch(prompt) && !DiscussCreation().IsMatch(prompt);
        bool slides = Slides().IsMatch(prompt);
        bool word = Word().IsMatch(prompt);
        string? extension = create && slides != word ? slides ? ".pptx" : ".docx" : null;
        if (extension == ".docx" && OtherFormats().IsMatch(prompt) && !ExplicitWord().IsMatch(prompt)) extension = null;
        return new(extension, ManualPagination().IsMatch(prompt) && !AvoidManualPagination().IsMatch(prompt));
    }

    [GeneratedRegex(@"\b(create|make|generate|write|save|draft|export|build|produce|design|prepare|assemble|turn|convert|compile|give me|send me)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateFile();

    [GeneratedRegex(@"^\s*(?:explain|describe|tell me|show me|can you explain|what is|how (?:can|could|do|does|should|to))\b.{0,100}\b(?:create|make|generate|write|save|export|produce|build)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DiscussCreation();

    [GeneratedRegex(@"\b(?:powerpoint|pptx|presentations?|slide decks?|slides)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Slides();

    [GeneratedRegex(@"\b(?:docx|(?:word\s+)?documents?|word files?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"\b(?:docx|word (?:documents?|files?))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitWord();

    [GeneratedRegex(@"\b(?:pdf|markdown|\.?(?:md|txt|html|rtf|odt))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherFormats();

    [GeneratedRegex(@"\b(?:page[ -]breaks?|(?:new|separate|own|next)\s+pages?|each\s+page|one (?:section|topic|chapter) per page|(?:paginate|split|divide|break|separate)\s+(?:the\s+)?(?:document|guide|chapters?|sections?)\s+(?:into|by)\s+pages)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ManualPagination();

    [GeneratedRegex(@"\b(?:no|without|avoid|skip|remove)\s+(?:manual\s+)?page[ -]breaks?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AvoidManualPagination();
}
