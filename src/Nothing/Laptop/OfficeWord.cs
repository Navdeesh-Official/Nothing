using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using D = DocumentFormat.OpenXml.Drawing;
using Pic = DocumentFormat.OpenXml.Drawing.Pictures;
using W = DocumentFormat.OpenXml.Wordprocessing;
using WP = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace Nothing;

internal sealed class OfficeWord(ArtifactOutline outline, IReadOnlyDictionary<string, OfficeImage> images, CancellationToken cancellation)
{
    private readonly OfficeTheme _theme = outline.Theme.ForPrint();
    private readonly Dictionary<string, string> _pictureRelationships = new(StringComparer.Ordinal);
    private MainDocumentPart _part = null!;
    private uint _drawingId;
    private bool _hasBullets;
    private int Width => outline.Page.InnerWidth;

    public void Write(Stream destination)
    {
        _pictureRelationships.Clear();
        using var package = WordprocessingDocument.Create(destination, WordprocessingDocumentType.Document);
        package.PackageProperties.Title = outline.Title;
        if (outline.Subtitle.Length > 0) package.PackageProperties.Subject = outline.Subtitle;
        _part = package.AddMainDocumentPart();
        AddStyles();
        FooterPart footer = AddFooter();
        var body = new W.Body();
        _part.Document = new W.Document(body);
        if (outline.Sections[0].Layout != OfficeLayout.Cover)
        {
            body.Append(Paragraph(outline.Title, "NothingTitle"));
            if (outline.Subtitle.Length > 0) body.Append(Paragraph(outline.Subtitle, "NothingSubtitle"));
        }

        for (int index = 0; index < outline.Sections.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            OutlineSection section = outline.Sections[index];
            bool breakPage = index > 0 && (section.PageBreak || section.Layout == OfficeLayout.Cover ||
                outline.Sections[index - 1].Layout == OfficeLayout.Cover);
            OfficeImage[] pictures = section.Images.Where(images.ContainsKey).Select(key => images[key]).ToArray();
            body.Append(Section(section, pictures, breakPage, first: index == 0));
        }

        OfficePage page = outline.Page;
        var size = new W.PageSize { Width = (uint)page.Width, Height = (uint)page.Height };
        if (page.Landscape) size.Orient = W.PageOrientationValues.Landscape;
        body.Append(new W.SectionProperties(
            new W.FooterReference { Id = _part.GetIdOfPart(footer), Type = W.HeaderFooterValues.Default },
            size, new W.PageMargin { Top = page.MarginY, Right = page.MarginX, Bottom = page.MarginY,
                Left = page.MarginX, Header = 460, Footer = 485, Gutter = 0 }));
        _part.Document.Save();
    }

    private IEnumerable<OpenXmlElement> Section(OutlineSection section, OfficeImage[] pictures, bool breakPage, bool first)
    {
        OfficeLayout layout = section.LayoutFor(pictures.Length);
        PresetData? visual = section.EffectiveVisual;
        string[] body = section.Visual is null && visual is not null ? [] : section.Items;
        int usedImages = 0;
        if (layout == OfficeLayout.Cover)
        {
            if (breakPage) yield return Paragraph("", "NothingSmall", pageBreak: true);
            var cover = new List<OpenXmlElement> { Paragraph(first ? outline.Title : section.Heading, "NothingCoverTitle") };
            if (first && outline.Subtitle.Length > 0) cover.Add(Paragraph(outline.Subtitle, "NothingCoverText"));
            if (first && section.Heading.Length > 0 && section.Heading != outline.Title)
                cover.Add(Paragraph(section.Heading, "NothingCoverText"));
            yield return Table([Width], [Row(Cell(Width, _theme.Hero, cover))], roomy: true);
            yield return Paragraph("");
            if (pictures.Length > 0)
            {
                yield return Picture(pictures[0], Width, Math.Min(6200, outline.Page.Height / 3));
                usedImages = 1;
            }
        }
        else if (section.Heading.Length > 0 || breakPage)
            yield return Paragraph(section.Heading, section.Heading.Length > 0 ? "Heading1" : "NothingSmall", pageBreak: breakPage);

        if (layout is OfficeLayout.ImageLeft or OfficeLayout.ImageRight && pictures.Length > usedImages && body.Length > 0)
        {
            int textWidth = Width * 54 / 100;
            int imageWidth = Width - textWidth;
            var textCell = Cell(textWidth, _theme.Surface, body.SelectMany(BodyParagraphs));
            var pictureCell = Cell(imageWidth, _theme.Surface, [Picture(pictures[usedImages], imageWidth - 440, 5100)]);
            usedImages++;
            bool onLeft = layout == OfficeLayout.ImageLeft;
            yield return onLeft ? Table([imageWidth, textWidth], [Row(pictureCell, textCell)], ruled: true)
                : Table([textWidth, imageWidth], [Row(textCell, pictureCell)], ruled: true);
        }
        else if (layout == OfficeLayout.Columns && body.Length > 1)
        {
            int split = (body.Length + 1) / 2;
            int half = Width / 2;
            yield return Table([half, Width - half], [Row(
                Cell(half, _theme.Surface, body.Take(split).SelectMany(BodyParagraphs)),
                Cell(Width - half, _theme.Surface, body.Skip(split).SelectMany(BodyParagraphs)))], ruled: true);
        }
        else if (layout == OfficeLayout.Cards && body.Length > 0)
        {
            int half = Width / 2;
            yield return Table([half, Width - half], body.Chunk(2).Select(pair => Row(
                Cell(half, _theme.Surface, [Paragraph(pair[0], "NothingCard")]),
                Cell(Width - half, pair.Length == 2 ? _theme.Surface : _theme.Paper,
                    [Paragraph(pair.Length == 2 ? pair[1] : "", "NothingCard")]))), ruled: true);
        }
        else if (layout == OfficeLayout.Quote && body.Length > 0)
        {
            yield return Table([Width], [Row(Cell(Width, _theme.Surface,
                new[] { Paragraph(body[0], "NothingQuote") }.Concat(body.Skip(1).Select(item => Paragraph(item, "NothingSmall")))))], roomy: true);
        }
        else
        {
            foreach (W.Paragraph paragraph in body.SelectMany(BodyParagraphs)) yield return paragraph;
        }

        if (visual is not null)
        {
            if (visual.Title.Length > 0) yield return Paragraph(visual.Title, "NothingCaption");
            if (visual.IsChart)
            {
                if (visual.Unit.Length > 0) yield return Paragraph(visual.Unit, "NothingFigureUnit");
                yield return Chart(visual);
            }
            else if (visual.Preset is "table" or "progress") yield return DataTable(visual);
            else yield return Diagram(visual);
        }

        while (usedImages < pictures.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            if (pictures.Length - usedImages == 1)
            {
                yield return Picture(pictures[usedImages++], Width, 6200);
                continue;
            }
            int left = Width / 2, right = Width - left;
            yield return Table([left, right], [Row(
                Cell(left, _theme.Paper, [Picture(pictures[usedImages++], left - 450, 4100)]),
                Cell(right, _theme.Paper, [Picture(pictures[usedImages++], right - 450, 4100)]))]);
        }
        if (visual is not null || pictures.Length > 0 ||
            layout is OfficeLayout.Cards or OfficeLayout.Columns or OfficeLayout.Quote)
            yield return Paragraph("", "NothingSmall");
    }

    private W.Table DataTable(PresetData data)
    {
        string[] columns = data.Preset == "progress" ? ["Item", "Progress"] : data.Columns;
        string[][] rows = data.Preset == "progress" ? data.Labels.Select((label, index) =>
            new[] { label, data.FormatValue(index) }).ToArray() : data.Rows;
        int[] widths = Enumerable.Range(0, columns.Length).Select(index =>
            Width / columns.Length + (index == columns.Length - 1 ? Width % columns.Length : 0)).ToArray();
        var header = new W.TableRow(new W.TableRowProperties(new W.TableHeader()));
        header.Append(columns.Select((label, index) => Cell(widths[index], _theme.Hero, [Paragraph(label, "NothingTableHeader")])));
        return Table(widths, new[] { header }.Concat(rows.Select((cells, row) => Row(cells.Select((text, column) =>
            Cell(widths[column], row % 2 == 0 ? _theme.Surface : _theme.Paper, [Paragraph(text, "NothingCell")])).ToArray()))), ruled: true);
    }

    private W.Table Diagram(PresetData data)
    {
        if (data.Preset == "metrics")
        {
            int columns = Math.Min(3, data.Items.Length);
            int[] widths = Enumerable.Repeat(Width / columns, columns).ToArray();
            return Table(widths, data.Items.Chunk(columns).Select(items => Row(widths.Select((width, index) =>
                index >= items.Length ? Cell(width, _theme.Paper, [Paragraph("")]) : Cell(width, _theme.Surface,
                    [Paragraph(items[index].Text.Length > 0 ? items[index].Text : items[index].Label, "NothingMetric"),
                        Paragraph(items[index].Text.Length > 0 ? items[index].Label : "", "NothingSmall")])).ToArray())), ruled: true);
        }
        int marker = Width / 11;
        bool flowchart = data.Preset == "flowchart";
        return Table([marker, Width - marker], data.Items.Select((item, index) =>
        {
            string number = (index + 1).ToString(CultureInfo.InvariantCulture);
            W.Paragraph[] markers = flowchart && index < data.Items.Length - 1
                ? [Paragraph(number, "NothingFlowMarker"), Paragraph("↓", "NothingFlowArrow")]
                : [Paragraph(number, flowchart ? "NothingFlowMarker" : "NothingTableHeader")];
            var row = Row(Cell(marker, _theme.Hero, markers),
                Cell(Width - marker, index % 2 == 0 ? _theme.Surface : _theme.Paper,
                    item.Text.Length == 0 ? [Paragraph(item.Label, "NothingCard")] :
                    [Paragraph(item.Label, "NothingCard"), Paragraph(item.Text, "NothingCell")]));
            if (flowchart) row.PrependChild(new W.TableRowProperties(new W.CantSplit()));
            return row;
        }), ruled: true);
    }

    private W.Paragraph Picture(OfficeImage image, int width, int height)
    {
        if (!_pictureRelationships.TryGetValue(image.Path, out string? relationship))
        {
            var part = _part.AddImagePart(OfficeDrawing.MimeType(image));
            OfficeDrawing.Embed(part, image);
            relationship = _part.GetIdOfPart(part);
            _pictureRelationships.Add(image.Path, relationship);
        }
        OfficeBox box = new OfficeBox(0, 0, width * 635L, height * 635L).Fit(image);
        long cx = (long)box.Width, cy = (long)box.Height;
        uint id = ++_drawingId;
        var picture = new Pic.Picture(
            new Pic.NonVisualPictureProperties(new Pic.NonVisualDrawingProperties { Id = id, Name = "Illustration " + id },
                new Pic.NonVisualPictureDrawingProperties(new D.PictureLocks { NoChangeAspect = true })),
            new Pic.BlipFill(new D.Blip { Embed = relationship }, new D.Stretch(new D.FillRectangle())),
            new Pic.ShapeProperties(new D.Transform2D(new D.Offset { X = 0, Y = 0 }, new D.Extents { Cx = cx, Cy = cy }),
                OfficeDrawing.Rectangle()));
        return Inline(new D.GraphicData(picture) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" },
            id, cx, cy, "Illustration", image.Description);
    }

    private W.Paragraph Chart(PresetData data)
    {
        var part = _part.AddNewPart<ChartPart>();
        OfficeCharts.Write(part, data, _theme);
        return Inline(new D.GraphicData(new C.ChartReference { Id = _part.GetIdOfPart(part) }) { Uri = OfficeCharts.GraphicUri },
            ++_drawingId, Width * 635L, (data.IsCircular ? 4800 : 4350) * 635L, "Chart", data.Title);
    }

    private static W.Paragraph Inline(D.GraphicData graphic, uint id, long cx, long cy, string name, string description)
    {
        var inline = new WP.Inline(new WP.Extent { Cx = cx, Cy = cy },
            new WP.DocProperties { Id = id, Name = name + " " + id, Description = description },
            new WP.NonVisualGraphicFrameDrawingProperties(new D.GraphicFrameLocks { NoChangeAspect = true }),
            new D.Graphic(graphic))
            { DistanceFromTop = 0, DistanceFromBottom = 0, DistanceFromLeft = 0, DistanceFromRight = 0 };
        return new(new W.ParagraphProperties(new W.ParagraphStyleId { Val = "NothingFigure" },
            new W.Justification { Val = W.JustificationValues.Center }), new W.Run(new W.Drawing(inline)));
    }

    private FooterPart AddFooter()
    {
        var footer = _part.AddNewPart<FooterPart>();
        var paragraph = Paragraph(PresetJson.Clean(outline.Title.Replace('\n', ' '), 80) + "   /   ", "NothingSmall");
        paragraph.Append(new W.SimpleField(new W.Run(new W.Text("1"))) { Instruction = " PAGE " });
        footer.Footer = new W.Footer(paragraph);
        footer.Footer.Save();
        return footer;
    }

    private W.Table Table(int[] widths, IEnumerable<W.TableRow> rows, bool ruled = false, bool roomy = false)
    {
        int inset = roomy ? 520 : 190;
        var props = new W.TableProperties(new W.TableWidth { Type = W.TableWidthUnitValues.Dxa, Width = N(widths.Sum()) });
        if (ruled)
            props.Append(new W.TableBorders(new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Size = 7, Color = _theme.Line },
                new W.InsideVerticalBorder { Val = W.BorderValues.Single, Size = 7, Color = _theme.Line }));
        props.Append(new W.TableLayout { Type = W.TableLayoutValues.Fixed }, new W.TableCellMarginDefault(
            new W.TopMargin { Type = W.TableWidthUnitValues.Dxa, Width = N(inset) },
            new W.TableCellLeftMargin { Type = W.TableWidthValues.Dxa, Width = (short)inset },
            new W.BottomMargin { Type = W.TableWidthUnitValues.Dxa, Width = N(inset) },
            new W.TableCellRightMargin { Type = W.TableWidthValues.Dxa, Width = (short)inset }));
        var table = new W.Table(props, new W.TableGrid(widths.Select(width => new W.GridColumn { Width = N(width) })));
        table.Append(rows);
        return table;
    }

    private static W.TableRow Row(params W.TableCell[] cells) => new(cells);
    private static W.TableCell Cell(int width, string fill, IEnumerable<OpenXmlElement> content)
    {
        var cell = new W.TableCell(new W.TableCellProperties(new W.TableCellWidth
            { Type = W.TableWidthUnitValues.Dxa, Width = N(width) }, new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = fill }));
        cell.Append(content);
        return cell;
    }

    private IEnumerable<W.Paragraph> BodyParagraphs(string content)
    {
        string[] lines = content.Split('\n');
        if (!lines.Any(line => IsBullet(line.TrimStart())))
        {
            yield return Paragraph(content);
            yield break;
        }
        foreach (string original in lines)
        {
            string line = original.Trim();
            if (line.Length == 0) continue;
            if (IsBullet(line))
            {
                EnsureBullets();
                yield return Paragraph(line[2..].TrimStart(), bullet: true);
            }
            else yield return Paragraph(line);
        }

        static bool IsBullet(string line) => line.Length > 2 && line[0] is '-' or '*' or '+' or '•' && line[1] == ' ';
    }

    private void EnsureBullets()
    {
        if (_hasBullets) return;
        _hasBullets = true;
        var part = _part.AddNewPart<NumberingDefinitionsPart>();
        var level = new W.Level(new W.StartNumberingValue { Val = 1 },
            new W.NumberingFormat { Val = W.NumberFormatValues.Bullet }, new W.LevelText { Val = "•" },
            new W.LevelJustification { Val = W.LevelJustificationValues.Left },
            new W.PreviousParagraphProperties(new W.Indentation { Left = "400", Hanging = "220" })) { LevelIndex = 0 };
        part.Numbering = new W.Numbering(new W.AbstractNum(level) { AbstractNumberId = 1 },
            new W.NumberingInstance(new W.AbstractNumId { Val = 1 }) { NumberID = 1 });
        part.Numbering.Save();
    }

    private W.Paragraph Paragraph(string content, string style = "Normal", bool pageBreak = false, bool bullet = false)
    {
        var properties = new W.ParagraphProperties(new W.ParagraphStyleId { Val = style });
        if (style == "Normal" && content.Length is > 0 and <= 420) properties.Append(new W.KeepLines());
        if (pageBreak) properties.Append(new W.PageBreakBefore());
        if (bullet) properties.Append(new W.NumberingProperties(new W.NumberingLevelReference { Val = 0 }, new W.NumberingId { Val = 1 }));
        var paragraph = new W.Paragraph(properties);
        string[] lines = content.Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            if (index > 0) paragraph.Append(new W.Run(new W.Break()));
            string[] parts = lines[index].Split('\t');
            for (int part = 0; part < parts.Length; part++)
            {
                if (part > 0) paragraph.Append(new W.Run(new W.TabChar()));
                foreach (OfficeRun segment in OfficeInline.Read(parts[part]))
                {
                    var run = new W.Run(new W.Text(segment.Text) { Space = SpaceProcessingModeValues.Preserve });
                    if (segment.Bold || segment.Italic || segment.Code || segment.Link is not null)
                    {
                        var format = run.RunProperties = new W.RunProperties();
                        if (segment.Code) format.Append(new W.RunFonts { Ascii = "Consolas", HighAnsi = "Consolas" });
                        if (segment.Bold) format.Append(new W.Bold());
                        if (segment.Italic) format.Append(new W.Italic());
                        if (segment.Link is not null)
                            format.Append(new W.Color { Val = _theme.Accent }, new W.Underline { Val = W.UnderlineValues.Single });
                    }
                    if (segment.Link is { } uri)
                        paragraph.Append(new W.Hyperlink(run) { Id = _part.AddHyperlinkRelationship(uri, true).Id });
                    else paragraph.Append(run);
                }
            }
        }
        return paragraph;
    }

    private void AddStyles()
    {
        var part = _part.AddNewPart<StyleDefinitionsPart>();
        part.Styles = new W.Styles(
            Style("Normal", "Normal", _theme.BodyFont, _theme.Ink, 23, 0, 135),
            Style("NothingTitle", "Document title", _theme.HeadingFont, _theme.Accent, 60, 0, 215, bold: true, keep: true, border: true),
            Style("NothingSubtitle", "Document subtitle", _theme.BodyFont, _theme.Muted, 29, 0, 290, keep: true),
            Style("Heading1", "heading 1", _theme.HeadingFont, _theme.Ink, 36, 280, 125, bold: true, keep: true, heading: true),
            Style("NothingSmall", "Notes", _theme.BodyFont, _theme.Muted, 19, 0, 80),
            Style("NothingCaption", "Figure caption", _theme.BodyFont, _theme.Accent, 23, 90, 80, bold: true, keep: true),
            Style("NothingFigureUnit", "Figure units", _theme.BodyFont, _theme.Muted, 19, 0, 80, keep: true),
            Style("NothingFigure", "Figure", _theme.BodyFont, _theme.Accent, 23, 90, 80, bold: true),
            Style("NothingCard", "Card text", _theme.BodyFont, _theme.Ink, 23, 0, 70, bold: true),
            Style("NothingMetric", "Metric", _theme.HeadingFont, _theme.Accent, 40, 0, 70, bold: true),
            Style("NothingCell", "Table text", _theme.BodyFont, _theme.Ink, 21, 0, 35),
            Style("NothingTableHeader", "Table heading", _theme.BodyFont, _theme.HeroInk, 21, 0, 35, bold: true),
            Style("NothingFlowMarker", "Flowchart step number", _theme.BodyFont, _theme.HeroInk, 21, 0, 0, bold: true, center: true),
            Style("NothingFlowArrow", "Flowchart connector", "Segoe UI Symbol", _theme.HeroInk, 21, 0, 0, center: true),
            Style("NothingQuote", "Quotation", _theme.HeadingFont, _theme.Accent, 39, 70, 180, italic: true),
            Style("NothingCoverTitle", "Cover title", _theme.HeadingFont, _theme.HeroInk, 79, 720, 240, bold: true, keep: true),
            Style("NothingCoverText", "Cover text", _theme.BodyFont, _theme.HeroInk, 30, 0, 180));
        part.Styles.Save();
    }

    private W.Style Style(string id, string name, string font, string color, int size, int before, int after,
        bool bold = false, bool italic = false, bool keep = false, bool heading = false, bool border = false, bool center = false)
    {
        var style = new W.Style(new W.StyleName { Val = name }) { Type = W.StyleValues.Paragraph, StyleId = id };
        if (id == "Normal") style.Default = true;
        else style.Append(new W.BasedOn { Val = "Normal" }, new W.NextParagraphStyle { Val = "Normal" });
        if (heading || id == "Normal") style.Append(new W.PrimaryStyle());
        var p = new W.StyleParagraphProperties();
        if (keep) p.Append(new W.KeepNext(), new W.KeepLines());
        if (border) p.Append(new W.ParagraphBorders(new W.BottomBorder
            { Val = W.BorderValues.Single, Size = 20, Space = 9, Color = _theme.Accent }));
        p.Append(new W.SpacingBetweenLines { Before = N(before), After = N(after), Line = "276", LineRule = W.LineSpacingRuleValues.Auto });
        if (center) p.Append(new W.Justification { Val = W.JustificationValues.Center });
        if (heading) p.Append(new W.OutlineLevel { Val = 0 });
        var r = new W.StyleRunProperties(new W.RunFonts { Ascii = font, HighAnsi = font, ComplexScript = font });
        if (bold) r.Append(new W.Bold());
        if (italic) r.Append(new W.Italic());
        r.Append(new W.Color { Val = color }, new W.FontSize { Val = N(size) }, new W.FontSizeComplexScript { Val = N(size) });
        style.Append(p, r);
        return style;
    }

    private static string N(int number) => number.ToString(CultureInfo.InvariantCulture);
}
