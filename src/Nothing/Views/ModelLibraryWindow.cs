using System.ComponentModel;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing;

internal sealed record ModelLibraryActions(
    Func<ModelCatalog> Catalog,
    Func<ModelSlot?> Selected,
    Action<ModelSlot> Use,
    Action Reload,
    Func<Task> Unload,
    Func<string> SpeechModel,
    Action<string> UseSpeech,
    Action ImagesInstalled);

/// <summary>Finds, downloads, switches and deletes the models Nothing runs on this PC.</summary>
internal sealed class ModelLibraryWindow : Window
{
    private static readonly (string Id, string Note)[] Suggestions =
    [
        ("unsloth/Qwen3.5-0.8B-GGUF", "Smallest and fastest. Good for older PCs."),
        ("unsloth/Qwen3.5-2B-GGUF", "Quick everyday answers. Reads images."),
        ("unsloth/Qwen3.5-4B-GGUF", "The best starting point for most PCs. Reads images."),
        ("unsloth/gemma-4-E4B-it-GGUF", "Google's compact model. Reads images."),
        ("unsloth/Qwen3.5-9B-GGUF", "Stronger answers for PCs with more memory. Reads images."),
        ("unsloth/gemma-4-12b-it-GGUF", "For powerful PCs with a dedicated graphics card."),
    ];
    private static readonly (string File, string Title, string Note)[] SpeechChoices =
    [
        ("ggml-base.en-q5_1.bin", "English · Base", "Included with Nothing. Fast on any PC."),
        ("ggml-small.en-q5_1.bin", "English · Small", "More accurate with names and accents. 190 MB."),
        ("ggml-small-q5_1.bin", "Many languages · Small", "Detects the language you speak. 190 MB."),
        ("ggml-large-v3-turbo-q5_0.bin", "Many languages · Large turbo", "Most accurate. Needs a fast processor. 574 MB."),
    ];
    private const string SpeechRepo = "ggerganov/whisper.cpp";
    private const string ImagesKey = "images", EngineKey = "engine";

    private readonly ModelLibrary _library;
    private readonly ModelDownloads _downloads;
    private readonly ModelLibraryActions _actions;
    private readonly SystemHardwareInfo.HardwareProfile _hardware;
    private readonly Func<string, bool> _supported;
    private readonly StackPanel _list = new() { Margin = new Thickness(0, 0, 6, 0) };
    private readonly TextBlock _status;
    private readonly TextBox _search;
    private readonly DockPanel _searchRow;
    private readonly List<RadioButton> _tabs = [];
    private readonly List<Action> _progress = [];
    private readonly CancellationTokenSource _closed = new();
    private CancellationTokenSource? _loading;
    private string _tab = "Discover";

    public ModelLibraryWindow(ModelLibrary library, ModelDownloads downloads, ModelLibraryActions actions,
        SystemHardwareInfo.HardwareProfile hardware, Func<string, bool> supported, Shortcut dismiss)
    {
        (_library, _downloads, _actions, _hardware, _supported) = (library, downloads, actions, hardware, supported);
        Title = "Model library";
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanMinimize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Brush("Ink");
        FontFamily = (FontFamily)FindResource("UiFont");
        Width = Math.Min(760, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(720, SystemParameters.WorkArea.Height - 28);
        UseLayoutRounding = true;

        var layout = new DockPanel();
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleRow = new DockPanel { Background = Brushes.Transparent };
        var close = Button("\uE8BB", "Close model library", "IconButton", Close);
        DockPanel.SetDock(close, Dock.Right);
        titleRow.Children.Add(close);
        var minimize = Button("\uE921", "Minimize model library", "IconButton", () => WindowState = WindowState.Minimized);
        DockPanel.SetDock(minimize, Dock.Right);
        titleRow.Children.Add(minimize);
        titleRow.Children.Add(new TextBlock { Text = "Model library", FontWeight = FontWeights.SemiBold, FontSize = 22 });
        titleRow.MouseLeftButtonDown += (_, args) => { if (args.ButtonState == MouseButtonState.Pressed) DragMove(); };
        header.Children.Add(titleRow);
        header.Children.Add(Muted($"Downloads come from Hugging Face and run on this PC: {hardware.FormatShortSummary()}"));
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        var tabs = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (string name in new[] { "Discover", "On this PC", "Speech", "Images" })
        {
            var tab = new RadioButton
            {
                Content = name, GroupName = "ModelLibrary", IsChecked = name == _tab, Margin = new Thickness(0, 0, 6, 0), Style = Theme("TabPill"),
            };
            AutomationProperties.SetAutomationId(tab, "NothingLibrary" + name.Replace(" ", ""));
            tab.Checked += (_, _) => { _tab = name; Say(null); Render(); };
            _tabs.Add(tab);
            tabs.Children.Add(tab);
        }
        DockPanel.SetDock(tabs, Dock.Top);
        layout.Children.Add(tabs);

        _searchRow = new DockPanel { Margin = new Thickness(0, 0, 6, 10) };
        var go = Button("Search", "Search Hugging Face", "PrimaryButton", Render);
        go.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(go, Dock.Right);
        _searchRow.Children.Add(go);
        _search = new TextBox { Style = Theme("FieldTextBox") };
        AutomationProperties.SetName(_search, "Search Hugging Face models or paste a model link");
        AutomationProperties.SetAutomationId(_search, "NothingLibrarySearch");
        _search.KeyDown += (_, args) => { if (args.Key == Key.Enter) { args.Handled = true; Render(); } };
        var hint = Muted("Search Hugging Face, or paste a model link");
        hint.IsHitTestVisible = false;
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.Margin = new Thickness(12, 0, 0, 0);
        _search.TextChanged += (_, _) => hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var field = new Grid();
        field.Children.Add(_search);
        field.Children.Add(hint);
        _searchRow.Children.Add(field);
        DockPanel.SetDock(_searchRow, Dock.Top);
        layout.Children.Add(_searchRow);

        _status = Muted("");
        _status.Margin = new Thickness(0, 10, 0, 0);
        _status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        DockPanel.SetDock(_status, Dock.Bottom);
        layout.Children.Add(_status);
        layout.Children.Add(new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        Content = new Border
        {
            Child = layout, Background = Brush("Frame"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13), Padding = new Thickness(18, 16, 18, 16),
        };
        PreviewKeyDown += (_, args) => { if (dismiss.Matches(Shortcut.Pressed(args))) { args.Handled = true; Close(); } };
        _downloads.Progressed += OnProgress;
        _downloads.Finished += OnFinished;
        Loaded += (_, _) => Render();
    }

    public void Show(string tab) => _tabs.First(item => (string)item.Content == tab).IsChecked = true;

    protected override void OnClosed(EventArgs args)
    {
        _downloads.Progressed -= OnProgress;
        _downloads.Finished -= OnFinished;
        _closed.Cancel();
        base.OnClosed(args);
    }

    private void OnProgress() { foreach (Action update in _progress.ToArray()) update(); }

    private void OnFinished()
    {
        Say(_downloads.LastError, warning: true);
        Render(keepResults: true);
    }

    private void Render() => Render(false);

    private async void Render(bool keepResults)
    {
        // A finished download only changes the buttons, so search results stay where they are.
        if (keepResults && _tab == "Discover" && _list.Children.Count > 0) { OnProgress(); return; }
        _loading?.Cancel();
        var loading = _loading = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        _progress.Clear();
        _list.Children.Clear();
        _searchRow.Visibility = _tab == "Discover" ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            switch (_tab)
            {
                case "Discover": await RenderDiscover(loading.Token); break;
                case "On this PC": RenderInstalled(); break;
                case "Speech": RenderSpeech(); break;
                default: RenderImages(); break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (loading.IsCancellationRequested) return;
            _list.Children.Clear();
            _list.Children.Add(Card(Stack(Heading("Couldn't reach Hugging Face"),
                Muted("Check your internet connection. Models already on this PC keep working."),
                Button("Try again", "Try again", "ActionButton", Render))));
        }
    }

    private async Task RenderDiscover(CancellationToken cancellation)
    {
        if (!_library.HasChatEngine) _list.Children.Add(EngineCard());
        string query = _search.Text.Trim();
        if (query.Length == 0)
        {
            _list.Children.Add(Muted("Suggested for you. Search above for any other GGUF model, or paste a Hugging Face link."));
            await Task.WhenAll(Suggestions.Select(async item =>
            {
                Border card = Card(Stack(Heading(ShortName(item.Id)), Muted(item.Note)));
                _list.Children.Add(card);
                if (await HuggingFace.ModelAsync(item.Id, cancellation) is not { } model) { _list.Children.Remove(card); return; }
                await FillModel(card, model, item.Note, cancellation);
            }));
            return;
        }
        var searching = Muted("Searching…");
        _list.Children.Add(searching);
        HubModel[] models = await HuggingFace.SearchAsync(query, _supported, cancellation);
        cancellation.ThrowIfCancellationRequested();
        _list.Children.Remove(searching);
        if (models.Length == 0)
        {
            _list.Children.Add(Muted(query.Contains('/')
                ? "No usable model at that link. Check the address, and make sure the page has GGUF files."
                : "No compatible models found. Try a shorter name, such as \"qwen\" or \"gemma\"."));
            return;
        }
        var cards = models.Select(model => (Model: model, Card: Card(Stack(Heading(ShortName(model.Id)), Muted("Checking files…"))))).ToArray();
        foreach (var (_, card) in cards) _list.Children.Add(card);
        await Parallel.ForEachAsync(cards, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation },
            async (item, token) => await await Dispatcher.InvokeAsync(() => FillModel(item.Card, item.Model, null, token)));
    }

    private async Task FillModel(Border card, HubModel model, string? note, CancellationToken cancellation)
    {
        string by = $"by {model.Id[..model.Id.IndexOf('/')]} · {Count(model.Downloads)} downloads";
        var content = Stack(Heading(ShortName(model.Id)), Muted(note is null ? by : note + "\n" + by));
        if (model.Gated)
        {
            content.Children.Add(Muted("The author requires you to accept their terms on Hugging Face, so it can't be downloaded here."));
            card.Child = content;
            return;
        }
        HubVariant[] variants;
        try { variants = HuggingFace.Variants(await HuggingFace.FilesAsync(model.Id, cancellation)); }
        catch (Exception error) when (error is HttpRequestException or JsonException)
        {
            content.Children.Add(Muted("Couldn't load its files. Search again to retry."));
            card.Child = content;
            return;
        }
        if (HuggingFace.Recommend(variants, _hardware) is not { } recommended) { _list.Children.Remove(card); return; }

        var picker = new ComboBox { Style = Theme("FieldCombo"), MinWidth = 250 };
        foreach (HubVariant variant in variants)
        {
            bool unique = variants.Count(other => other.Quantization == variant.Quantization) == 1;
            picker.Items.Add(new ComboBoxItem
            {
                Content = $"{(unique ? variant.Quantization : Path.GetFileNameWithoutExtension(variant.Weights.Name))} · {variant.Size / 1e9:0.0} GB" +
                    (variant == recommended ? " · Recommended" : ""),
                Tag = variant,
            });
        }
        picker.SelectedIndex = Array.IndexOf(variants, recommended);
        AutomationProperties.SetName(picker, $"Version of {ShortName(model.Id)}");
        var fit = Muted("");
        var action = new ContentControl { Focusable = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        var bar = new ProgressLine(Brush("Track"), Brush("Accent"));
        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(action, Dock.Right);
        row.Children.Add(action);
        row.Children.Add(picker);
        content.Children.Add(row);
        content.Children.Add(fit);
        content.Children.Add(bar);

        string? shown = null;
        void Update()
        {
            var variant = (HubVariant)((ComboBoxItem)picker.SelectedItem).Tag;
            string key = $"{model.Id}/{variant.Weights.Path}";
            ModelDownload? job = _downloads.Find(key);
            ModelSlot? installed = Installed(_library.FileFor(model, variant.Weights));
            ModelFit size = HuggingFace.Fit(variant.Size, _hardware);
            fit.Text = job?.Status ?? (installed is not null ? "On this PC" : FitText(size) + (variant.Projector is null ? "" : " · Reads images"));
            fit.Foreground = Brush(job is null && installed is null && size != ModelFit.Good ? "Warning" : "Muted");
            bar.Show(job);
            string state = job is not null ? "cancel" + key : installed is not null ? "use" + key + (installed == _actions.Selected()) : "get" + key;
            if (state == shown) return;
            shown = state;
            action.Content = job is not null ? Button("Cancel", $"Cancel {job.Title}", "ActionButton", job.Stop.Cancel)
                : installed is not null ? UseButton(installed)
                : Button("Download", $"Download {ShortName(model.Id)} {variant.Quantization}", "PrimaryButton", () => Download(key, model, variant));
        }
        picker.SelectionChanged += (_, _) => Update();
        _progress.Add(Update);
        Update();
        card.Child = content;
    }

    private void Download(string key, HubModel model, HubVariant variant)
    {
        if (HuggingFace.Fit(variant.Size, _hardware) == ModelFit.TooLarge && !AlertWindow.Present(this, "Download anyway?",
            "This model needs more memory than this PC has. It may not start.", "Download", "Cancel", null, new Shortcut(Key.Escape), CancellationToken.None)) return;
        Say(null);
        int slot = -1;
        _downloads.Start(key, ShortName(model.Id), async (progress, token) => slot = await _library.DownloadChatAsync(model, variant, progress, token), () =>
        {
            bool first = _actions.Selected() is null;
            _actions.Reload();
            if (first && _actions.Catalog().Find(slot) is { } ready) _actions.Use(ready);
            if (IsLoaded) Say($"{ShortName(model.Id)} is ready.");
        });
    }

    private ModelSlot? Installed(string file) =>
        _actions.Catalog().Slots.FirstOrDefault(slot => !slot.IsRemote && slot.IsAvailable && slot.File.Equals(file, StringComparison.OrdinalIgnoreCase));

    private Button UseButton(ModelSlot slot)
    {
        if (slot == _actions.Selected()) { var current = Button("In use", $"{slot.DisplayName} is in use", "ActionButton", () => { }); current.IsEnabled = false; return current; }
        var use = Button("Use", $"Use {slot.DisplayName}", "ActionButton", () => { _actions.Use(slot); OnProgress(); if (_tab == "On this PC") Render(); });
        return use;
    }

    private void RenderInstalled()
    {
        ModelSlot[] slots = _actions.Catalog().Slots.Where(slot => !slot.IsRemote && !slot.UsesInferSsd).ToArray();
        if (slots.Length == 0) _list.Children.Add(Muted("No chat models yet. Pick one in Discover to get started."));
        foreach (ModelSlot slot in slots)
        {
            long size = SizeOf(slot.File) + SizeOf(slot.Projector);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (slot.IsAvailable && !slot.IsComputerUseOnly) buttons.Children.Add(UseButton(slot));
            var delete = Button("Delete", $"Delete {slot.DisplayName}", "ActionButton", () => Delete(slot.DisplayName, size, () => _library.Remove(slot.Slot), _actions.Reload));
            delete.Margin = new Thickness(6, 0, 0, 0);
            buttons.Children.Add(delete);
            _list.Children.Add(Card(Split(Stack(Heading(slot.DisplayName), Muted(slot.MissingFile is { } missing
                ? $"Missing {missing}" : $"{slot.Quantization} · {size / 1e9:0.0} GB{(slot.Vision ? " · Reads images" : "")}")), buttons)));
        }
    }

    private void RenderSpeech()
    {
        _list.Children.Add(Muted("Used for voice input, Live Call and spoken Computer Use commands. Your voice stays on this PC."));
        string[] installed = _library.SpeechModels();
        string chosen = _actions.SpeechModel();
        string? activeFile = installed.FirstOrDefault(file => ModelLibrary.SpeechName(file).Equals(chosen, StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(file => ModelLibrary.SpeechName(file) == "base.en") ?? installed.FirstOrDefault();
        foreach (var (file, title, note) in SpeechChoices.Concat(installed.Select(Path.GetFileName).OfType<string>()
            .Where(name => SpeechChoices.All(choice => !choice.File.Equals(name, StringComparison.OrdinalIgnoreCase))).Select(name => (name, ModelLibrary.SpeechName(name), "Added by you."))))
        {
            string? path = installed.FirstOrDefault(item => Path.GetFileName(item).Equals(file, StringComparison.OrdinalIgnoreCase));
            string name = ModelLibrary.SpeechName(file), key = "speech/" + file;
            var detail = Muted(note);
            var bar = new ProgressLine(Brush("Track"), Brush("Accent"));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (path is not null)
            {
                bool active = path == activeFile;
                var use = Button(active ? "In use" : "Use", $"Use {title}", "ActionButton", () => { _actions.UseSpeech(name); Render(); });
                use.IsEnabled = !active;
                buttons.Children.Add(use);
                if (path.StartsWith(_library.Speech, StringComparison.OrdinalIgnoreCase))
                {
                    var delete = Button("Delete", $"Delete {title}", "ActionButton", () => Delete(title, SizeOf(path), () => _library.DeleteFile(path), () => { if (active) _actions.UseSpeech("parakeet"); }));
                    delete.Margin = new Thickness(6, 0, 0, 0);
                    buttons.Children.Add(delete);
                }
            }
            else
            {
                Button button = null!;
                button = Button("Download", $"Download {title}", "PrimaryButton", () =>
                {
                    if (_downloads.Find(key) is { } running) { running.Stop.Cancel(); return; }
                    Say(null);
                    _downloads.Start(key, title, async (progress, token) =>
                    {
                        HubFile weights = (await HuggingFace.FilesAsync(SpeechRepo, token)).FirstOrDefault(item => item.Path == file)
                            ?? throw new InvalidOperationException("This file is no longer on Hugging Face.");
                        await _library.DownloadAsync([(weights, Path.Combine(_library.Speech, file))], progress, token);
                    }, () => _actions.UseSpeech(name));
                });
                buttons.Children.Add(button);
                Track(key, note, detail, bar, button);
            }
            _list.Children.Add(Card(Stack(Split(Stack(Heading(title), detail), buttons), bar)));
        }
    }

    private void RenderImages()
    {
        bool ready = File.Exists(Path.Combine(_library.ImageEngine, "sd-server.exe"));
        var detail = Muted("");
        string note = ready ? "Ready. Turn on image mode in chat to create pictures."
            : "Creates and edits pictures on this PC. Includes the image engine, DreamShaper 8 and three art styles. About 2.2 GB. A dedicated graphics card is recommended.";
        detail.Text = note;
        var bar = new ProgressLine(Brush("Track"), Brush("Accent"));
        Button button;
        if (ready)
            button = Button("Delete", "Delete image generation", "ActionButton", () => Delete("Image generation", 0, () =>
            {
                foreach (PinnedAsset asset in ModelLibrary.ImageAssets().Where(asset => asset.Category is not null))
                    _library.DeleteFile(Path.Combine(Path.GetDirectoryName(_library.ImageEngine)!, asset.Category!, asset.Name));
                Directory.Delete(_library.ImageEngine, recursive: true);
            }, _actions.ImagesInstalled));
        else
        {
            button = Button("Download", "Download image generation", "PrimaryButton", () =>
            {
                if (_downloads.Find(ImagesKey) is { } running) { running.Stop.Cancel(); return; }
                Say(null);
                _downloads.Start(ImagesKey, "Image generation", _library.InstallImagesAsync, _actions.ImagesInstalled);
            });
            Track(ImagesKey, note, detail, bar, button);
        }
        button.VerticalAlignment = VerticalAlignment.Center;
        _list.Children.Add(Card(Stack(Split(Stack(Heading("Image generation"), detail), button), bar)));
    }

    private Border EngineCard()
    {
        const string note = "This edition of Nothing doesn't include the local model engine. Download it to run models on this PC.";
        var detail = Muted(note);
        var bar = new ProgressLine(Brush("Track"), Brush("Accent"));
        Button button = Button("Download", "Download the local model engine", "PrimaryButton", () =>
        {
            if (_downloads.Find(EngineKey) is { } running) { running.Stop.Cancel(); return; }
            _downloads.Start(EngineKey, "Local model engine", _library.InstallChatEngineAsync, () => { _actions.Reload(); Render(); });
        });
        Track(EngineKey, note, detail, bar, button);
        return Card(Stack(Split(Stack(Heading("Local model engine"), detail), button), bar));
    }

    private void Track(string key, string note, TextBlock detail, ProgressLine bar, Button button)
    {
        void Update()
        {
            ModelDownload? job = _downloads.Find(key);
            detail.Text = job?.Status ?? note;
            button.Content = job is null ? "Download" : "Cancel";
            bar.Show(job);
        }
        _progress.Add(Update);
        Update();
    }

    private async void Delete(string name, long bytes, Action remove, Action after)
    {
        if (!AlertWindow.Present(this, $"Delete {name}?", bytes > 0 ? $"This frees {bytes / 1e9:0.0} GB. You can download it again later." : "You can download it again later.",
            "Delete", "Cancel", null, new Shortcut(Key.Escape), CancellationToken.None)) return;
        Say($"Deleting {name}…");
        try
        {
            await _actions.Unload();
            await Task.Run(remove);
            after();
            Say($"{name} was deleted.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Say($"Couldn't delete {name}. Close any reply in progress and try again.", warning: true);
        }
        Render();
    }

    private void Say(string? message, bool warning = false)
    {
        _status.Text = message ?? "";
        _status.Foreground = Brush(warning ? "Warning" : "Muted");
        _status.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string FitText(ModelFit fit) => fit switch
    {
        ModelFit.Good => "Runs well on this PC",
        ModelFit.Slow => "Runs on this PC, but slowly",
        _ => "Too large for this PC",
    };

    private static string ShortName(string id)
    {
        string name = id[(id.IndexOf('/') + 1)..];
        return name.EndsWith("-GGUF", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;
    }

    private static string Count(long value) => value >= 1_000_000 ? $"{value / 1e6:0.#}M" : value >= 1000 ? $"{value / 1e3:0.#}K" : value.ToString();
    private static long SizeOf(string? file) => file is not null && File.Exists(file) ? new FileInfo(file).Length : 0;

    private static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (UIElement child in children) panel.Children.Add(child);
        return panel;
    }

    private static DockPanel Split(UIElement main, UIElement side)
    {
        var panel = new DockPanel();
        DockPanel.SetDock(side, Dock.Right);
        panel.Children.Add(side);
        panel.Children.Add(main);
        return panel;
    }

    private Border Card(UIElement child) => new()
    {
        Background = Brush("Panel"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
        Padding = new Thickness(14, 11, 14, 12), Margin = new Thickness(0, 0, 0, 8), Child = child,
    };

    private static TextBlock Heading(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis };
    private TextBlock Muted(string text) => new() { Text = text, Style = Theme("MutedText"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 8, 4) };

    private Button Button(string content, string label, string style, Action click)
    {
        var button = new Button { Content = content, Style = Theme(style), BorderBrush = Brush("Line"), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    private Style Theme(string name) => (Style)FindResource(name);
    private Brush Brush(string name) => (Brush)FindResource(name);

    private sealed class ProgressLine : Border
    {
        private readonly Border _fill;

        public ProgressLine(Brush track, Brush fill)
        {
            Height = 4;
            Background = track;
            CornerRadius = new CornerRadius(2);
            Margin = new Thickness(0, 6, 0, 2);
            Child = _fill = new Border { Background = fill, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left };
            Visibility = Visibility.Collapsed;
        }

        public void Show(ModelDownload? job)
        {
            Visibility = job is null ? Visibility.Collapsed : Visibility.Visible;
            _fill.Width = Math.Max(0, ActualWidth) * (job?.Fraction ?? 0);
        }
    }
}
