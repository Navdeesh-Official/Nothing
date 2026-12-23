using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Nothing;

public partial class MainWindow
{
    private MarkdownView.Live? _liveThinking;
    private Expander? _thinkingPanel;
    private bool _refreshingThinkingMode;
    private InferSsdReasoning QwenReasoning => Enum.IsDefined(_state.QwenReasoning) ? _state.QwenReasoning : InferSsdReasoning.XHigh;

    private ThinkingLevel CurrentProviderThinking(ProviderConfig provider)
    {
        if (_state.ProviderThinking is { } map && map.TryGetValue(provider.Id, out ThinkingLevel saved))
        {
            ThinkingLevel[] supported = ProviderPresets.SupportedThinkingLevels(provider);
            if (supported.Contains(saved)) return saved;
        }
        return provider.DefaultThinking;
    }

    private void InitializeThinking()
    {
        var button = _composer.ThinkingButton;
        RefreshThinkingMode(SelectedModel);
        button.Checked += Change;
        button.Unchecked += Change;

        void Change(object sender, RoutedEventArgs args)
        {
            if (_refreshingThinkingMode) return;
            if (SelectedModel?.RemoteProvider is { } remote)
            {
                RefreshThinkingMode(SelectedModel);
                ShowProviderThinkingModes(remote);
                return;
            }
            if (SelectedModel?.UsesInferSsd == true)
            {
                RefreshThinkingMode(SelectedModel);
                ShowQwenReasoningModes();
                return;
            }
            _state = _state with { Thinking = button.IsChecked == true };
            _store.Save(_state);
            RefreshThinkingMode(SelectedModel);
        }
    }

    private void RefreshThinkingMode(ModelSlot? model)
    {
        var button = _composer.ThinkingButton;
        if (model?.RemoteProvider is { } remote)
        {
            ThinkingLevel level = CurrentProviderThinking(remote);
            bool active = level is not (ThinkingLevel.Off or ThinkingLevel.Instant);
            if (button.IsChecked != active)
            {
                _refreshingThinkingMode = true;
                button.IsChecked = active;
                _refreshingThinkingMode = false;
            }
            string lbl = ProviderPresets.ThinkingLabel(level);
            string remoteHint = $"Thinking level is {lbl} ({remote.Name}). Click to choose level.";
            button.ToolTip = remoteHint;
            AutomationProperties.SetName(button, $"Thinking level, {lbl}");
            AutomationProperties.SetHelpText(button, remoteHint);
            return;
        }

        bool qwen = model?.UsesInferSsd == true;
        bool enabled = qwen ? QwenReasoning != InferSsdReasoning.Off : _state.Thinking;
        if (button.IsChecked != enabled)
        {
            _refreshingThinkingMode = true;
            button.IsChecked = enabled;
            _refreshingThinkingMode = false;
        }
        string hint = qwen ? $"Thinking mode is {QwenReasoning}. Choose a mode for new replies."
            : enabled ? "Thinking on for new replies. Click to turn off." : "Thinking off. Click to turn on for new replies.";
        button.ToolTip = hint;
        AutomationProperties.SetName(button, qwen ? $"Thinking mode, {QwenReasoning}" : "Thinking mode");
        AutomationProperties.SetHelpText(button, hint);
    }

    private void ShowProviderThinkingModes(ProviderConfig provider)
    {
        var menu = new ContextMenu { PlacementTarget = _composer.ThinkingButton, Placement = PlacementMode.Top, MinWidth = 175 };
        AutomationProperties.SetName(menu, $"{provider.Name} thinking levels");
        ThinkingLevel current = CurrentProviderThinking(provider);
        foreach (ThinkingLevel mode in ProviderPresets.SupportedThinkingLevels(provider))
        {
            ThinkingLevel choiceLevel = mode;
            bool selected = current == mode;
            string caption = mode switch
            {
                ThinkingLevel.Instant => "Instant  (fastest)",
                ThinkingLevel.Low => "Low",
                ThinkingLevel.Medium => "Medium  (balanced)",
                ThinkingLevel.High => "High  (deep reasoning)",
                ThinkingLevel.XHigh => "XHigh  (maximum)",
                _ => "Off",
            };
            var choice = new MenuItem
            {
                Header = caption,
                IsCheckable = true,
                IsChecked = selected,
                InputGestureText = selected ? "✓" : "",
            };
            choice.Click += (_, _) =>
            {
                var next = _state.ProviderThinking is null
                    ? new Dictionary<string, ThinkingLevel>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, ThinkingLevel>(_state.ProviderThinking, StringComparer.OrdinalIgnoreCase);
                next[provider.Id] = choiceLevel;
                _state = _state with { ProviderThinking = next };
                _store.Save(_state);
                RefreshThinkingMode(SelectedModel);
            };
            menu.Items.Add(choice);
        }
        menu.IsOpen = true;
    }

    private void ShowQwenReasoningModes()
    {
        var menu = new ContextMenu { PlacementTarget = _composer.ThinkingButton, Placement = PlacementMode.Top, MinWidth = 130 };
        AutomationProperties.SetName(menu, "Qwen thinking modes");
        foreach (InferSsdReasoning mode in Enum.GetValues<InferSsdReasoning>())
        {
            bool selected = QwenReasoning == mode;
            var choice = new MenuItem
            {
                Header = mode.ToString(), IsCheckable = true, IsChecked = selected, InputGestureText = selected ? "✓" : "",
            };
            choice.Click += (_, _) =>
            {
                _state = _state with { QwenReasoning = mode };
                _store.Save(_state);
                RefreshThinkingMode(SelectedModel);
            };
            menu.Items.Add(choice);
        }
        menu.IsOpen = true;
    }

    private void AddLiveThinking(Panel body)
    {
        _liveThinking = new MarkdownView.Live(text => _ = CopyAsync(text), thinking: true);
        _thinkingPanel = ThinkingPanel(_liveThinking.View, expanded: true);
        _thinkingPanel.Visibility = Visibility.Collapsed;
        body.Children.Add(_thinkingPanel);
    }

    private void AddSavedThinking(Panel body, string thought)
    {
        Expander panel = ThinkingPanel(null, expanded: false);
        panel.Expanded += LoadThinking;
        body.Children.Add(panel);

        void LoadThinking(object sender, RoutedEventArgs e)
        {
            if (e.Source != panel) return;
            ((Border)panel.Content).Child = MarkdownView.Create(thought, false, text => _ = CopyAsync(text));
            panel.Expanded -= LoadThinking;
        }
    }

    private static Expander ThinkingPanel(FrameworkElement? markdown, bool expanded)
    {
        var panel = new Expander
        {
            Header = "Thinking", Foreground = Brush("Secondary"), IsExpanded = expanded,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, FontSize = 12,
            Margin = new Thickness(0, 0, 0, 9),
            Content = new Border
            {
                BorderBrush = Brush("Line"), BorderThickness = new Thickness(2, 0, 0, 0),
                Padding = new Thickness(10, 4, 0, 1), Margin = new Thickness(3, 4, 0, 0), Child = markdown,
            },
        };
        AutomationProperties.SetAutomationId(panel, "NothingThinkingPanel");
        return panel;
    }
}
