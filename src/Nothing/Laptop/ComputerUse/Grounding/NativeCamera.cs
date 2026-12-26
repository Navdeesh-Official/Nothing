using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Storage.Streams;

namespace Nothing.ComputerUse;

/// <summary>Reads webcam frames into memory through the Windows camera API.</summary>
internal sealed class NativeCamera : IAsyncDisposable
{
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;

    public async Task StartAsync(CancellationToken cancellation)
    {
        var capture = _capture = new MediaCapture();
        await capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            StreamingCaptureMode = StreamingCaptureMode.Video,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            SharingMode = MediaCaptureSharingMode.ExclusiveControl,
        }).AsTask(cancellation).ConfigureAwait(false);
        MediaFrameSource source = capture.FrameSources.Values.FirstOrDefault(item => item.Info.SourceKind == MediaFrameSourceKind.Color)
            ?? throw new InvalidOperationException("No webcam was found.");
        _reader = await capture.CreateFrameReaderAsync(source, Windows.Media.MediaProperties.MediaEncodingSubtypes.Bgra8).AsTask(cancellation).ConfigureAwait(false);
        if (await _reader.StartAsync().AsTask(cancellation).ConfigureAwait(false) != MediaFrameReaderStartStatus.Success)
            throw new InvalidOperationException("The webcam is in use by another app.");
        // The first frames are dark while the camera adjusts its exposure.
        await Task.Delay(400, cancellation).ConfigureAwait(false);
    }

    public async Task<byte[]> GrabAsync(int maxDimension, bool jpeg, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            using MediaFrameReference? frame = _reader!.TryAcquireLatestFrame();
            if (frame?.VideoMediaFrame?.SoftwareBitmap is { } raw)
                using (raw)
                using (SoftwareBitmap bitmap = SoftwareBitmap.Convert(raw, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore))
                    return await EncodeAsync(bitmap, maxDimension, jpeg, cancellation).ConfigureAwait(false);
            await Task.Delay(30, cancellation).ConfigureAwait(false);
        }
    }

    internal static async Task<byte[]> EncodeAsync(SoftwareBitmap bitmap, int maxDimension, bool jpeg, CancellationToken cancellation)
    {
        using var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(jpeg ? BitmapEncoder.JpegEncoderId : BitmapEncoder.PngEncoderId, stream).AsTask(cancellation).ConfigureAwait(false);
        encoder.SetSoftwareBitmap(bitmap);
        double scale = Math.Min(1, maxDimension / (double)Math.Max(bitmap.PixelWidth, bitmap.PixelHeight));
        if (scale < 1)
        {
            encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, Math.Round(bitmap.PixelWidth * scale));
            encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Round(bitmap.PixelHeight * scale));
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        await encoder.FlushAsync().AsTask(cancellation).ConfigureAwait(false);
        byte[] bytes = new byte[stream.Size];
        await stream.GetInputStreamAt(0).ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None).AsTask(cancellation).ConfigureAwait(false);
        return bytes;
    }

    public static string Explain(Exception error) => error switch
    {
        UnauthorizedAccessException => "Windows is blocking camera access. Turn it on in Settings → Privacy → Camera.",
        InvalidOperationException => error.Message,
        _ => "No webcam is available, or it's in use by another app.",
    };

    public async ValueTask DisposeAsync()
    {
        if (_reader is { } reader)
        {
            try { await reader.StopAsync().AsTask().ConfigureAwait(false); }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
            reader.Dispose();
        }
        _capture?.Dispose();
        (_reader, _capture) = (null, null);
    }
}
