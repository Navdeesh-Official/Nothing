using System.ComponentModel;
using System.Diagnostics;
using DocumentFormat.OpenXml.Packaging;
using Drawing = DocumentFormat.OpenXml.Drawing;
using Slides = DocumentFormat.OpenXml.Presentation;

namespace Nothing;

internal sealed class OfficeDocumentConversion : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("Nothing-document-");
    public string[]? SpeakerNotes { get; private set; }

    public async Task<string> RenderAsync(string file, string extension, bool slides, CancellationToken cancellation)
    {
        string? soffice = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(folder => Path.Combine(Environment.GetFolderPath(folder), "LibreOffice", "program", "soffice.com"))
            .FirstOrDefault(File.Exists);
        if (soffice is null)
            throw new DocumentImportException("Install LibreOffice to attach Office files, or attach a PDF copy.");

        string source = Path.Combine(_scratch.FullName, "document" + extension);
        string destination = Path.Combine(_scratch.FullName, "document.pdf");
        File.Copy(file, source);
        cancellation.ThrowIfCancellationRequested();
        if (extension is ".pptx" or ".ppsx") SpeakerNotes = ReadSlideNotes(source);

        DirectoryInfo profile = _scratch.CreateSubdirectory("profile");
        string settings = Path.Combine(profile.CreateSubdirectory("user").FullName, "registrymodifications.xcu");
        await File.WriteAllTextAsync(settings, ProfileSettings, cancellation).ConfigureAwait(false);
        string filter = slides
            ? "pdf:impress_pdf_Export:{\"ExportHiddenSlides\":{\"type\":\"boolean\",\"value\":\"true\"}}"
            : "pdf:writer_pdf_Export";
        var start = new ProcessStartInfo(soffice)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = _scratch.FullName,
        };
        string profileUri = new Uri(profile.FullName + Path.DirectorySeparatorChar).AbsoluteUri;
        foreach (string arg in new[] { $"-env:UserInstallation={profileUri}", "--headless", "--nologo", "--nodefault",
            "--norestore", "--convert-to", filter, "--outdir", _scratch.FullName, source }) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            process.Start();
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string output = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(destination))
            {
                Trace.WriteLine(output);
                throw new DocumentImportException("LibreOffice couldn't render the document. Try an unlocked PDF copy.");
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { Trace.WriteLine(error.Message); }
            cancellation.ThrowIfCancellationRequested();
            throw new DocumentImportException("The document took too long to render. Try a smaller PDF copy.");
        }
        catch (Win32Exception error)
        {
            Trace.WriteLine(error.Message);
            throw new DocumentImportException("Couldn't start LibreOffice to render this document. Try a PDF copy.");
        }
        return destination;
    }

    private static string[]? ReadSlideNotes(string file)
    {
        try
        {
            using var package = PresentationDocument.Open(file, false);
            if (package.PresentationPart is not { } presentation || presentation.Presentation?.SlideIdList is not { } slideIds)
                return null;

            var notes = new List<string>();
            foreach (Slides.SlideId slideId in slideIds.Elements<Slides.SlideId>())
            {
                string text = "";
                if (slideId.RelationshipId?.Value is { } id && presentation.TryGetPartById(id, out var part) &&
                    part is SlidePart slide && slide.NotesSlidePart?.NotesSlide is { } notesSlide)
                {
                    var shapes = notesSlide.Descendants<Slides.Shape>().Where(shape =>
                    {
                        var placeholder = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.GetFirstChild<Slides.PlaceholderShape>();
                        return placeholder is null || placeholder.Type?.Value == Slides.PlaceholderValues.Body;
                    });
                    text = string.Join('\n', shapes.SelectMany(shape => shape.Descendants<Drawing.Paragraph>())
                        .Select(paragraph => paragraph.InnerText).Where(line => !string.IsNullOrWhiteSpace(line)));
                }
                notes.Add(text);
            }
            return notes.ToArray();
        }
        catch (Exception error) when (error is OpenXmlPackageException or IOException or System.Xml.XmlException)
        {
            Trace.WriteLine(error.Message);
            return null;
        }
    }

    public void Dispose()
    {
        try { _scratch.Delete(recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error.Message); }
    }

    private const string ProfileSettings = """
        <?xml version="1.0" encoding="UTF-8"?>
        <oor:items xmlns:oor="http://openoffice.org/2001/registry">
          <item oor:path="/org.openoffice.Office.Common/Security/Scripting">
            <prop oor:name="DisableMacrosExecution" oor:op="fuse"><value>true</value></prop>
            <prop oor:name="DisableActiveContent" oor:op="fuse"><value>true</value></prop>
            <prop oor:name="BlockUntrustedRefererLinks" oor:op="fuse"><value>true</value></prop>
          </item>
          <item oor:path="/org.openoffice.Office.Writer/Content/Update">
            <prop oor:name="Link" oor:op="fuse"><value>2</value></prop>
          </item>
        </oor:items>
        """;
}
