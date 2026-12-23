using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using SearchablePdf = UglyToad.PdfPig.PdfDocument;

namespace Nothing;

internal sealed class DocumentImportException(string message) : Exception(message);

internal static class DocumentImporter
{
    private const long MaxFileBytes = 100 * 1024 * 1024;
    private const long MaxTextFileBytes = 4 * 1024 * 1024;
    private const int MaxTextCharacters = 1_000_000;
    private const int MaxPages = 250;
    internal const int MaxRenderedBytes = 128 * 1024 * 1024;
    private const int PageLongEdge = 1920;
    private const string TextPatterns = "*.txt;*.md;*.csv;*.tsv;*.log;*.json;*.xml";
    private const string WordPatterns = "*.docx;*.doc;*.odt;*.rtf";
    private const string SlidePatterns = "*.pptx;*.ppt;*.ppsx;*.odp";

    public const string ImagePatterns = "*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tiff;*.tif;*.webp";
    public const string Filter = $"Supported files|*.pdf;{WordPatterns};{SlidePatterns};{TextPatterns};{ImagePatterns}"
        + $"|PDF|*.pdf|Word and text documents|{WordPatterns}|Presentations|{SlidePatterns}|Plain text|{TextPatterns}|Images|{ImagePatterns}|All files|*.*";

    private static readonly HashSet<string> TextFormats = Extensions(TextPatterns);
    private static readonly HashSet<string> WordFormats = Extensions(WordPatterns);
    private static readonly HashSet<string> SlideFormats = Extensions(SlidePatterns);
    private static readonly HashSet<string> ImageFormats = Extensions(ImagePatterns);

    private static HashSet<string> Extensions(string patterns) =>
        patterns.Split(';').Select(pattern => pattern[1..]).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsImage(string path) => ImageFormats.Contains(Path.GetExtension(path));

    public static async Task<PendingDocument> ImportAsync(string path, Action<string> progress, CancellationToken cancellation)
    {
        string name = Path.GetFileName(path);
        string extension = Path.GetExtension(path).ToLowerInvariant();
        bool slides = SlideFormats.Contains(extension);
        bool plainText = TextFormats.Contains(extension);
        if (!slides && !plainText && !WordFormats.Contains(extension) && extension != ".pdf")
            throw new DocumentImportException("Choose a PDF, Word document, presentation, text file, or image.");

        long length = new FileInfo(path).Length;
        if (length == 0) throw new DocumentImportException("The file is empty.");
        if (plainText)
        {
            if (length > MaxTextFileBytes) throw new DocumentImportException("Split text files larger than 4 MB into smaller files.");
            return await ReadTextAsync(path, name, cancellation).ConfigureAwait(false);
        }
        if (length > MaxFileBytes) throw new DocumentImportException("Split documents larger than 100 MB into smaller files.");

        if (extension == ".pdf")
            return await PdfImportProcess.ReadAsync(path, name, "page", null, progress, cancellation).ConfigureAwait(false);

        using var conversion = new OfficeDocumentConversion();
        string pdf = await conversion.RenderAsync(path, extension, slides, cancellation).ConfigureAwait(false);
        return await PdfImportProcess.ReadAsync(pdf, name, slides ? "slide" : "page", conversion.SpeakerNotes, progress, cancellation)
            .ConfigureAwait(false);
    }

    private static async Task<PendingDocument> ReadTextAsync(string path, string name, CancellationToken cancellation)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path, cancellation).ConfigureAwait(false);
        if (bytes.Length > MaxTextFileBytes) throw new DocumentImportException("Split text files larger than 4 MB into smaller files.");
        string content;
        using (var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true))
        {
            try { content = await reader.ReadToEndAsync(cancellation).ConfigureAwait(false); }
            catch (DecoderFallbackException) { content = CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(bytes); }
        }
        if (content.Any(character => char.IsControl(character) && character is not ('\t' or '\n' or '\r' or '\f')))
            throw new DocumentImportException("Couldn't read this file as text. Save it with UTF-8 encoding and try again.");
        if (string.IsNullOrWhiteSpace(content)) throw new DocumentImportException("The document has no text.");
        if (content.Length > MaxTextCharacters) throw new DocumentImportException("Split the text into smaller files.");

        DocumentSection[] sections = DocumentText.Split(content, 2400).Select((text, index) => new DocumentSection(index + 1, text)).ToArray();
        return new(new(Guid.NewGuid(), name, "section", sections), []);
    }

    internal static async Task<PendingDocument> ReadPdfAsync(string path, string name, string unit, string[]? notes,
        Action<string> progress, CancellationToken cancellation)
    {
        using FileStream source = File.OpenRead(path);
        using IRandomAccessStream input = source.AsRandomAccessStream();
        PdfDocument pdf;
        try { pdf = await PdfDocument.LoadFromStreamAsync(input).AsTask(cancellation).ConfigureAwait(false); }
        catch (Exception error) when (error is COMException or ArgumentException or IOException)
        {
            Trace.WriteLine(error.Message);
            throw new DocumentImportException("Couldn't open this document. Try an unlocked copy or export it again as a PDF.");
        }
        if (pdf.PageCount == 0) throw new DocumentImportException("The document has no pages.");
        if (pdf.PageCount > MaxPages) throw new DocumentImportException($"Split documents with more than {MaxPages} {unit}s into smaller files.");
        int count = (int)pdf.PageCount;

        using SearchablePdf? searchable = TryReadText(() => SearchablePdf.Open(path));
        OcrEngine? ocr = null;
        bool triedOcr = false;
        var sections = new DocumentSection[count];
        var visuals = new PendingPhoto[count];
        long renderedBytes = 0;
        long textCharacters = 0;
        for (int index = 0; index < count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            int number = index + 1;
            progress($"Reading {name} · {unit} {number} of {count}…");
            using PdfPage page = pdf.GetPage((uint)index);
            using var output = new InMemoryRandomAccessStream();
            var size = page.Size;
            double scale = PageLongEdge / Math.Max(size.Width, size.Height);
            uint width = Math.Max(1, (uint)Math.Round(size.Width * scale));
            uint height = Math.Max(1, (uint)Math.Round(size.Height * scale));
            await page.RenderToStreamAsync(output, new PdfPageRenderOptions
            {
                DestinationWidth = width, DestinationHeight = height, BitmapEncoderId = BitmapEncoder.JpegEncoderId,
            }).AsTask(cancellation).ConfigureAwait(false);
            output.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(output).AsTask(cancellation).ConfigureAwait(false);

            string text = searchable is null ? "" :
                TryReadText(() => ContentOrderTextExtractor.GetText(searchable.GetPage(number)).Trim()) ?? "";
            if (string.IsNullOrWhiteSpace(text))
            {
                if (!triedOcr)
                {
                    ocr = TryReadText(OcrEngine.TryCreateFromUserProfileLanguages);
                    triedOcr = true;
                }
                if (ocr is not null) text = await ReadScanAsync(ocr, decoder, cancellation).ConfigureAwait(false);
            }
            if (notes?.Length == count && !string.IsNullOrWhiteSpace(notes[index]))
                text += $"\n\nSpeaker notes:\n{notes[index]}";
            textCharacters += text.Length;
            renderedBytes += (long)output.Size;
            if (textCharacters > MaxTextCharacters || renderedBytes > MaxRenderedBytes)
                throw new DocumentImportException("The rendered document is too large. Split it into smaller files.");

            output.Seek(0);
            using Stream image = output.AsStreamForRead();
            var bytes = new byte[checked((int)output.Size)];
            await image.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
            var visual = new Photo(Guid.NewGuid(), $"{name}, {unit} {number}", (int)decoder.PixelWidth, (int)decoder.PixelHeight);
            visuals[index] = new(visual, bytes);
            sections[index] = new(number, text, visual);
        }
        return new(new(Guid.NewGuid(), name, unit, sections), visuals);
    }

    private static async Task<string> ReadScanAsync(OcrEngine ocr, BitmapDecoder decoder, CancellationToken cancellation)
    {
        try
        {
            using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                .AsTask(cancellation).ConfigureAwait(false);
            OcrResult result = await ocr.RecognizeAsync(bitmap).AsTask(cancellation).ConfigureAwait(false);
            return result.Lines.Count == 0 ? "" : "OCR text (check against the page image):\n" + string.Join('\n', result.Lines.Select(line => line.Text));
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            Trace.WriteLine(error.Message);
            return "";
        }
    }

    private static T? TryReadText<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            // The rendered page still goes to the vision model when text extraction is unavailable.
            Trace.WriteLine(error.Message);
            return null;
        }
    }
}
