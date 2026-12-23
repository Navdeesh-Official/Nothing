using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nothing;

public partial class MainWindow
{
    private readonly HashSet<Guid> _expandedSearches = [];
    private StackPanel? _liveToolCards;
    private readonly Dictionary<Guid, ContentControl> _activeToolCards = [];

    private void ShowToolActivity(Generation run, Guid id, Func<FrameworkElement> content)
    {
        if (_generation != run || _quitting) return;
        if (_state.Chats.FirstOrDefault(chat => chat.Id == run.Chat) is { } chat)
        {
            PutChat(chat with
            {
                Messages = chat.Messages.Select(message => message.Id == run.Reply
                    ? message with { Searches = run.Searches, Activities = run.Activities } : message).ToArray(),
            });
            _store.Save(_state);
        }
        if (_state.ActiveChat != run.Chat || _liveToolCards is null) return;
        bool follow = IsNearEnd();
        UpdateToolCard(id, content());
        if (follow) ScrollToEnd();
    }

    private void AddToolCards(Panel body, ChatMessage message, Generation? run)
    {
        if (run is not null)
        {
            _liveToolCards = new StackPanel();
            foreach (SearchActivity search in run.Searches) UpdateToolCard(search.Id, SearchCard(search.Id, search));
            foreach (WorkspaceActivity activity in run.Activities ?? []) UpdateToolCard(activity.Id, WorkspaceCard(activity));
            body.Children.Add(_liveToolCards);
            return;
        }
        foreach (SearchActivity search in message.GetSearches())
            body.Children.Add(SearchCard(search.Id == default ? message.Id : search.Id, search));
        foreach (WorkspaceActivity activity in message.Activities ?? []) body.Children.Add(WorkspaceCard(activity));
    }

    private void UpdateToolCard(Guid id, FrameworkElement content)
    {
        if (_liveToolCards is null) return;
        if (!_activeToolCards.TryGetValue(id, out ContentControl? slot))
        {
            slot = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            _activeToolCards.Add(id, slot);
            _liveToolCards.Children.Add(slot);
        }
        slot.Content = content;
    }

    private FrameworkElement SearchCard(Guid reply, SearchActivity activity)
    {
        SearchHit[] hits = activity.Hits ?? [];
        string heading = activity.Phase switch
        {
            SearchPhase.Running => "Searching the web…",
            SearchPhase.Failed => "Web search unavailable",
            SearchPhase.Canceled => "Web search stopped",
            _ => "Web search",
        };
        var card = new StackPanel();
        var bar = new DockPanel { LastChildFill = true };
        if (activity.Phase == SearchPhase.Found || activity.Limit.HasValue)
        {
            string count = $"{hits.Length} {(hits.Length == 1 ? "result" : "results")}";
            string metaText = activity.Phase == SearchPhase.Found ? $"{activity.Provider} · {count}" : $"Up to {activity.Limit}";
            var meta = new TextBlock
            {
                Text = metaText, ToolTip = activity.Limit is int limit ? $"The model requested up to {limit} results." : null,
                Style = StyleFor("MutedText"), Margin = new Thickness(9, 0, 0, 0),
            };
            DockPanel.SetDock(meta, Dock.Right);
            bar.Children.Add(meta);
        }
        var icon = new TextBlock
        {
            Text = "\uE721", Style = StyleFor("Glyph"), FontSize = 13, Foreground = Brush("Secondary"),
            Margin = new Thickness(0, 0, 8, 0),
        };
        DockPanel.SetDock(icon, Dock.Left);
        bar.Children.Add(icon);
        var status = new TextBlock { Text = heading, FontSize = 13, FontWeight = FontWeights.SemiBold };
        AutomationProperties.SetAutomationId(status, "NothingWebSearchStatus");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        bar.Children.Add(status);
        card.Children.Add(bar);
        if (!string.IsNullOrWhiteSpace(activity.Query))
        {
            var query = new TextBlock
            {
                Text = activity.Query, Foreground = Brush("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
                LineHeight = 16, MaxHeight = 34, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = activity.Query,
                Margin = new Thickness(0, 4, 0, 0),
            };
            AutomationProperties.SetAutomationId(query, "NothingWebSearchQuery");
            card.Children.Add(query);
        }
        if (activity.Phase == SearchPhase.Running)
        {
            card.Children.Add(new ProgressBar
            {
                Height = 2, IsIndeterminate = SystemParameters.ClientAreaAnimation, Value = 35,
                Background = Brush("Line"), Foreground = Brush("Ink"), BorderThickness = new Thickness(0),
                Margin = new Thickness(0, 9, 0, 1),
            });
        }
        if (activity.Note is { Length: > 0 } note)
            card.Children.Add(new TextBlock
            {
                Text = note, Foreground = Brush("Secondary"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            });

        if (hits.Length > 0)
        {
            var results = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            var extra = new Button
            {
                Style = StyleFor("ActionButton"), HorizontalAlignment = HorizontalAlignment.Left,
                MinHeight = 25, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 3, 0, 0),
                Visibility = hits.Length > 2 ? Visibility.Visible : Visibility.Collapsed,
            };
            AutomationProperties.SetAutomationId(extra, "NothingMoreSearchResults");
            extra.Click += (_, _) =>
            {
                if (!_expandedSearches.Add(reply)) _expandedSearches.Remove(reply);
                DrawRows();
            };
            card.Children.Add(results);
            card.Children.Add(extra);
            DrawRows();

            void DrawRows()
            {
                bool expanded = _expandedSearches.Contains(reply);
                results.Children.Clear();
                foreach ((SearchHit hit, int index) in hits.Take(expanded ? hits.Length : 2).Select((hit, index) => (hit, index)))
                    results.Children.Add(SearchResultRow(hit, index + 1));
                extra.Content = expanded ? "Show fewer results" : $"Show all {hits.Length} results";
            }
        }
        var frame = new Border
        {
            Child = card, Background = Brush("Panel"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 9),
        };
        AutomationProperties.SetAutomationId(frame, "NothingWebSearchCard");
        return frame;
    }

    private FrameworkElement SearchResultRow(SearchHit hit, int rank)
    {
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(27) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(17) });
        content.Children.Add(new TextBlock
        {
            Text = $"[{rank}]", Style = StyleFor("KeyText"), VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        });
        var words = new StackPanel();
        words.Children.Add(new TextBlock
        {
            Text = hit.Title, FontWeight = FontWeights.SemiBold, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        string domain = hit.Url.IsAbsoluteUri ? hit.Url.Host : "";
        if (domain.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) domain = domain[4..];
        words.Children.Add(new TextBlock
        {
            Text = domain, Foreground = Brush("Muted"), FontSize = 10.5,
            FontFamily = (FontFamily)FindResource("MonoFont"), Margin = new Thickness(0, 2, 0, 0),
        });
        if (!string.IsNullOrWhiteSpace(hit.Snippet))
            words.Children.Add(new TextBlock
            {
                Text = hit.Snippet, Foreground = Brush("Secondary"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
                LineHeight = 15, MaxHeight = 31, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0),
            });
        Grid.SetColumn(words, 1);
        content.Children.Add(words);
        var external = new TextBlock
        {
            Text = "\uE8A7", Style = StyleFor("Glyph"), FontSize = 10, VerticalAlignment = VerticalAlignment.Top,
            Foreground = Brush("Muted"), Margin = new Thickness(5, 3, 0, 0),
        };
        Grid.SetColumn(external, 2);
        content.Children.Add(external);
        var row = new Button
        {
            Content = content, Style = StyleFor("ActionButton"), Padding = new Thickness(5, 5, 5, 5),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = hit.Url.OriginalString,
        };
        AutomationProperties.SetName(row, $"Open result {rank}: {hit.Title}");
        row.Click += (_, _) => OpenSearchResult(hit.Url);
        return new Border
        {
            Child = row, BorderBrush = Brush("Line"), BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 1, 0, 1),
        };
    }

    private void OpenSearchResult(Uri url)
    {
        if (url.IsAbsoluteUri && url.Scheme is "http" or "https")
        {
            try
            {
                Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
                return;
            }
            catch (Win32Exception) { }
        }
        ShowAlert("Couldn't open this result", "Copy the response to get its search links.", "Done");
    }

    private static string WithSearchLinks(string answer, SearchActivity[] evidence)
    {
        SearchHit[] hits = evidence.SelectMany(search => search.Hits ?? [])
            .Where(item => item.Url.IsAbsoluteUri && item.Url.Scheme is "http" or "https").DistinctBy(hit => hit.Url).ToArray();
        if (hits.Length == 0) return answer;
        string links = string.Join("\n", hits
            .Select((item, index) =>
                $"{index + 1}. [{item.Title.Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]")}](<{item.Url.AbsoluteUri}>)"));
        return answer + "\n\n## Sources\n\n" + links;
    }
}
