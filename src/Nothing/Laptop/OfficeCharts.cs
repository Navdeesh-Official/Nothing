using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using D = DocumentFormat.OpenXml.Drawing;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace Nothing;

internal static class OfficeCharts
{
    public const string GraphicUri = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private const uint HorizontalAxis = 12001, VerticalAxis = 12002;

    public static void Write(ChartPart part, PresetData data, OfficeTheme theme)
    {
        EmbeddedPackagePart workbook = part.AddEmbeddedPackagePart(EmbeddedPackagePartType.Xlsx);
        using (var content = new MemoryStream())
        {
            Workbook(content, data);
            content.Position = 0;
            workbook.FeedData(content);
        }
        var plot = new C.PlotArea(new C.Layout(), Series(data, theme));
        if (!data.IsCircular)
        {
            if (data.Preset == "scatter") plot.Append(ValueAxis(horizontal: true, theme));
            else plot.Append(new C.CategoryAxis(new C.AxisId { Val = HorizontalAxis },
                Scale(), new C.AxisPosition { Val = C.AxisPositionValues.Bottom },
                new C.TickLabelPosition { Val = C.TickLabelPositionValues.Low }, Text(theme),
                new C.CrossingAxis { Val = VerticalAxis }, new C.Crosses { Val = C.CrossesValues.AutoZero },
                new C.AutoLabeled { Val = true }, new C.LabelAlignment { Val = C.LabelAlignmentValues.Center },
                new C.LabelOffset { Val = 85 }));
            plot.Append(ValueAxis(horizontal: false, theme));
        }
        var chart = new C.Chart(new C.AutoTitleDeleted { Val = true }, plot);
        if (data.IsCircular)
            chart.Append(new C.Legend(new C.LegendPosition { Val = C.LegendPositionValues.Right },
                new C.Overlay { Val = false }, Text(theme)));
        chart.Append(new C.PlotVisibleOnly { Val = true }, new C.DisplayBlanksAs { Val = C.DisplayBlanksAsValues.Gap });
        part.ChartSpace = new C.ChartSpace(new C.EditingLanguage { Val = "en-US" }, chart,
            Shape(theme.Surface, theme.Line), Text(theme),
            new C.ExternalData(new C.AutoUpdate { Val = false }) { Id = part.GetIdOfPart(workbook) });
        part.ChartSpace.Save();
    }

    private static OpenXmlCompositeElement Series(PresetData data, OfficeTheme theme)
    {
        C.Index Index() => new() { Val = 0 };
        C.Order Order() => new() { Val = 0 };
        C.AxisId Axis(uint id) => new() { Val = id };
        C.CategoryAxisData Categories() => new(Labels(data));
        C.Values Values() => new(Numbers(data.Values, data.Preset == "scatter" ? "C" : "B"));
        C.SeriesText Title() => new(new C.StringReference(new C.Formula("Data!$B$1"),
            Strings([data.Unit.Length > 0 ? data.Unit : "Value"])));
        C.Marker Marker() => new(new C.Symbol { Val = C.MarkerStyleValues.Circle },
            new C.Size { Val = 6 }, Shape(theme.Accent, theme.Accent));

        if (data.IsCircular)
        {
            string[] colors = [theme.Accent, "589ABB", "CB785D", "72A17A", "9F88C0", "D29C56",
                "A1B5D5", "D886A6", "73968F", "8C789F", "BD995F", "839BA3"];
            var series = new C.PieChartSeries(Index(), Order(), Title());
            for (int index = 0; index < data.Values.Length; index++)
                series.Append(new C.DataPoint(new C.Index { Val = (uint)index }, Shape(colors[index], theme.Surface)));
            series.Append(Categories(), Values());
            return data.Preset == "donut"
                ? new C.DoughnutChart(new C.VaryColors { Val = true }, series, new C.HoleSize { Val = 56 })
                : new C.PieChart(new C.VaryColors { Val = true }, series);
        }

        return data.Preset switch
        {
            "line" => new C.LineChart(new C.Grouping { Val = C.GroupingValues.Standard },
                new C.LineChartSeries(Index(), Order(), Title(), Shape(null, theme.Accent, 28575), Marker(), Categories(), Values(),
                    new C.Smooth { Val = false }),
                new C.ShowMarker { Val = true }, new C.Smooth { Val = false }, Axis(HorizontalAxis), Axis(VerticalAxis)),
            "area" => new C.AreaChart(new C.Grouping { Val = C.GroupingValues.Standard },
                new C.AreaChartSeries(Index(), Order(), Title(), Shape(theme.AccentLight, theme.Accent), Categories(), Values()),
                Axis(HorizontalAxis), Axis(VerticalAxis)),
            "scatter" => new C.ScatterChart(new C.ScatterStyle { Val = C.ScatterStyleValues.Marker },
                new C.ScatterChartSeries(Index(), Order(), Marker(),
                    new C.XValues(Numbers(data.X, "B")), new C.YValues(Numbers(data.Values, "C"))),
                Axis(HorizontalAxis), Axis(VerticalAxis)),
            _ => new C.BarChart(new C.BarDirection { Val = C.BarDirectionValues.Column }, new C.BarGrouping { Val = C.BarGroupingValues.Clustered },
                new C.BarChartSeries(Index(), Order(), Title(), Shape(theme.Accent, theme.Accent), new C.InvertIfNegative { Val = false },
                    Categories(), Values()),
                new C.GapWidth { Val = 65 }, Axis(HorizontalAxis), Axis(VerticalAxis)),
        };
    }

    private static C.ValueAxis ValueAxis(bool horizontal, OfficeTheme theme)
    {
        var axis = new C.ValueAxis(new C.AxisId { Val = horizontal ? HorizontalAxis : VerticalAxis }, Scale(),
            new C.AxisPosition { Val = horizontal ? C.AxisPositionValues.Bottom : C.AxisPositionValues.Left });
        if (!horizontal) axis.Append(new C.MajorGridlines(Shape(null, theme.Line)));
        axis.Append(new C.NumberingFormat { FormatCode = "General", SourceLinked = false },
            new C.TickLabelPosition { Val = C.TickLabelPositionValues.Low }, Shape(null, theme.Line), Text(theme),
            new C.CrossingAxis { Val = horizontal ? VerticalAxis : HorizontalAxis },
            new C.Crosses { Val = C.CrossesValues.AutoZero }, new C.CrossBetween { Val = C.CrossBetweenValues.Between });
        return axis;
    }

    private static C.Scaling Scale() => new(new C.Orientation { Val = C.OrientationValues.MinMax });
    private static C.TextProperties Text(OfficeTheme theme) => new(new D.BodyProperties(), new D.ListStyle(),
        new D.Paragraph(new D.ParagraphProperties(new D.DefaultRunProperties(OfficeDrawing.Fill(theme.Ink),
            new D.LatinFont { Typeface = theme.BodyFont }) { FontSize = 1000 }), new D.EndParagraphRunProperties()));

    private static C.ChartShapeProperties Shape(string? fill, string? outline, int width = 11430) => new(
        fill is null ? new D.NoFill() : OfficeDrawing.Fill(fill),
        new D.Outline(outline is null ? new D.NoFill() : OfficeDrawing.Fill(outline)) { Width = width });

    private static C.StringReference Labels(PresetData data) =>
        new(new C.Formula($"Data!$A$2:$A${data.Labels.Length + 1}"), Strings(data.Labels));

    private static C.StringCache Strings(string[] values)
    {
        var cache = new C.StringCache(new C.PointCount { Val = (uint)values.Length });
        for (int index = 0; index < values.Length; index++)
            cache.Append(new C.StringPoint(new C.NumericValue(values[index])) { Index = (uint)index });
        return cache;
    }

    private static C.NumberReference Numbers(double[] values, string column)
    {
        var cache = new C.NumberingCache(new C.FormatCode("General"), new C.PointCount { Val = (uint)values.Length });
        for (int index = 0; index < values.Length; index++)
            cache.Append(new C.NumericPoint(new C.NumericValue(Number(values[index]))) { Index = (uint)index });
        return new(new C.Formula($"Data!${column}$2:${column}${values.Length + 1}"), cache);
    }

    private static void Workbook(Stream stream, PresetData data)
    {
        using var spreadsheet = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook);
        var part = spreadsheet.AddWorkbookPart();
        var sheet = part.AddNewPart<WorksheetPart>();
        part.Workbook = new S.Workbook(new S.Sheets(new S.Sheet { Name = "Data", SheetId = 1, Id = part.GetIdOfPart(sheet) }));
        bool scatter = data.Preset == "scatter";
        string unit = data.Unit.Length == 0 ? "Value" : data.Unit;
        var rows = new S.SheetData();
        var header = new S.Row { RowIndex = 1 };
        header.Append(Inline("A1", "Label"), Inline("B1", scatter ? "X" : unit));
        if (scatter) header.Append(Inline("C1", unit));
        rows.Append(header);
        for (int index = 0; index < data.Values.Length; index++)
        {
            int row = index + 2;
            var entry = new S.Row { RowIndex = (uint)row };
            entry.Append(Inline($"A{row}", data.Labels[index]));
            if (scatter) entry.Append(Numeric($"B{row}", data.X[index]));
            entry.Append(Numeric($"{(scatter ? "C" : "B")}{row}", data.Values[index]));
            rows.Append(entry);
        }
        sheet.Worksheet = new S.Worksheet(rows);
        sheet.Worksheet.Save();
        part.Workbook.Save();
    }

    private static S.Cell Inline(string address, string value) => new(new S.InlineString(new S.Text(value)))
        { CellReference = address, DataType = S.CellValues.InlineString };
    private static S.Cell Numeric(string address, double value) =>
        new(new S.CellValue(Number(value))) { CellReference = address, DataType = S.CellValues.Number };
    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
