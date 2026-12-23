using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace Nothing;

internal sealed class ImageSettingsWindow : Window
{
    private readonly DiffusionLibrary _library;
    private readonly CancellationTokenSource _closed = new();
    private readonly Dictionary<string, Control> _fields = [];
    private readonly TextBlock _notice;
    private readonly TextBlock _inputHint;
    private readonly Button _save;
    private bool _importing;

    public ImageSettings Settings { get; private set; }

    public ImageSettingsWindow(Window owner, DiffusionLibrary library, ImageSettings current, Shortcut dismiss)
    {
        _library = library;
        Settings = current;
        Owner = owner;
        Title = "Image settings";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanMinimize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Brush("Ink");
        FontFamily = (FontFamily)FindResource("UiFont");
        ShowInTaskbar = true;
        Topmost = false;
        Width = Math.Min(590, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(725, SystemParameters.WorkArea.Height - 28);
        UseLayoutRounding = true;

        var shell = new DockPanel { LastChildFill = true };
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        var close = Button("\uE8BB", "Close image settings", "IconButton");
        close.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var minBtn = Button("\uE921", "Minimize image settings", "IconButton");
        minBtn.Margin = new Thickness(0, 0, 2, 0);
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        DockPanel.SetDock(minBtn, Dock.Right);
        header.Children.Add(minBtn);
        header.Children.Add(new TextBlock { Text = Title, FontSize = 23, FontWeight = FontWeights.SemiBold });
        header.MouseLeftButtonDown += (_, args) => { if (args.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } };
        DockPanel.SetDock(header, Dock.Top);
        shell.Children.Add(header);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        _notice = new TextBlock { Foreground = Brush("Secondary"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 7) };
        AutomationProperties.SetAutomationId(_notice, "NothingImageSettingsNotice");
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        footer.Children.Add(_notice);
        var actions = new DockPanel { LastChildFill = false };
        _save = Button("Save settings", "Save image settings", "PrimaryButton");
        _save.Click += (_, _) => Save();
        DockPanel.SetDock(_save, Dock.Right);
        actions.Children.Add(_save);
        var cancel = Button("Cancel", "Cancel image settings");
        cancel.Margin = new Thickness(0, 0, 4, 0);
        cancel.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(cancel, Dock.Right);
        actions.Children.Add(cancel);
        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        shell.Children.Add(footer);

        var form = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        form.Children.Add(Row(ImportField("Model", "Checkpoint", current.Checkpoint, false),
            ImportField("Style adapter", "Style", current.Style ?? "", true)));
        form.Children.Add(Row(ChoiceField("Generation type", "Type", current.Type,
            [(ImageGenerationType.TextToImage, "Text to image"), (ImageGenerationType.ImageToImage, "Image to image"),
             (ImageGenerationType.Inpaint, "Inpaint with mask")]),
            NumberField("Style strength", "StyleWeight", current.StyleWeight)));
        _inputHint = new TextBlock { Style = Theme("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        form.Children.Add(_inputHint);

        var presets = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var fast = Button("Fast · 512 px", "Fast image preset");
        var balanced = Button("Balanced · 576 px", "Balanced image preset");
        var detail = Button("Detail · 640 px", "Detail image preset");
        fast.Click += (_, _) => ApplyPreset(512, 4);
        balanced.Click += (_, _) => ApplyPreset(576, 6);
        detail.Click += (_, _) => ApplyPreset(640, 8);
        balanced.Margin = new Thickness(5, 0, 0, 0);
        detail.Margin = new Thickness(5, 0, 0, 0);
        presets.Children.Add(fast);
        presets.Children.Add(balanced);
        presets.Children.Add(detail);
        form.Children.Add(presets);
        form.Children.Add(Row(NumberField("Width", "Width", current.Width), NumberField("Height", "Height", current.Height),
            NumberField("Steps", "Steps", current.Steps), NumberField("Images", "Count", current.Count)));
        form.Children.Add(ChoiceField("Export format", "Encoding", current.Encoding, [(ImageEncoding.Png, "PNG"), (ImageEncoding.Jpeg, "JPEG")]));

        var advanced = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };
        advanced.Children.Add(Row(StringChoice("Sampler", "Sampler", current.Sampler, DiffusionLibrary.Samplers),
            StringChoice("Scheduler", "Scheduler", current.Scheduler, DiffusionLibrary.Schedulers),
            NumberField("Guidance (CFG)", "Guidance", current.Guidance)));
        advanced.Children.Add(TextField("Negative prompt", "NegativePrompt", current.NegativePrompt, multiline: true));
        advanced.Children.Add(TextField("Seed (blank for random)", "Seed", current.Seed?.ToString(CultureInfo.InvariantCulture) ?? ""));
        advanced.Children.Add(Row(NumberField("Denoising strength", "Strength", current.Strength), NumberField("CLIP skip", "ClipSkip", current.ClipSkip),
            TextField("Eta (blank for auto)", "Eta", current.Eta?.ToString(CultureInfo.InvariantCulture) ?? ""),
            NumberField("JPEG quality", "JpegQuality", current.JpegQuality)));
        advanced.Children.Add(Row(ChoiceField("Compute device", "Backend", current.Backend, [("auto", "Automatic"), ("cpu", "CPU")]),
            StringChoice("Weight precision", "WeightType", current.WeightType, DiffusionLibrary.WeightTypes),
            StringChoice("Random generator", "Rng", current.Rng, DiffusionLibrary.RandomGenerators)));
        advanced.Children.Add(Row(Check("Embed prompt in image", "EmbedMetadata", current.EmbedMetadata),
            Check("Use tiled VAE", "TiledDecode", current.TiledDecode)));
        advanced.Children.Add(Check("High-resolution second pass", "HighResolution", current.HighResolution));
        Grid hires = Row(NumberField("Upscale factor", "Upscale", current.Upscale), NumberField("Second-pass steps", "UpscaleSteps", current.UpscaleSteps),
            NumberField("Second-pass denoise", "UpscaleStrength", current.UpscaleStrength));
        advanced.Children.Add(hires);
        form.Children.Add(new Expander { Header = "Advanced settings", Foreground = Brush("Secondary"), Content = advanced, Margin = new Thickness(0, 7, 0, 0) });

        ((ComboBox)_fields["Type"]).SelectionChanged += (_, _) => UpdateAvailability();
        ((ComboBox)_fields["Style"]).SelectionChanged += (_, _) => UpdateAvailability();
        ((ComboBox)_fields["Encoding"]).SelectionChanged += (_, _) => UpdateAvailability();
        ((CheckBox)_fields["HighResolution"]).Checked += (_, _) => UpdateAvailability();
        ((CheckBox)_fields["HighResolution"]).Unchecked += (_, _) => UpdateAvailability();
        UpdateAvailability();

        shell.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = new Border
        {
            Child = shell, Background = Brush("Frame"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13), Padding = new Thickness(17, 15, 15, 15),
        };
        PreviewKeyDown += (_, args) =>
        {
            if (_fields.Values.OfType<ComboBox>().Any(box => box.IsDropDownOpen) || !dismiss.Matches(Shortcut.Pressed(args))) return;
            args.Handled = true;
            DialogResult = false;
        };
        Closed += (_, _) => { _closed.Cancel(); _closed.Dispose(); };

        void UpdateAvailability()
        {
            ImageGenerationType input = Value<ImageGenerationType>("Type");
            _inputHint.Text = input switch
            {
                ImageGenerationType.ImageToImage => "Attach one source image in the prompt.",
                ImageGenerationType.Inpaint => "Attach the source image first and its mask second. White areas are replaced.",
                _ => "",
            };
            _inputHint.Visibility = input == ImageGenerationType.TextToImage ? Visibility.Collapsed : Visibility.Visible;
            _fields["Strength"].IsEnabled = input != ImageGenerationType.TextToImage;
            _fields["StyleWeight"].IsEnabled = Value<string>("Style").Length > 0;
            _fields["JpegQuality"].IsEnabled = Value<ImageEncoding>("Encoding") == ImageEncoding.Jpeg;
            hires.IsEnabled = Checked("HighResolution");
        }
    }

    private void ApplyPreset(int size, int steps)
    {
        ((TextBox)_fields["Width"]).Text = ((TextBox)_fields["Height"]).Text = size.ToString(CultureInfo.InvariantCulture);
        ((TextBox)_fields["Steps"]).Text = steps.ToString(CultureInfo.InvariantCulture);
        ((TextBox)_fields["Count"]).Text = "1";
        ((TextBox)_fields["Guidance"]).Text = "1";
        Select("Sampler", "lcm");
        Select("Scheduler", "sgm_uniform");
        ((CheckBox)_fields["HighResolution"]).IsChecked = false;
    }

    private void Save()
    {
        try
        {
            string seed = Text("Seed").Trim();
            string eta = Text("Eta").Trim();
            string style = Value<string>("Style");
            var next = new ImageSettings(
                Checkpoint: Value<string>("Checkpoint"), Type: Value<ImageGenerationType>("Type"), NegativePrompt: Text("NegativePrompt"),
                Width: Integer("Width"), Height: Integer("Height"), Steps: Integer("Steps"), Guidance: Decimal("Guidance"),
                Sampler: Value<string>("Sampler"), Scheduler: Value<string>("Scheduler"),
                Seed: seed.Length == 0 ? null : long.Parse(seed, NumberStyles.Integer, CultureInfo.InvariantCulture), Count: Integer("Count"),
                Style: style.Length > 0 ? style : null, StyleWeight: Decimal("StyleWeight"), Strength: Decimal("Strength"),
                ClipSkip: Integer("ClipSkip"), Eta: eta.Length == 0 ? null : Decimal("Eta"), Encoding: Value<ImageEncoding>("Encoding"),
                JpegQuality: Integer("JpegQuality"), EmbedMetadata: Checked("EmbedMetadata"), TiledDecode: Checked("TiledDecode"),
                HighResolution: Checked("HighResolution"), Upscale: Decimal("Upscale"), UpscaleSteps: Integer("UpscaleSteps"),
                UpscaleStrength: Decimal("UpscaleStrength"), Backend: Value<string>("Backend"), WeightType: Value<string>("WeightType"), Rng: Value<string>("Rng"));
            if (_library.Validate(next) is { } invalid) { Notice(invalid); return; }
            Settings = next;
            DialogResult = true;
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            Notice("Check the numeric settings. Leave the seed and eta blank to use their defaults.");
        }
    }

    private FrameworkElement ImportField(string label, string id, string selected, bool style)
    {
        (string, string)[] Options() => [.. (style ? new[] { ("", "Model default") } : []),
            .. _library.Files(style).Select(file => (file, DiffusionLibrary.DisplayName(file)))];
        ComboBox box = Combo(id, selected, Options());
        var panel = new DockPanel { LastChildFill = true };
        var import = Button("Import", style ? "Import style adapter" : "Import image model");
        import.Margin = new Thickness(4, 0, 0, 0);
        DockPanel.SetDock(import, Dock.Right);
        panel.Children.Add(import);
        panel.Children.Add(box);
        import.Click += async (_, _) =>
        {
            if (_importing) return;
            var picker = new OpenFileDialog
            {
                Title = style ? "Import local style adapter" : "Import local image checkpoint",
                Filter = style ? "LoRA weights|*.safetensors" : "Image checkpoints|*.safetensors;*.gguf",
            };
            if (picker.ShowDialog(this) != true) return;
            _importing = true;
            _save.IsEnabled = import.IsEnabled = false;
            Notice("Copying the file to the image library…");
            try
            {
                string name = await _library.ImportAsync(picker.FileName, style, _closed.Token);
                box.ItemsSource = Options().Select(option => new Option<string>(option.Item1, option.Item2)).ToArray();
                Select(id, name);
                Notice(null);
            }
            catch (OperationCanceledException) { }
            catch (InferenceException error) { Notice(error.Message); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Notice("Couldn't copy the file into the image library."); }
            finally { _importing = false; _save.IsEnabled = import.IsEnabled = true; }
        };
        return Labeled(label, panel);
    }

    private FrameworkElement NumberField<T>(string label, string id, T number) where T : IFormattable =>
        TextField(label, id, number.ToString(null, CultureInfo.InvariantCulture));

    private FrameworkElement TextField(string label, string id, string value, bool multiline = false)
    {
        var input = new TextBox
        {
            Style = Theme("FieldTextBox"), MinHeight = multiline ? 52 : 31,
            Text = value, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
            MaxHeight = multiline ? 120 : double.PositiveInfinity, VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden,
        };
        Register(id, label, input);
        return Labeled(label, input);
    }

    private FrameworkElement StringChoice(string label, string id, string value, string[] values) =>
        ChoiceField(label, id, value, values.Select(option => (option, option)).ToArray());

    private FrameworkElement ChoiceField<T>(string label, string id, T value, (T, string)[] choices) => Labeled(label, Combo(id, value, choices, label));

    private ComboBox Combo<T>(string id, T value, (T, string)[] choices, string? label = null)
    {
        var combo = new ComboBox { Style = Theme("FieldCombo"), ItemsSource = choices.Select(option => new Option<T>(option.Item1, option.Item2)).ToArray() };
        Register(id, label ?? id, combo);
        Select(id, value);
        return combo;
    }

    private CheckBox Check(string label, string id, bool value)
    {
        var check = new CheckBox { Content = label, IsChecked = value, Foreground = Brush("Ink"), Margin = new Thickness(0, 0, 0, 9) };
        Register(id, label, check);
        return check;
    }

    private void Register(string id, string label, Control control)
    {
        _fields.Add(id, control);
        AutomationProperties.SetName(control, label);
        AutomationProperties.SetAutomationId(control, "NothingImage" + id);
    }

    private void Select<T>(string id, T value)
    {
        var box = (ComboBox)_fields[id];
        box.SelectedItem = box.Items.OfType<Option<T>>().FirstOrDefault(option => EqualityComparer<T>.Default.Equals(option.Value, value));
        if (box.SelectedIndex < 0 && box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private T Value<T>(string id) => ((ComboBox)_fields[id]).SelectedItem is Option<T> option ? option.Value
        : typeof(T) == typeof(string) ? (T)(object)"" : default!;
    private string Text(string id) => ((TextBox)_fields[id]).Text;
    private bool Checked(string id) => ((CheckBox)_fields[id]).IsChecked == true;
    private int Integer(string id) => int.Parse(Text(id), NumberStyles.Integer, CultureInfo.InvariantCulture);
    private double Decimal(string id) => double.Parse(Text(id), NumberStyles.Float, CultureInfo.InvariantCulture);

    private void Notice(string? message)
    {
        _notice.Text = message ?? "";
        _notice.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private FrameworkElement Labeled(string label, FrameworkElement control) => new StackPanel
    {
        Margin = new Thickness(0, 0, 0, 9),
        Children = { new TextBlock { Text = label, Foreground = Brush("Secondary"), FontSize = 12, Margin = new Thickness(0, 0, 0, 4) }, control },
    };

    private static Grid Row(params FrameworkElement[] fields)
    {
        var row = new Grid();
        for (int index = 0; index < fields.Length; index++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (index > 0)
            {
                Thickness margin = fields[index].Margin;
                fields[index].Margin = new Thickness(8, margin.Top, margin.Right, margin.Bottom);
            }
            Grid.SetColumn(fields[index], index);
            row.Children.Add(fields[index]);
        }
        return row;
    }

    private Button Button(string content, string label, string style = "ActionButton")
    {
        var button = new Button { Content = content, Style = Theme(style), BorderBrush = Brush("Line") };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private Style Theme(string name) => (Style)FindResource(name);
    private Brush Brush(string name) => (Brush)FindResource(name);
    private sealed record Option<T>(T Value, string Label) { public override string ToString() => Label; }
}
