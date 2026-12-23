using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Nothing;

public partial class MainWindow
{
    private DiffusionLibrary _imageLibrary = null!;
    private DiffusionEngine _imageEngine = null!;
    private ToggleButton _imageModeButton = null!;
    private Button _imageSettingsButton = null!;
    private TextBlock? _liveImageStatus;
    private ImageSettings CurrentImageSettings => _state.ImageOptions ?? new();

    private void InitializeImageMode()
    {
        _imageLibrary = new(_paths);
        _imageEngine = new(_imageLibrary, _computeGate, _engine.Reset);
        _engine.UnloadImageModelWhileLocked = _imageEngine.CloseEngine;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        _imageModeButton = new ToggleButton { Style = StyleFor("ToolToggle"), Content = "\uEB9F", IsChecked = _state.ImageMode };
        AutomationProperties.SetAutomationId(_imageModeButton, "NothingImageMode");
        AutomationProperties.SetName(_imageModeButton, "Image generation mode");
        _imageModeButton.Checked += (_, _) => SetImageMode(true);
        _imageModeButton.Unchecked += (_, _) => SetImageMode(false);
        row.Children.Add(_imageModeButton);
        _imageSettingsButton = new Button { Style = StyleFor("IconButton"), Content = "\uE713", ToolTip = "Image settings" };
        AutomationProperties.SetAutomationId(_imageSettingsButton, "NothingImageSettings");
        AutomationProperties.SetName(_imageSettingsButton, "Image settings");
        _imageSettingsButton.Click += (_, _) => ShowImageSettings();
        row.Children.Add(_imageSettingsButton);
        _composer.ImageButtons.Content = row;
        RefreshImageTools();
    }

    private void RefreshImageTools()
    {
        if (_imageModeButton is null) return;
        bool enabled = _state.ImageMode;
        string hint = enabled ? "Image mode is on. Click to return to chat." : "Generate an image locally";
        _imageModeButton.ToolTip = hint;
        AutomationProperties.SetHelpText(_imageModeButton, hint);
        _imageModeButton.IsEnabled = _generation is null && !_capturing;
        _imageSettingsButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        _imageSettingsButton.IsEnabled = _generation is null;
        _composer.ApplyImageMode(enabled, DiffusionLibrary.DisplayName(CurrentImageSettings.Checkpoint));
    }

    private void SetImageMode(bool enabled, ImageSettings? settings = null)
    {
        if (_quitting || _generation is not null || (_state.ImageMode == enabled && settings is null)) return;
        bool changed = enabled != _state.ImageMode;
        _state = _state with { ImageMode = enabled, ImageOptions = settings ?? _state.ImageOptions };
        _imageModeButton.IsChecked = enabled;
        _store.Save(_state);
        SetNotice(null);
        if (changed) ScheduleWarmup();
    }

    private void ShowImageSettings()
    {
        if (_quitting || _alertOpen || _generation is not null) return;
        var window = new ImageSettingsWindow(this, _imageLibrary, CurrentImageSettings, _shortcuts[ShortcutAction.Dismiss]);
        _alertOpen = true;
        try
        {
            if (window.ShowDialog() == true) SetImageMode(true, window.Settings);
        }
        finally
        {
            _alertOpen = false;
            if (IsVisible && !_quitting) _composer.FocusInput();
        }
    }

    private Task<ImageReply> RenderImageAsync(Generation run, ImageReply job, ChatMessage prompt)
    {
        _warmup?.Cancel();
        var cancellation = run.Cancel.Token;
        return Task.Run(async () =>
        {
            Stopwatch clock = Stopwatch.StartNew();
            var inputs = new List<PendingPhoto>();
            foreach (Photo input in prompt.Photos)
                inputs.Add(new(input, await _store.ReadPhotoAsync(input, cancellation).ConfigureAwait(false)));

            DiffusionResult result = await _imageEngine.GenerateAsync(prompt.Text, job.Settings, job.Seed, inputs.ToArray(),
                status => Dispatcher.BeginInvoke(() => ShowTurnStatus(run, new(status))), cancellation).ConfigureAwait(false);
            if (result.Images.Length != job.Settings.Count) throw new InferenceException("The image engine returned an incomplete batch.");

            var outputs = result.Images.Select((bytes, index) => OutputPhoto(bytes, index + 1)).ToArray();
            cancellation.ThrowIfCancellationRequested();
            foreach (PendingPhoto image in outputs) _store.CachePhoto(image);
            return job with { Images = outputs.Select(item => item.Photo).ToArray(), Seconds = clock.Elapsed.TotalSeconds, Device = result.Device };
        }, cancellation);
    }

    private async Task<OfficeImageBatch> RenderOfficeImagesAsync(ImageSettings options, string[] prompts, DirectoryInfo scratch,
        Action<int> starting, Action<string> progress, CancellationToken cancellation)
    {
        var images = new Dictionary<string, OfficeImage>(StringComparer.Ordinal);
        const string avoid = "text, lettering, numerals, captions, labels, logos, diagrams, infographics";
        var settings = options with
        {
            Type = ImageGenerationType.TextToImage, Count = 1,
            NegativePrompt = string.IsNullOrWhiteSpace(options.NegativePrompt) ? avoid : options.NegativePrompt + ", " + avoid,
        };
        if (_imageLibrary.Validate(settings, 0) is { } invalid) return new(images, prompts.Length, invalid);
        await Dispatcher.InvokeAsync(() => _warmup?.Cancel());
        string? firstFailure = null;
        try
        {
            for (int index = 0; index < prompts.Length; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                starting(index + 1);
                string prompt = prompts[index];
                try
                {
                    long seed = settings.Seed ?? Random.Shared.NextInt64(0, int.MaxValue);
                    DiffusionResult result = await _imageEngine.GenerateAsync(prompt + ", purely pictorial composition, unmarked surfaces",
                        settings, seed, [], progress, cancellation).ConfigureAwait(false);
                    if (result.Images.Length != 1) throw new InferenceException("The image engine returned an incomplete result.");
                    PendingPhoto output = OutputPhoto(result.Images[0], index + 1);
                    string path = Path.Combine(scratch.FullName, output.Photo.Id.ToString("N") + output.Photo.Extension());
                    await File.WriteAllBytesAsync(path, output.Bytes, cancellation).ConfigureAwait(false);
                    images.Add(prompt, new(path, output.Photo.Encoding, output.Photo.Width, output.Photo.Height, prompt));
                }
                catch (InferenceException error)
                {
                    firstFailure ??= error.Message;
                    Trace.WriteLine(error.Diagnostic);
                }
            }
        }
        finally { await _imageEngine.UnloadAsync().ConfigureAwait(false); }
        return new(images, prompts.Length - images.Count, firstFailure);
    }

    private static PendingPhoto OutputPhoto(byte[] bytes, int number)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            ImageEncoding format = decoder switch
            {
                PngBitmapDecoder => ImageEncoding.Png,
                JpegBitmapDecoder => ImageEncoding.Jpeg,
                _ => throw new InferenceException("The image engine returned an unsupported format."),
            };
            BitmapFrame frame = decoder.Frames[0];
            return new(new(Guid.NewGuid(), $"Generated image {number}", frame.PixelWidth, frame.PixelHeight, format), bytes);
        }
        catch (Exception error) when (error is FileFormatException or NotSupportedException or ArgumentException)
        {
            throw new InferenceException("The image engine returned an unreadable image.", diagnostic: error.Message);
        }
    }

    private FrameworkElement ImageCard(Guid chat, ChatMessage message, ImageReply result)
    {
        var card = new StackPanel { Margin = new Thickness(0, 4, 0, 14) };
        var header = new DockPanel { Margin = new Thickness(1, 0, 1, 5), LastChildFill = true };
        if (message.State != ReplyState.Pending)
        {
            Button retry = TurnAction("\uE72C", "Regenerate image", () => Retry(chat, message));
            DockPanel.SetDock(retry, Dock.Right);
            header.Children.Add(retry);
        }
        header.Children.Add(new TextBlock
        {
            Text = message.Model ?? "Local image generation", Foreground = Brush("Accent"), FontWeight = FontWeights.SemiBold, FontSize = 11.5,
        });
        card.Children.Add(header);

        if (message.State == ReplyState.Pending)
        {
            _liveImageStatus = new TextBlock { Text = _engineStatus.Text, Foreground = Brush("Muted"), Margin = new Thickness(0, 0, 0, 7) };
            AutomationProperties.SetAutomationId(_liveImageStatus, "NothingImageProgress");
            AutomationProperties.SetLiveSetting(_liveImageStatus, AutomationLiveSetting.Polite);
            card.Children.Add(new Border
            {
                Padding = new Thickness(12), Background = Brush("Panel"), BorderBrush = Brush("Line"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
                Child = new StackPanel
                {
                    Children = { _liveImageStatus, new ProgressBar { Height = 2, IsIndeterminate = true, Foreground = Brush("Ink"), Background = Brush("Line") } },
                },
            });
        }
        if (result.Images is { Length: > 0 } outputs)
        {
            foreach (Photo output in outputs) card.Children.Add(GeneratedImageCard(output));
            Photo first = outputs[0];
            var info = new List<string> { $"{first.Width} × {first.Height}", $"{result.Settings.Steps} steps", $"Seed {result.Seed}" };
            if (result.Settings.Style is { } style) info.Add(DiffusionLibrary.DisplayName(style));
            if (result.Seconds is double time) info.Add($"{time:0.0} s");
            if (result.Device is { } device) info.Add(device);
            card.Children.Add(new TextBlock
            {
                Text = string.Join("  ·  ", info), Style = StyleFor("MutedText"), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(1, 3, 0, 0),
            });
        }
        if (message.Detail is { Length: > 0 } detail)
            card.Children.Add(new TextBlock { Text = detail, Foreground = Brush("Muted"), TextWrapping = TextWrapping.Wrap });
        return card;
    }

    private FrameworkElement GeneratedImageCard(Photo photo)
    {
        var image = new Image { Stretch = Stretch.Uniform, MaxWidth = 720 };
        image.SetBinding(MaxHeightProperty, new Binding(nameof(ActualHeight))
        {
            Source = FeedScroll, Converter = ImageViewportHeight.Instance,
        });
        var preview = new Button
        {
            Content = image, Style = StyleFor("ActionButton"), Padding = new Thickness(2),
            Background = Brush("Panel"), BorderBrush = Brush("Line"), HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = false, ToolTip = "Open full-size preview",
        };
        AutomationProperties.SetAutomationId(preview, "NothingGeneratedImage");
        AutomationProperties.SetName(preview, $"Preview {photo.Name.ToLowerInvariant()}");
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var copy = MessageAction("\uE8C8", "Copy image", () => _ = CopyImageAsync(photo), enabled: false);
        var save = MessageAction("\uE74E", "Save image", () => _ = SaveImageAsync(photo), enabled: false);
        actions.Children.Add(copy);
        actions.Children.Add(save);
        var item = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
        item.Children.Add(preview);
        item.Children.Add(actions);
        preview.Click += (_, _) => _ = OpenStoredPhotoAsync(photo);
        _ = LoadAsync(_transcriptLifetime.Token);
        return item;

        async Task LoadAsync(CancellationToken cancellation)
        {
            try
            {
                BitmapSource bitmap = await ReadPhotoPreviewAsync(photo, Math.Min(900, photo.Width), cancellation);
                if (cancellation.IsCancellationRequested) return;
                bool follow = preview.IsLoaded && IsNearEnd();
                image.Source = bitmap;
                preview.IsEnabled = copy.IsEnabled = save.IsEnabled = true;
                if (follow) ScrollToEnd();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
            {
                preview.Content = "Image unavailable";
            }
        }
    }

    private async Task CopyImageAsync(Photo photo)
    {
        try
        {
            BitmapSource bitmap = await ReadPhotoPreviewAsync(photo, photo.Width);
            for (int attempt = 0; attempt < 8 && !_quitting; attempt++)
            {
                try { Clipboard.SetImage(bitmap); Notify("Image copied", 680); return; }
                catch (ExternalException) { await Task.Delay(35); }
            }
            SetNotice("The clipboard is busy. Try copying again.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
        {
            SetNotice("Couldn't open this image for copying.");
        }
    }

    private async Task SaveImageAsync(Photo photo)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save generated image", FileName = "Nothing-" + photo.Id.ToString("N")[..8], DefaultExt = photo.Extension(),
            Filter = photo.Encoding == ImageEncoding.Png ? "PNG image|*.png" : "JPEG image|*.jpg;*.jpeg", AddExtension = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await File.WriteAllBytesAsync(dialog.FileName, await _store.ReadPhotoAsync(photo));
            Notify("Image saved", 900);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetNotice("Couldn't save the image to that location.");
        }
    }

    private sealed class ImageViewportHeight : IValueConverter
    {
        public static readonly ImageViewportHeight Instance = new();

        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            Math.Clamp(value is double height ? height - 88 : 280, 84, 440);

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
