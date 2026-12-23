using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing;

internal static class ChatWidgetView
{
    public static FrameworkElement Create(ChatWidget widget, Action<int[]> saveChecks, bool secondary)
    {
        PresetData data = widget.Data;
        string title = data.Title.Length > 0 ? data.Title : data.Preset switch
        {
            "bar" => "Bar chart", "line" => "Line chart", "area" => "Area chart",
            "scatter" => "Scatter plot", "pie" => "Pie chart", "donut" => "Donut chart",
            "table" => "Data table", "metrics" => "Metrics", "steps" => "Steps",
            "timeline" => "Timeline", "progress" => "Progress", "checklist" => "Checklist",
            "choices" => "Options", "tabs" => "Sections", _ => "Details",
        };
        FrameworkElement Build() => data.Preset switch
        {
            "table" => Table(data),
            "checklist" => Checklist(data.Items, widget.Checked ?? [], saveChecks),
            "tabs" => Selection(data.Items, tabs: true),
            "choices" => Selection(data.Items, tabs: false),
            "accordion" => Accordion(data.Items),
            "metrics" => Metrics(data.Items),
            "steps" or "timeline" => Sequence(data),
            "progress" => Progress(data),
            _ => Chart(data, title),
        };
        var stack = new StackPanel();
        if (secondary)
        {
            var expander = new Expander { Header = title, Foreground = Brush("Ink"), FontWeight = FontWeights.SemiBold };
            expander.Expanded += (_, _) => expander.Content ??= Build();
            stack.Children.Add(expander);
        }
        else
        {
            stack.Children.Add(Label(title, strong: true, size: 14));
            stack.Children.Add(Build());
        }
        var card = new Border
        {
            Background = Brush("Panel"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 11),
            Margin = new Thickness(0, 9, 0, 2), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = stack,
        };
        AutomationProperties.SetAutomationId(card, "NothingChatPreset");
        AutomationProperties.SetName(card, title);
        return card;
    }

    private static FrameworkElement Chart(PresetData data, string title)
    {
        var panel = Stack();
        var plot = new PresetPlot(data) { Height = 191, Margin = new Thickness(0, 2, 0, 9) };
        AutomationProperties.SetName(plot, title);
        panel.Children.Add(plot);
        var footer = new DockPanel();
        var list = Picker(data.Labels, "Inspect data point");
        list.HorizontalAlignment = HorizontalAlignment.Left;
        list.MaxWidth = 205;
        var value = Label("", strong: true, color: "Secondary");
        value.Margin = new Thickness(12, 0, 0, 0);
        AutomationProperties.SetLiveSetting(value, AutomationLiveSetting.Polite);
        list.SelectionChanged += (_, _) => Update();
        plot.PointChosen = index => list.SelectedIndex = index;
        footer.Children.Add(list);
        footer.Children.Add(value);
        panel.Children.Add(footer);
        var grid = new Expander { Header = "View data", Foreground = Brush("Secondary"), Margin = new Thickness(0, 9, 0, 0) };
        grid.Expanded += (_, _) => grid.Content ??= Table(data with
        {
            Columns = data.Preset == "scatter" ? ["Label", "X", "Y"] : ["Label", data.Unit.Length == 0 ? "Value" : $"Value ({data.Unit})"],
            Rows = data.Labels.Select((label, index) => data.Preset == "scatter"
                ? new[] { label, Number(data.X[index]), Number(data.Values[index]) }
                : new[] { label, Number(data.Values[index]) }).ToArray(),
        });
        panel.Children.Add(grid);
        Update();
        return panel;

        void Update()
        {
            int index = Math.Max(0, list.SelectedIndex);
            plot.Select(index);
            string prefix = data.Preset == "scatter" ? $"x {Number(data.X[index])}  ·  y " : "";
            string share = data.IsCircular ? $"  ·  {data.Values[index] / data.Values.Sum():P0}" : "";
            value.Text = prefix + data.FormatValue(index) + share;
        }
    }

    private static FrameworkElement Table(PresetData data)
    {
        var grid = new Grid { MinWidth = data.Columns.Length * 86, Margin = new Thickness(0, 7, 0, 2) };
        foreach (string _ in data.Columns) grid.ColumnDefinitions.Add(new ColumnDefinition());
        var headers = new Button[data.Columns.Length];
        int columnSort = -1;
        bool descending = false;
        grid.RowDefinitions.Add(new RowDefinition());
        for (int index = 0; index < headers.Length; index++)
        {
            int column = index;
            Button button = new()
            {
                Style = Style("ActionButton"), Content = Label(data.Columns[index], strong: true),
                HorizontalContentAlignment = HorizontalAlignment.Left, Background = Brush("Raised"),
                ToolTip = "Sort by " + data.Columns[index],
            };
            AutomationProperties.SetName(button, "Sort by " + data.Columns[index]);
            button.Click += (_, _) =>
            {
                descending = columnSort == column && !descending;
                columnSort = column;
                Rebuild();
            };
            headers[index] = button;
            Grid.SetColumn(button, index);
            grid.Children.Add(button);
        }
        Rebuild();
        return new ScrollViewer
        {
            Content = grid, MaxHeight = 250, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        void Rebuild()
        {
            if (grid.Children.Count > headers.Length) grid.Children.RemoveRange(headers.Length, grid.Children.Count - headers.Length);
            while (grid.RowDefinitions.Count > 1) grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
            IEnumerable<string[]> rows = data.Rows;
            if (columnSort >= 0)
            {
                int column = columnSort;
                bool numeric = data.Rows.All(row => double.TryParse(row[column], NumberStyles.Float, CultureInfo.InvariantCulture, out _));
                rows = numeric ? rows.OrderBy(row => double.Parse(row[column], CultureInfo.InvariantCulture))
                    : rows.OrderBy(row => row[column], StringComparer.CurrentCultureIgnoreCase);
                if (descending) rows = rows.Reverse();
            }
            for (int column = 0; column < headers.Length; column++)
            {
                headers[column].Content = Label(data.Columns[column] + (column == columnSort ? descending ? "  ↓" : "  ↑" : ""), strong: true);
                AutomationProperties.SetItemStatus(headers[column], column == columnSort
                    ? descending ? "Sorted descending" : "Sorted ascending" : "");
            }
            foreach (string[] cells in rows)
            {
                int row = grid.RowDefinitions.Count;
                grid.RowDefinitions.Add(new RowDefinition());
                for (int column = 0; column < cells.Length; column++)
                {
                    var cell = new Border
                    {
                        Padding = new Thickness(8, 6, 8, 6), Background = Brush(row % 2 == 0 ? "Raised" : "Panel"),
                        Child = Label(cells[column], color: "Secondary"),
                    };
                    Grid.SetRow(cell, row);
                    Grid.SetColumn(cell, column);
                    grid.Children.Add(cell);
                }
            }
        }
    }

    private static FrameworkElement Checklist(PresetItem[] items, int[] checkedItems, Action<int[]> save)
    {
        var panel = Stack();
        var completed = checkedItems.ToHashSet();
        var count = Label("", color: "Muted");
        panel.Children.Add(count);
        for (int index = 0; index < items.Length; index++)
        {
            int id = index;
            PresetItem item = items[index];
            var check = new CheckBox
            {
                Content = Item(item), IsChecked = completed.Contains(index), Foreground = Brush("Ink"),
                Margin = new Thickness(0, 6, 0, 3), VerticalContentAlignment = VerticalAlignment.Top,
            };
            AutomationProperties.SetName(check, item.Label);
            check.Checked += (_, _) => { completed.Add(id); Update(); };
            check.Unchecked += (_, _) => { completed.Remove(id); Update(); };
            panel.Children.Add(check);
        }
        count.Text = $"{completed.Count} of {items.Length} checked";
        return Bounded(panel);

        void Update()
        {
            count.Text = $"{completed.Count} of {items.Length} checked";
            save(completed.Order().ToArray());
        }
    }

    private static FrameworkElement Selection(PresetItem[] items, bool tabs)
    {
        var panel = Stack();
        var detail = Label(items[0].Text, color: "Secondary");
        detail.Margin = new Thickness(2, 8, 0, 0);
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Polite);
        if (tabs && items.Length <= 5)
        {
            var strip = new WrapPanel();
            var buttons = new Button[items.Length];
            for (int index = 0; index < items.Length; index++)
            {
                int selected = index;
                var button = new Button
                {
                    Style = Style(index == 0 ? "PrimaryButton" : "ActionButton"),
                    Content = items[index].Label, Margin = new Thickness(0, 0, 4, 4), ToolTip = items[index].Label,
                };
                button.Click += (_, _) =>
                {
                    for (int i = 0; i < buttons.Length; i++) buttons[i].Style = Style(i == selected ? "PrimaryButton" : "ActionButton");
                    Show(selected);
                };
                buttons[index] = button;
                strip.Children.Add(button);
            }
            panel.Children.Add(strip);
        }
        else
        {
            var picker = Picker(items.Select(item => item.Label), tabs ? "Choose a section" : "Choose an option");
            picker.HorizontalAlignment = HorizontalAlignment.Left;
            picker.MaxWidth = 325;
            picker.SelectionChanged += (_, _) => Show(Math.Max(0, picker.SelectedIndex));
            panel.Children.Add(picker);
        }
        panel.Children.Add(detail);
        Show(0);
        return panel;

        void Show(int selected)
        {
            detail.Text = items[selected].Text;
            detail.Visibility = detail.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private static FrameworkElement Accordion(PresetItem[] items)
    {
        var panel = Stack();
        foreach (PresetItem item in items)
        {
            if (item.Text.Length == 0)
            {
                panel.Children.Add(Label(item.Label, strong: true));
                continue;
            }
            var detail = Label(item.Text, color: "Secondary");
            detail.Margin = new Thickness(16, 6, 5, 5);
            panel.Children.Add(new Expander
            {
                Header = Label(item.Label, strong: true), Content = detail, Foreground = Brush("Ink"),
                Margin = new Thickness(0, 4, 0, 3),
            });
        }
        return Bounded(panel);
    }

    private static FrameworkElement Metrics(PresetItem[] items)
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 7, 0, 1) };
        foreach (PresetItem item in items)
        {
            FrameworkElement block = Item(item, metric: true);
            panel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(7), Background = Brush("Raised"), Child = block,
                MinWidth = 106, MaxWidth = 220, Padding = new Thickness(11, 8, 11, 9), Margin = new Thickness(0, 0, 7, 6),
            });
        }
        return Bounded(panel);
    }

    private static FrameworkElement Sequence(PresetData data)
    {
        var panel = Stack();
        for (int index = 0; index < data.Items.Length; index++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
            var marker = new Border
            {
                CornerRadius = new CornerRadius(10), Padding = new Thickness(6, 2, 6, 2),
                Background = Brush("Raised"), VerticalAlignment = VerticalAlignment.Top,
                Child = Label(data.Preset == "steps" ? (index + 1).ToString(CultureInfo.CurrentCulture) : "●", size: 10),
                Margin = new Thickness(0, 1, 9, 0),
            };
            row.Children.Add(marker);
            row.Children.Add(Item(data.Items[index]));
            panel.Children.Add(row);
        }
        return Bounded(panel);
    }

    private static FrameworkElement Progress(PresetData data)
    {
        var panel = Stack();
        for (int index = 0; index < data.Labels.Length; index++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 3) };
            var value = Label(data.FormatValue(index), strong: true);
            value.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(value, Dock.Right);
            row.Children.Add(value);
            row.Children.Add(Label(data.Labels[index], color: "Secondary"));
            panel.Children.Add(row);
            var bar = new ProgressBar
            {
                Maximum = 100, Value = data.Values[index], Height = 5,
                Background = Brush("Raised"), Foreground = Brush("Accent"), Margin = new Thickness(0, 0, 0, 7),
            };
            AutomationProperties.SetName(bar, data.Labels[index]);
            panel.Children.Add(bar);
        }
        return Bounded(panel);
    }

    private static StackPanel Stack() => new() { Margin = new Thickness(0, 7, 0, 0) };
    private static ScrollViewer Bounded(FrameworkElement content) => new()
    {
        Content = content, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };
    private static FrameworkElement Item(PresetItem item, bool metric = false)
    {
        var stack = new StackPanel();
        stack.Children.Add(Label(item.Label, strong: !metric, color: metric ? "Muted" : "Ink"));
        if (item.Text.Length != 0)
            stack.Children.Add(Label(item.Text, strong: metric, color: metric ? "Ink" : "Secondary", size: metric ? 18 : 12));
        return stack;
    }

    private static ComboBox Picker(IEnumerable<string> items, string label)
    {
        var box = new ComboBox { ItemsSource = items.ToArray(), SelectedIndex = 0, Style = Style("FieldCombo"),
            HorizontalContentAlignment = HorizontalAlignment.Left, MinWidth = 83 };
        AutomationProperties.SetName(box, label);
        return box;
    }

    private static string Number(double value) => value.ToString("G", CultureInfo.InvariantCulture);
    private static TextBlock Label(string text, bool strong = false, string color = "Ink", double size = 12) => new()
    {
        Text = text, Foreground = Brush(color), FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        FontSize = size, TextWrapping = TextWrapping.Wrap,
    };
    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
    private static Style Style(string key) => (Style)Application.Current.FindResource(key);

    private sealed class PresetPlot(PresetData data) : FrameworkElement
    {
        private static readonly Brush[] Colors = [
            ChartColor(0x9BDCCC), ChartColor(0xC4B6F9), ChartColor(0xF3BE81),
            ChartColor(0x88BDF1), ChartColor(0xEC9FB4), ChartColor(0xC2D68D),
            ChartColor(0xF1D87A), ChartColor(0xDF9AE8), ChartColor(0x6FB9C9), ChartColor(0xD3B9A7),
        ];
        private Point[] _marks = [];
        private Point _center;
        private double _radius;
        private int _selected;
        public Action<int>? PointChosen { get; set; }

        public void Select(int index)
        {
            _selected = index;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            if (ActualWidth < 65 || ActualHeight < 50) return;
            if (data.IsCircular) DrawCircular(drawing);
            else DrawSeries(drawing);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            Point point = e.GetPosition(this);
            if (data.IsCircular)
            {
                Vector relative = point - _center;
                if (relative.Length > _radius || data.Preset == "donut" && relative.Length < _radius * .53) return;
                double angle = (Math.Atan2(relative.Y, relative.X) / (Math.PI * 2) + 1.25) % 1;
                double remaining = angle * data.Values.Sum();
                for (int index = 0; index < data.Values.Length; index++)
                {
                    remaining -= data.Values[index];
                    if (remaining >= 0) continue;
                    PointChosen?.Invoke(index);
                    break;
                }
            }
            else if (_marks.Length > 0)
            {
                int index = Enumerable.Range(0, _marks.Length).MinBy(i => (_marks[i] - point).LengthSquared);
                PointChosen?.Invoke(index);
            }
        }

        private void DrawSeries(DrawingContext drawing)
        {
            int count = data.Values.Length;
            bool scatter = data.Preset == "scatter";
            bool bar = data.Preset == "bar";
            double min = Math.Min(0, data.Values.Min()), max = Math.Max(0, data.Values.Max());
            if (max == min) max = min + 1;
            double xmin = scatter ? data.X.Min() : 0;
            double xmax = scatter ? data.X.Max() : count;
            double left = 47, top = 12, width = Math.Max(8, ActualWidth - left - 12), height = ActualHeight - 37;
            double Y(double value) => top + (max - value) / (max - min) * height;
            double X(int i) => left + width * (scatter ? xmax == xmin ? .5 : (data.X[i] - xmin) / (xmax - xmin) : (i + .5) / count);
            var guide = new Pen(Brush("Line"), 1);
            for (int step = 0; step < 5; step++)
            {
                double value = min + (max - min) * step / 4;
                double y = Y(value);
                drawing.DrawLine(guide, new Point(left, y), new Point(left + width, y));
                Caption(drawing, value.ToString("G3", CultureInfo.CurrentCulture), new Point(0, y - 7), left - 4);
            }
            double zero = Y(0);
            drawing.DrawLine(new Pen(Brush("Muted"), 1), new Point(left, zero), new Point(left + width, zero));
            _marks = Enumerable.Range(0, count).Select(index => new Point(X(index), Y(data.Values[index]))).ToArray();
            if (bar)
            {
                double barWidth = Math.Min(42, width / count * .62);
                for (int i = 0; i < count; i++)
                {
                    Point point = _marks[i];
                    drawing.DrawRoundedRectangle(i == _selected ? Colors[0] : Colors[3], null,
                        new Rect(point.X - barWidth / 2, Math.Min(zero, point.Y), barWidth, Math.Max(1, Math.Abs(point.Y - zero))), 2, 2);
                }
            }
            else
            {
                if (data.Preset == "area")
                {
                    var edge = _marks.Append(new Point(_marks[^1].X, zero)).Append(new Point(_marks[0].X, zero)).ToArray();
                    drawing.PushOpacity(.20);
                    drawing.DrawGeometry(Colors[0], null, Shape(edge, closed: true));
                    drawing.Pop();
                }
                if (!scatter) drawing.DrawGeometry(null, new Pen(Colors[0], 2), Shape(_marks, closed: false));
                for (int i = 0; i < count; i++)
                    drawing.DrawEllipse(i == _selected ? Colors[0] : Colors[3], null, _marks[i], i == _selected ? 5 : 3, i == _selected ? 5 : 3);
            }
            int labelSlots = Math.Max(2, (int)(width / 76));
            int stride = Math.Max(1, (int)Math.Ceiling((double)count / labelSlots));
            if (scatter)
            {
                Caption(drawing, xmin.ToString("G4", CultureInfo.CurrentCulture), new Point(left, top + height + 6), width / 2);
                Caption(drawing, xmax.ToString("G4", CultureInfo.CurrentCulture), new Point(left + width - 44, top + height + 6), 43);
            }
            else for (int i = 0; i < count; i += stride)
            {
                double space = width / count * stride;
                double textWidth = Math.Min(space - 4, Math.Min(X(i), ActualWidth - X(i)) * 2 - 4);
                Caption(drawing, data.Labels[i], new Point(X(i) - textWidth / 2, top + height + 6), textWidth, centered: true);
            }
        }

        private void DrawCircular(DrawingContext drawing)
        {
            _radius = Math.Min(ActualWidth, ActualHeight) / 2 - 8;
            _center = new Point(ActualWidth / 2, ActualHeight / 2);
            double total = data.Values.Sum();
            double start = -Math.PI / 2;
            for (int index = 0; index < data.Values.Length; index++)
            {
                double sweep = Math.PI * 2 * data.Values[index] / total;
                if (sweep <= 0) continue;
                Brush fill = Colors[index % Colors.Length];
                var edge = new Pen(Brush(index == _selected ? "Ink" : "Panel"), index == _selected ? 2 : 1);
                if (sweep > Math.PI * 2 - .000001) drawing.DrawEllipse(fill, edge, _center, _radius, _radius);
                else
                {
                    var sector = new StreamGeometry();
                    using (StreamGeometryContext shape = sector.Open())
                    {
                        shape.BeginFigure(_center, isFilled: true, isClosed: true);
                        shape.LineTo(Rim(start), true, false);
                        shape.ArcTo(Rim(start + sweep), new Size(_radius, _radius), 0, sweep > Math.PI, SweepDirection.Clockwise, true, false);
                    }
                    drawing.DrawGeometry(fill, edge, sector);
                }
                start += sweep;
            }
            if (data.Preset == "donut")
            {
                double hole = _radius * .55;
                drawing.DrawEllipse(Brush("Panel"), null, _center, hole, hole);
            }
            Point Rim(double angle) => _center + new Vector(Math.Cos(angle) * _radius, Math.Sin(angle) * _radius);
        }

        private static StreamGeometry Shape(Point[] points, bool closed)
        {
            var shape = new StreamGeometry();
            using (StreamGeometryContext path = shape.Open())
            {
                path.BeginFigure(points[0], closed, closed);
                path.PolyLineTo(points.Skip(1).ToArray(), true, false);
            }
            return shape;
        }

        private static Brush ChartColor(int rgb)
        {
            var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            brush.Freeze();
            return brush;
        }

        private void Caption(DrawingContext drawing, string text, Point position, double width, bool centered = false)
        {
            if (width < 3) return;
            var caption = new FormattedText(text.Replace('\n', ' '), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 10, Brush("Muted"), VisualTreeHelper.GetDpi(this).PixelsPerDip)
                { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis,
                    TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left };
            drawing.DrawText(caption, position);
        }
    }
}
