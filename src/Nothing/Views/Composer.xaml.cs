using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing;

public partial class Composer : UserControl
{
    internal event Action? Changed, Submitted, Stopped, CaptureRequested, FileRequested, ModelRequested, EditCanceled;
    internal event Action<PendingPhoto>? PhotoOpened, PhotoRemoved;
    internal event Action<PendingDocument>? DocumentRemoved;
    private string _sendShortcut = "Enter";

    public Composer()
    {
        InitializeComponent();
#if NOTHING_LAPTOP
        FileButton.ToolTip = "Attach documents and images";
        AutomationProperties.SetName(FileButton, "Attach files");
#endif
    }

    internal string InputText
    {
        get => Prompt.Text;
        set => Prompt.Text = value;
    }

    internal void FocusInput()
    {
        Keyboard.Focus(Prompt);
        Prompt.CaretIndex = Prompt.Text.Length;
    }

    internal void ApplyMode(bool compact)
    {
        Shell.Background = Brush(compact ? "QuickField" : "Panel");
        Shell.BorderBrush = Brush(compact ? "QuickLine" : "Line");
        Prompt.FontSize = compact ? 17 : 15;
        Prompt.MinHeight = compact ? 37 : 48;
        Placeholder.FontSize = Prompt.FontSize;
        UpdateLineHint();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (LineHint is not null) UpdateLineHint();
    }

    private void UpdateLineHint()
    {
        double minimum = ToolButtons?.Content is null ? 520 : 690;
        LineHint.Visibility = ActualWidth >= minimum ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetShortcuts(string send, string newLine, string stop)
    {
        _sendShortcut = send;
        Send.ToolTip = $"Send prompt ({send})";
        Stop.ToolTip = $"Stop generation ({stop})";
        LineHint.Text = $"{newLine} for new line";
    }

    internal void InsertNewLine()
    {
        int start = Prompt.SelectionStart;
        Prompt.SelectedText = Environment.NewLine;
        Prompt.Select(start + Environment.NewLine.Length, 0);
    }

    internal void SetModel(ModelSlot? model, string shortcut)
    {
        Slot.Text = shortcut;
        ModelButton.ToolTip = model is null ? "Choose a model"
            : string.IsNullOrEmpty(shortcut) ? $"Choose a model ({model.Quantization ?? model.DisplayName})"
            : $"Choose a model ({shortcut} for this model)";
        Slot.Visibility = model is null || string.IsNullOrEmpty(shortcut) ? Visibility.Collapsed : Visibility.Visible;
        ModelName.Text = model?.DisplayName ?? "No model";
        AutomationProperties.SetName(ModelButton, model is null ? "Choose model" : $"Choose model, selected {model.DisplayName}");
    }

    internal void ApplyImageMode(bool image, string? model)
    {
        ToolButtons.Visibility = ThinkingButton.Visibility = image ? Visibility.Collapsed : Visibility.Visible;
        Placeholder.Text = image ? "Describe the image…" : "Ask anything…";
        SendLabel.Text = image ? "Generate" : "Send";
        string action = image ? "Generate image" : "Send prompt";
        Send.ToolTip = $"{action} ({_sendShortcut})";
        AutomationProperties.SetName(Send, action);
        if (!image) return;
        Slot.Visibility = Visibility.Collapsed;
        ModelName.Text = model ?? "Image settings";
        ModelButton.ToolTip = "Image settings";
        AutomationProperties.SetName(ModelButton, "Image model settings");
    }

    internal void SetState(bool canSend, bool busy, bool capture, bool editing, string captureHint)
    {
        EditBar.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        EditBar.IsEnabled = !busy && !capture;
        Send.IsEnabled = canSend;
        Send.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        Stop.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        FileButton.IsEnabled = !capture;
        CaptureButton.IsEnabled = !capture;
        CaptureButton.ToolTip = captureHint;
    }

    internal void SetAttachments(IReadOnlyList<PendingPhoto> photos, IReadOnlyList<PendingDocument> documents)
    {
        AttachmentStrip.Children.Clear();
        foreach (PendingPhoto photo in photos)
        {
            var image = new Image { Source = Desktop.Preview(photo.Bytes, 180), Stretch = Stretch.UniformToFill };
            var tile = new Button
            {
                Style = StyleFor("ActionButton"), Width = 74, Height = 49, Padding = new Thickness(3),
                Background = Brush("Raised"), BorderBrush = Brush("Line"), ToolTip = $"Preview {photo.Photo.Name}",
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
                Content = image,
            };
            AutomationProperties.SetName(tile, $"Preview {photo.Photo.Name}");
            tile.Click += (_, _) => PhotoOpened?.Invoke(photo);
            var remove = new Button
            {
                Style = StyleFor("IconButton"), Width = 21, Height = 21, MinHeight = 21, FontSize = 10,
                Content = "\uE8BB", Background = Brush("Frame"), VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Remove image",
            };
            AutomationProperties.SetName(remove, $"Remove {photo.Photo.Name}");
            remove.Click += (_, _) => PhotoRemoved?.Invoke(photo);
            var grid = new Grid { Margin = new Thickness(0, 0, 7, 0) };
            grid.Children.Add(tile);
            grid.Children.Add(remove);
            AttachmentStrip.Children.Add(grid);
        }
        foreach (PendingDocument pending in documents)
        {
            DocumentAttachment document = pending.Document;
            var chip = new Border
            {
                CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                BorderBrush = Brush("Line"), Background = Brush("Raised"),
                Margin = new Thickness(0, 0, 7, 0), Padding = new Thickness(8, 2, 3, 2),
                ToolTip = document.Caption,
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock
            {
                Text = document.Caption, MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0),
            });
            var remove = new Button { Style = StyleFor("IconButton"), Content = "\uE8BB", ToolTip = "Remove attachment" };
            AutomationProperties.SetName(remove, $"Remove {document.Name}");
            remove.Click += (_, _) => DocumentRemoved?.Invoke(pending);
            row.Children.Add(remove);
            chip.Child = row;
            AttachmentStrip.Children.Add(chip);
        }
        AttachmentScroll.Visibility = photos.Count + documents.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PromptChanged(object sender, TextChangedEventArgs e)
    {
        Placeholder.Visibility = Prompt.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Changed?.Invoke();
    }
    private void SendClick(object sender, RoutedEventArgs e) => Submitted?.Invoke();
    private void StopClick(object sender, RoutedEventArgs e) => Stopped?.Invoke();
    private void CaptureClick(object sender, RoutedEventArgs e) => CaptureRequested?.Invoke();
    private void FileClick(object sender, RoutedEventArgs e) => FileRequested?.Invoke();
    private void ModelClick(object sender, RoutedEventArgs e) => ModelRequested?.Invoke();
    private void CancelEditClick(object sender, RoutedEventArgs e) => EditCanceled?.Invoke();

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
    private static Style StyleFor(string key) => (Style)Application.Current.FindResource(key);
}
