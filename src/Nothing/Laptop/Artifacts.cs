using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;

namespace Nothing;

internal enum ArtifactFormat { Word, Slides, Html, Markdown, Text, Json, Csv, Xml, Python, JavaScript, Css, Yaml }

internal sealed record ArtifactTarget(ArtifactFormat Format, string Extension, string? Name, string Label)
{
    private static readonly ArtifactTarget[] Formats =
    [
        new(ArtifactFormat.Slides, ".pptx", null, "PowerPoint"),
        new(ArtifactFormat.Word, ".docx", null, "Word"),
        new(ArtifactFormat.Html, ".html", null, "web page"),
        new(ArtifactFormat.Markdown, ".md", null, "Markdown"),
        new(ArtifactFormat.Text, ".txt", null, "text file"),
        new(ArtifactFormat.Json, ".json", null, "JSON"),
        new(ArtifactFormat.Csv, ".csv", null, "CSV"),
        new(ArtifactFormat.Xml, ".xml", null, "XML"),
        new(ArtifactFormat.Python, ".py", null, "Python file"),
        new(ArtifactFormat.JavaScript, ".js", null, "JavaScript file"),
        new(ArtifactFormat.Css, ".css", null, "CSS"),
        new(ArtifactFormat.Yaml, ".yaml", null, "YAML"),
    ];

    public static ArtifactTarget? FromFileName(string filename)
    {
        if (filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        string name = Path.GetFileNameWithoutExtension(filename).Trim(' ', '.');
        string extension = Path.GetExtension(filename);
        ArtifactTarget? target = Formats.FirstOrDefault(format => format.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase));
        return target is null || name.Length == 0 ? null : target with { Name = name };
    }

    public bool IsOffice => Format is ArtifactFormat.Word or ArtifactFormat.Slides;
}

internal sealed class Artifacts(string directory)
{
    public string Write(ArtifactTarget target, string generated, CancellationToken cancellation) =>
        Save(target, output => output.Write(Encoding.UTF8.GetBytes(PrepareText(target.Format, generated))), cancellation);

    public string Write(ArtifactTarget target, ArtifactOutline outline, IReadOnlyDictionary<string, OfficeImage> images,
        CancellationToken cancellation) => Save(target, output =>
    {
        if (target.Format == ArtifactFormat.Slides) new OfficeSlides(outline, images, cancellation).Write(output);
        else new OfficeWord(outline, images, cancellation).Write(output);
    }, cancellation);

    private string Save(ArtifactTarget target, Action<Stream> write, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string basename = SafeName(target.Name ?? "Nothing artifact");
        Directory.CreateDirectory(directory);
        string stage = Path.Combine(directory, $".nothing-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                try
                {
                    write(output);
                }
                catch (OpenXmlPackageException error)
                {
                    throw new InferenceException($"Couldn't write the {target.Label} file.", diagnostic: error.Message);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            for (int revision = 1; revision <= 1000; revision++)
            {
                string stem = revision == 1 ? basename : $"{basename} ({revision})";
                string result = stem + target.Extension;
                string path = Path.Combine(directory, result);
                try
                {
                    File.Move(stage, path, overwrite: false);
                    return result;
                }
                catch (IOException) when (File.Exists(path)) { }
            }
            throw new InferenceException("There are too many files with that name. Choose a different name.");
        }
        finally
        {
            try { File.Delete(stage); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string PrepareText(ArtifactFormat format, string text)
    {
        if (format == ArtifactFormat.Html)
            text = HtmlDocument(text);
        if (format == ArtifactFormat.Json)
        {
            try { using JsonDocument document = JsonDocument.Parse(text); }
            catch (JsonException) { throw new InferenceException("The model returned incomplete JSON. Try a shorter file."); }
        }
        return text;
    }

    private static string HtmlDocument(string text)
    {
        const string terminator = "</html>";
        int opening = text.IndexOf("<html", StringComparison.OrdinalIgnoreCase);
        int closing = text.LastIndexOf(terminator, StringComparison.OrdinalIgnoreCase);
        if (opening < 0 || closing <= opening)
            throw new InferenceException("The model didn't finish the HTML page. Try a smaller page.");

        int doctype = text.LastIndexOf("<!doctype html", opening, StringComparison.OrdinalIgnoreCase);
        string page = text[(doctype >= 0 ? doctype : opening)..(closing + terminator.Length)];
        return doctype >= 0 ? page : "<!doctype html>\n" + page;
    }

    private static string SafeName(string proposed)
    {
        char[] forbidden = Path.GetInvalidFileNameChars();
        string safe = string.Concat(proposed.Where(character => !forbidden.Contains(character) && !char.IsControl(character))).Trim(' ', '.');
        if (safe.Length > 70) safe = safe[..70].TrimEnd(' ', '.');
        if (safe.Length == 0) safe = "Nothing artifact";
        if (Regex.IsMatch(safe, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase))
            safe = "Nothing " + safe;
        return safe;
    }

    internal static JsonElement ReadSchema(string value)
    {
        using JsonDocument schema = JsonDocument.Parse(value);
        return schema.RootElement.Clone();
    }
}
