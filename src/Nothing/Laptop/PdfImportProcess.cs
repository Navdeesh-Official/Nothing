using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Nothing;

internal static class PdfImportProcess
{
    internal const string Argument = "--read-attachment-pdf";
    private const int Finished = -1;
    private const int Failed = -2;
    private const int MaxMetadataBytes = 16 * 1024 * 1024;
    private const int MaxStatusBytes = 4096;

    public static async Task<PendingDocument> ReadAsync(string path, string name, string unit, string[]? notes,
        Action<string> progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string folder = Path.GetDirectoryName(typeof(PdfImportProcess).Assembly.Location)!;
        var startup = new ProcessStartInfo(Path.Combine(folder, "Nothing.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        startup.ArgumentList.Add(Argument);
        using var worker = new Process { StartInfo = startup };
        try { worker.Start(); }
        catch (Win32Exception error)
        {
            Trace.WriteLine(error.Message);
            throw new DocumentImportException("Couldn't start the PDF reader. Try reopening Nothing.");
        }
        using var job = EngineProcess.SetLifetime(worker);
        using var stop = cancellation.Register(() => Kill(worker));
        Stream output = worker.StandardOutput.BaseStream;
        var header = new byte[sizeof(int)];
        try
        {
            string request = JsonSerializer.Serialize(new Request(path, name, unit, notes));
            await worker.StandardInput.WriteLineAsync(request.AsMemory(), cancellation).ConfigureAwait(false);
            await worker.StandardInput.FlushAsync(cancellation).ConfigureAwait(false);
            while (true)
            {
                int kind = await ReadLengthAsync().ConfigureAwait(false);
                if (kind == Failed)
                {
                    byte[] error = await ReadBlockAsync(await ReadLengthAsync().ConfigureAwait(false), MaxStatusBytes).ConfigureAwait(false);
                    throw new DocumentImportException(Encoding.UTF8.GetString(error));
                }
                if (kind == Finished) break;
                byte[] message = await ReadBlockAsync(kind, MaxStatusBytes).ConfigureAwait(false);
                progress(Encoding.UTF8.GetString(message));
            }

            byte[] metadata = await ReadBlockAsync(await ReadLengthAsync().ConfigureAwait(false), MaxMetadataBytes).ConfigureAwait(false);
            DocumentAttachment document = JsonSerializer.Deserialize<DocumentAttachment>(metadata)
                ?? throw new InvalidDataException("The PDF reader did not return page metadata.");
            int remaining = DocumentImporter.MaxRenderedBytes;
            var visuals = new List<PendingPhoto>(document.Sections.Length);
            foreach (DocumentSection section in document.Sections)
            {
                if (section.Visual is not { } photo) continue;
                byte[] bytes = await ReadBlockAsync(await ReadLengthAsync().ConfigureAwait(false), remaining).ConfigureAwait(false);
                visuals.Add(new(photo, bytes));
                remaining -= bytes.Length;
            }
            return new(document, visuals.ToArray());
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException)
        {
            cancellation.ThrowIfCancellationRequested();
            Trace.WriteLine(error.Message);
            throw new DocumentImportException("The PDF reader stopped before finishing. Try a smaller or unlocked PDF copy.");
        }
        finally
        {
            stop.Unregister();
            // The worker stays alive after sending its last frame. Reap it here because some display drivers fault during PDF teardown.
            Kill(worker);
        }

        async ValueTask<int> ReadLengthAsync()
        {
            await output.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
            return BinaryPrimitives.ReadInt32LittleEndian(header);
        }

        async Task<byte[]> ReadBlockAsync(int length, int limit)
        {
            if (length < 1 || length > limit) throw new InvalidDataException("Invalid PDF reader response length.");
            var bytes = new byte[length];
            await output.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
            return bytes;
        }
    }

    public static void RunWorker()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new BinaryWriter(Console.OpenStandardOutput());
        if (input.ReadLine() is not { } line || JsonSerializer.Deserialize<Request>(line) is not { } request) return;
        try
        {
            PendingDocument result = Task.Run(() => DocumentImporter.ReadPdfAsync(request.Path, request.Name, request.Unit,
                request.Notes, message => WriteBlock(Encoding.UTF8.GetBytes(message)), CancellationToken.None)).GetAwaiter().GetResult();
            output.Write(Finished);
            WriteBlock(JsonSerializer.SerializeToUtf8Bytes(result.Document));
            foreach (PendingPhoto visual in result.Visuals) WriteBlock(visual.Bytes);
        }
        catch (DocumentImportException error)
        {
            output.Write(Failed);
            WriteBlock(Encoding.UTF8.GetBytes(error.Message));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or COMException or NotSupportedException)
        {
            Trace.WriteLine(error.Message);
            output.Write(Failed);
            WriteBlock("Couldn't read the PDF. Check that it opens in its usual app."u8.ToArray());
        }
        input.Read();

        void WriteBlock(byte[] bytes)
        {
            output.Write(bytes.Length);
            output.Write(bytes);
            output.Flush();
        }
    }

    private static void Kill(Process worker)
    {
        try { if (!worker.HasExited) worker.Kill(); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { Trace.WriteLine(error.Message); }
    }

    private sealed record Request(string Path, string Name, string Unit, string[]? Notes);
}
