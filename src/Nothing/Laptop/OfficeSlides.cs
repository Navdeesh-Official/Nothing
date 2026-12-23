using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using D = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace Nothing;

internal sealed class OfficeSlides(ArtifactOutline outline, IReadOnlyDictionary<string, OfficeImage> images, CancellationToken cancellation)
{
    private const int Width = 1280, Height = 720;
    private readonly OfficeTheme _theme = outline.Theme;

    public void Write(Stream destination)
    {
        using (Stream template = typeof(OfficeSlides).Assembly.GetManifestResourceStream("Nothing.BlankDeck.pptx")
                ?? throw new InvalidDataException("The PowerPoint template is missing."))
            template.CopyTo(destination);
        destination.Position = 0;
        using var package = PresentationDocument.Open(destination, isEditable: true);
        package.PackageProperties.Title = outline.Title;
        if (outline.Subtitle.Length > 0) package.PackageProperties.Subject = outline.Subtitle;
        var presentation = package.PresentationPart ?? throw new InvalidDataException("Invalid PowerPoint template.");
        var deck = presentation.Presentation ?? throw new InvalidDataException("Missing PowerPoint presentation.");
        SlideLayoutPart layout = presentation.SlideMasterParts.Single().SlideLayoutParts
            .Single(part => part.SlideLayout?.Type?.Value == P.SlideLayoutValues.Blank);
        var ids = new P.SlideIdList();
        deck.SlideIdList = ids;
        deck.SlideSize = new P.SlideSize { Cx = (int)Emu(Width), Cy = (int)Emu(Height) };
        Page[] pages = Plan().ToArray();
        var media = new Dictionary<string, ImagePart>(StringComparer.Ordinal);
        for (int index = 0; index < pages.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            Page page = pages[index];
            var part = presentation.AddNewPart<SlidePart>();
            part.AddPart(layout);
            var sheet = new Sheet(part, _theme, media);
            if (page.Layout == OfficeLayout.Cover) Cover(sheet, page, index == 0);
            else
            {
                Header(sheet, page.Heading);
                if (page.Visual is { } visual) Visual(sheet, page, visual);
                else if (page.Pictures.Length > 0) Illustrated(sheet, page);
                else Text(sheet, page);
            }
            bool hero = page.Layout == OfficeLayout.Cover;
            string muted = hero ? _theme.AccentLight : _theme.Muted;
            sheet.Block("Footer rule", new(64, 652, 1152, 1), hero ? _theme.AccentLight : _theme.Line);
            sheet.Text("Slide number", new(1128, 668, 88, 26), [$"{index + 1} / {pages.Length}"], 11, muted, align: D.TextAlignmentTypeValues.Right);
            sheet.Save(hero ? _theme.Hero : _theme.Paper);
            ids.Append(new P.SlideId { Id = (uint)(256 + index), RelationshipId = presentation.GetIdOfPart(part) });
        }
        deck.Save();
    }

    private IEnumerable<Page> Plan()
    {
        foreach (OutlineSection section in outline.Sections)
        {
            cancellation.ThrowIfCancellationRequested();
            var pictures = new Queue<OfficeImage>(section.Images.Where(images.ContainsKey).Select(key => images[key]));
            string heading = section.Heading.Length > 0 ? section.Heading : outline.Title;
            OfficeLayout layout = section.LayoutFor(pictures.Count);
            var queue = new LinkedList<string>(section.Visual is null && section.EffectiveVisual is not null ? [] : section.Items);
            PresetData? visual = section.EffectiveVisual;
            var pages = new List<Page>();
            if (layout == OfficeLayout.Cover)
                pages.Add(new(heading, layout, [], null, pictures.TryDequeue(out OfficeImage? cover) ? [cover] : []));
            if (visual is not null)
            {
                OfficeLayout visualLayout = visual.Preset switch
                {
                    "steps" or "flowchart" => OfficeLayout.Process,
                    "timeline" => OfficeLayout.Timeline,
                    "metrics" => OfficeLayout.Cards,
                    _ => OfficeLayout.Data,
                };
                int offset = 0;
                foreach (PresetData group in VisualPages(visual))
                {
                    OfficeImage[] pair = visual.IsChart && layout != OfficeLayout.Cover &&
                        pictures.TryDequeue(out OfficeImage? support) ? [support] : [];
                    pages.Add(new(heading, visualLayout, [], group, pair, offset));
                    offset += group.Items.Length;
                }
            }
            while (pictures.Count > 0)
            {
                OfficeLayout imageLayout = layout is OfficeLayout.ImageLeft or OfficeLayout.ImageRight ? layout :
                    pictures.Count == 1 ? OfficeLayout.ImageRight : OfficeLayout.Gallery;
                int capacity = imageLayout == OfficeLayout.Gallery ? 4 : 1;
                var gallery = new List<OfficeImage>();
                while (gallery.Count < capacity && pictures.TryDequeue(out OfficeImage? next)) gallery.Add(next);
                pages.Add(new(heading, imageLayout, [], null, gallery.ToArray()));
            }
            if (pages.Count == 0)
                pages.Add(new(heading, TextLayout(layout), [], null, []));
            foreach (Page page in pages)
                yield return page with { Body = Take(queue, Capacity(page)) };
            while (queue.Count > 0)
            {
                var page = new Page(heading, TextLayout(layout), [], null, []);
                yield return page with { Body = Take(queue, Capacity(page)) };
            }
        }
    }

    private static OfficeLayout TextLayout(OfficeLayout layout) =>
        layout is OfficeLayout.Columns or OfficeLayout.Cards or OfficeLayout.Quote ? layout : OfficeLayout.Standard;

    private static (int Characters, int Lines, int Items) Capacity(Page page)
    {
        if (page.Visual is not null) return (96, 2, 2);
        return page.Layout switch
        {
            OfficeLayout.Cover => (page.Pictures.Length > 0 ? 48 : 76, 6, 4),
            OfficeLayout.Columns => (45, 13, 8),
            OfficeLayout.Cards => (43, 12, 4),
            OfficeLayout.Quote => (72, 9, 4),
            OfficeLayout.ImageLeft or OfficeLayout.ImageRight => (54, 15, 8),
            OfficeLayout.Gallery => (93, 2, 2),
            _ => (83, 13, 8),
        };
    }

    private static string[] Take(LinkedList<string> queue, (int Characters, int Lines, int Items) space)
    {
        var result = new List<string>();
        int budget = space.Lines;
        while (queue.First is { } node && result.Count < space.Items && budget > 0)
        {
            string[] wrapped = Wrap(node.Value, space.Characters);
            int itemBudget = space.Items == 4 && space.Characters == 43 ? 4 : budget;
            int count = Math.Min(Math.Min(itemBudget, budget), wrapped.Length);
            if (count < wrapped.Length && result.Count > 0 && budget < 3) break;
            result.Add(string.Join("\n", wrapped.Take(count)));
            if (count == wrapped.Length) queue.RemoveFirst();
            else node.Value = string.Join("\n", wrapped.Skip(count));
            budget -= count + 1;
        }
        return result.ToArray();
    }

    private static IEnumerable<PresetData> VisualPages(PresetData data)
    {
        if (data.IsChart) { yield return data; yield break; }
        if (data.Preset is "table" or "progress")
        {
            string[] columns = data.Preset == "progress" ? ["Item", "Progress"] : data.Columns;
            string[][] rows = data.Preset == "progress" ? data.Labels.Select((label, index) =>
                new[] { label, data.FormatValue(index) }).ToArray() : data.Rows;
            int characters = Math.Max(12, 132 / columns.Length);
            var current = new List<string[]>();
            int budget = 0;
            foreach (string[] cells in rows)
            {
                string[][] wrapped = cells.Select(cell => Wrap(cell, characters)).ToArray();
                int longest = wrapped.Max(cell => cell.Length);
                for (int offset = 0; offset < longest; offset += 6)
                {
                    int cost = Math.Max(2, Math.Min(6, longest - offset) + 1);
                    if (current.Count > 0 && budget + cost > 13)
                    {
                        yield return data with { Preset = "table", Columns = columns, Rows = current.ToArray() };
                        current.Clear();
                        budget = 0;
                    }
                    current.Add(wrapped.Select(cell => string.Join("\n", cell.Skip(offset).Take(6))).ToArray());
                    budget += cost;
                }
            }
            if (current.Count > 0) yield return data with { Preset = "table", Columns = columns, Rows = current.ToArray() };
            yield break;
        }
        var entries = data.Items.SelectMany(item =>
        {
            int characters = data.Preset switch { "timeline" => 83, "steps" or "flowchart" => 32, _ => 40 };
            string[][] chunks = Wrap(item.Text, characters).Chunk(5).ToArray();
            return chunks.Select(chunk => new PresetItem(item.Label, string.Join("\n", chunk)));
        });
        int groupSize = data.Preset switch { "metrics" => 6, "steps" or "flowchart" => 4, _ => 3 };
        foreach (PresetItem[] group in entries.Chunk(groupSize)) yield return data with { Items = group };
    }

    private void Header(Sheet sheet, string heading)
    {
        sheet.Block("Top rule", new(64, 52, 56, 5), _theme.Accent);
        int size = heading.Length > 130 ? 29 : heading.Length > 75 ? 37 : 46;
        sheet.Text("Slide title", new(64, 67, 1150, 105), [heading], size, _theme.Ink, heading: true);
    }

    private void Cover(Sheet sheet, Page page, bool first)
    {
        bool hasImage = page.Pictures.Length == 1;
        double span = hasImage ? 633 : 1080;
        sheet.Block("Cover rule", new(64, 125, 65, 6), _theme.AccentLight);
        string title = first ? outline.Title : page.Heading;
        int size = title.Length > 120 ? hasImage ? 42 : 49 : hasImage ? 57 : 68;
        sheet.Text("Cover title", new(64, 151, span, 208), [title], size, _theme.HeroInk, heading: true);
        var description = new List<string>();
        if (first && outline.Subtitle.Length > 0) description.Add(outline.Subtitle);
        if (first && page.Heading != title) description.Add(page.Heading);
        description.AddRange(page.Body);
        if (description.Count > 0)
            sheet.Text("Cover subtitle", new(66, 386, span, 236), description, 22, _theme.HeroInk, gap: 8);
        if (hasImage) sheet.Picture(page.Pictures[0], new(724, 75, 486, 541));
    }

    private void Text(Sheet sheet, Page page)
    {
        string[] body = page.Body;
        if (body.Length == 0) return;
        if (page.Layout == OfficeLayout.Cards)
        {
            for (int index = 0; index < body.Length; index++)
            {
                var box = new OfficeBox(64 + index % 2 * 586, 181 + index / 2 * 216, 566, 196);
                sheet.Block("Card", box, _theme.Surface);
                sheet.Block("Card accent", new(box.X, box.Y, 5, box.Height), _theme.Accent);
                sheet.Text("Card text", box.Inset(26, 24), [body[index]], 25, _theme.Ink);
            }
        }
        else if (page.Layout == OfficeLayout.Columns && body.Length > 1)
        {
            int split = Enumerable.Range(1, body.Length - 1).MinBy(index =>
                Math.Abs(LineWeight(body.Take(index)) - LineWeight(body.Skip(index))));
            DrawColumn(new(64, 181, 566, 452), body.Take(split));
            DrawColumn(new(650, 181, 566, 452), body.Skip(split));
        }
        else if (page.Layout == OfficeLayout.Quote)
        {
            sheet.Block("Quote panel", new(64, 181, 1152, 440), _theme.Surface);
            sheet.Block("Quote rule", new(64, 181, 7, 440), _theme.Accent);
            if (body.Length > 1)
            {
                sheet.Text("Quotation", new(105, 218, 1050, 261), [body[0]], 37, _theme.Accent, heading: true, italic: true);
                sheet.Text("Attribution", new(107, 499, 1040, 100), body.Skip(1), 19, _theme.Muted, gap: 5);
            }
            else sheet.Text("Quotation", new(105, 218, 1050, 357), body, 39, _theme.Accent, heading: true, italic: true);
        }
        else
        {
            sheet.Block("Body rule", new(64, 182, 4, 435), _theme.Line);
            sheet.Text("Body", new(86, 184, 1112, 437), body, 25, _theme.Ink, gap: 13, bullets: body.Length > 1);
        }
        return;

        void DrawColumn(OfficeBox box, IEnumerable<string> values)
        {
            sheet.Block("Column", box, _theme.Surface);
            sheet.Text("Column text", box.Inset(24, 20), values, 22, _theme.Ink, gap: 11);
        }
    }

    private void Illustrated(Sheet sheet, Page page)
    {
        if (page.Layout != OfficeLayout.Gallery && page.Body.Length > 0)
        {
            bool left = page.Layout == OfficeLayout.ImageLeft;
            var picture = new OfficeBox(left ? 64 : 781, 182, 435, 453);
            var text = new OfficeBox(left ? 519 : 64, 182, 697, 453);
            sheet.Block("Text panel", text, _theme.Surface);
            sheet.Text("Image notes", text.Inset(23, 23), page.Body, 22, _theme.Ink, gap: 8);
            sheet.Picture(page.Pictures[0], picture);
            return;
        }

        int columns = page.Pictures.Length > 1 ? 2 : 1;
        int rows = (page.Pictures.Length + columns - 1) / columns;
        double width = (1152 - (columns - 1) * 16) / columns, height = ((page.Body.Length > 0 ? 377 : 451) - (rows - 1) * 16) / rows;
        for (int index = 0; index < page.Pictures.Length; index++)
        {
            double x = 64 + (width + 16) * (index % columns);
            if (index % columns == 0 && index == page.Pictures.Length - 1 && page.Pictures.Length > 1) x += width / 2;
            sheet.Picture(page.Pictures[index], new(x, 182 + (height + 16) * (index / columns), width, height));
        }
        if (page.Body.Length > 0) sheet.Text("Gallery notes", new(64, 576, 1152, 60), page.Body, 17, _theme.Muted, gap: 3);
    }

    private void Visual(Sheet sheet, Page page, PresetData data)
    {
        double top = data.Title.Length > 0 || data.Unit.Length > 0 ? 213 : 179;
        double bottom = page.Body.Length > 0 ? 560 : 632;
        if (top > 179)
        {
            string caption = data.Title + (data.Title.Length > 0 && data.Unit.Length > 0 ? "   ·   " : "") + data.Unit;
            sheet.Text("Visual title", new(64, 174, 1152, 33), [caption], 16, _theme.Muted, bold: true);
        }
        var region = new OfficeBox(64, top, 1152, bottom - top);
        if (data.IsChart)
        {
            if (page.Pictures.Length > 0)
            {
                sheet.Chart(data, new(region.X, region.Y, 702, region.Height));
                sheet.Picture(page.Pictures[0], new(787, region.Y, 429, region.Height));
            }
            else sheet.Chart(data, region);
        }
        else if (data.Preset == "table") sheet.Table(data, region);
        else if (data.Preset == "timeline")
        {
            double height = (region.Height - 9 * (data.Items.Length - 1)) / data.Items.Length;
            sheet.Block("Timeline rule", new(region.X + 24, region.Y + 26, 2, region.Height - 52), _theme.Line);
            for (int index = 0; index < data.Items.Length; index++)
            {
                PresetItem item = data.Items[index];
                double y = region.Y + index * (height + 9);
                sheet.Block("Timeline marker", new(region.X + 17, y + 23, 16, 16), _theme.Accent);
                sheet.Block("Timeline entry", new(region.X + 52, y, region.Width - 52, height), _theme.Surface);
                sheet.Text("Milestone", new(region.X + 69, y + 10, 1060, 32), [item.Label], 19, _theme.Accent, bold: true);
                if (item.Text.Length > 0)
                    sheet.Text("Milestone detail", new(region.X + 69, y + 43, 1060, height - 51), [item.Text], 15, _theme.Ink);
            }
        }
        else
        {
            bool metrics = data.Preset == "metrics";
            int columns = Math.Min(metrics ? 3 : 4, data.Items.Length);
            int rows = (data.Items.Length + columns - 1) / columns;
            double width = (region.Width - 18 * (columns - 1)) / columns;
            double height = (region.Height - 16 * (rows - 1)) / rows;
            for (int index = 0; index < data.Items.Length; index++)
            {
                PresetItem item = data.Items[index];
                double x = region.X + index % columns * (width + 18), y = region.Y + index / columns * (height + 16);
                var cell = new OfficeBox(x, y, width, height);
                sheet.Block(metrics ? "Metric card" : "Process step", cell, _theme.Surface);
                sheet.Block("Accent rule", new(x, y, width, 4), _theme.Accent);
                if (metrics)
                {
                    sheet.Text("Metric label", new(x + 20, y + 19, width - 40, 49), [item.Label], 17, _theme.Muted, bold: true);
                    sheet.Text("Metric value", new(x + 20, y + 74, width - 40, height - 88), [item.Text],
                        item.Text.Length > 38 ? 17 : 34, _theme.Ink, heading: true);
                }
                else
                {
                    if (index > 0) sheet.Block("Process connector", new(x - 15, y + height / 2 - 8, 12, 16), _theme.Accent,
                        D.ShapeTypeValues.Chevron);
                    sheet.Text("Step number", new(x + 22, y + 20, width - 44, 49),
                        [(page.Offset + index + 1).ToString(CultureInfo.InvariantCulture)], 29, _theme.Accent, heading: true);
                    sheet.Text("Step label", new(x + 22, y + 77, width - 44, 75), [item.Label], 23, _theme.Ink, bold: true);
                    sheet.Text("Step detail", new(x + 22, y + 167, width - 44, height - 180), [item.Text], columns == 4 ? 16 : 18, _theme.Muted);
                }
            }
        }
        if (page.Body.Length > 0) sheet.Text("Visual notes", new(64, 575, 1152, 65), page.Body, 17, _theme.Muted, gap: 3);
    }

    private static int LineWeight(IEnumerable<string> lines) => lines.Sum(value => 2 + value.Count(character => character == '\n'));
    private static long Emu(double value) => (long)Math.Round(value * 9525);
    private static string[] Wrap(string text, int limit)
    {
        var result = new List<string>();
        foreach (string line in text.Replace('\t', ' ').Split('\n'))
        {
            string remaining = line.Trim();
            while (remaining.Length > limit)
            {
                int cut = remaining.LastIndexOf(' ', limit);
                if (cut < limit / 3) cut = char.IsHighSurrogate(remaining[limit - 1]) ? limit - 1 : limit;
                result.Add(remaining[..cut].TrimEnd());
                remaining = remaining[cut..].TrimStart();
            }
            result.Add(remaining);
        }
        return result.ToArray();
    }

    private sealed record Page(string Heading, OfficeLayout Layout, string[] Body, PresetData? Visual, OfficeImage[] Pictures, int Offset = 0);

    private sealed class Sheet(SlidePart part, OfficeTheme theme, Dictionary<string, ImagePart> media)
    {
        private uint _id = 1;
        private readonly P.ShapeTree _shapes = new(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1U, Name = "Slide" },
                new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties(new D.TransformGroup()));

        public void Save(string background)
        {
            part.Slide = new P.Slide(new P.CommonSlideData(
                new P.Background(new P.BackgroundProperties(OfficeDrawing.Fill(background))), _shapes),
                new P.ColorMapOverride(new D.MasterColorMapping()));
            part.Slide.Save();
        }

        public void Block(string name, OfficeBox box, string fill, D.ShapeTypeValues? geometry = null) =>
            _shapes.Append(Shape(name, box, fill, geometry: geometry));

        public void Text(string name, OfficeBox box, IEnumerable<string> lines, int size, string color,
            bool heading = false, bool bold = false, bool italic = false, int gap = 0, bool bullets = false,
            D.TextAlignmentTypeValues? align = null)
        {
            var shape = Shape(name, box, null, text: true);
            var body = new P.TextBody(BodyProperties(), new D.ListStyle());
            foreach (string line in lines) body.Append(Paragraph(line, size, color, heading, bold || heading, italic, gap, bullets, align));
            if (!body.Elements<D.Paragraph>().Any()) body.Append(new D.Paragraph());
            shape.Append(body);
            _shapes.Append(shape);
        }

        public void Picture(OfficeImage image, OfficeBox frame)
        {
            Block("Image background", frame, theme.Surface);
            OfficeBox box = frame.Inset(8, 8).Fit(image);
            if (media.TryGetValue(image.Path, out ImagePart? embedded))
                embedded = part.AddPart(embedded);
            else
            {
                embedded = part.AddImagePart(OfficeDrawing.MimeType(image));
                OfficeDrawing.Embed(embedded, image);
                media.Add(image.Path, embedded);
            }
            _shapes.Append(new P.Picture(
                new P.NonVisualPictureProperties(
                    new P.NonVisualDrawingProperties { Id = ++_id, Name = "Illustration", Description = image.Description },
                    new P.NonVisualPictureDrawingProperties(new D.PictureLocks { NoChangeAspect = true }),
                    new P.ApplicationNonVisualDrawingProperties()),
                new P.BlipFill(new D.Blip { Embed = part.GetIdOfPart(embedded) }, new D.Stretch(new D.FillRectangle())),
                new P.ShapeProperties(Transform(box), OfficeDrawing.Rectangle())));
        }

        public void Chart(PresetData data, OfficeBox box)
        {
            ChartPart chart = part.AddNewPart<ChartPart>();
            OfficeCharts.Write(chart, data, theme);
            Graphic("Chart", box, new D.GraphicData(new C.ChartReference { Id = part.GetIdOfPart(chart) })
                { Uri = OfficeCharts.GraphicUri }, data.Title);
        }

        public void Table(PresetData data, OfficeBox box)
        {
            double column = box.Width / data.Columns.Length;
            var table = new D.Table(new D.TableProperties { FirstRow = true },
                new D.TableGrid(data.Columns.Select(_ => new D.GridColumn { Width = Emu(column) })));
            double[] weights = data.Rows.Select(row => (double)Math.Max(2, row.Max(text => 1 + text.Count(c => c == '\n')) + 1)).ToArray();
            double header = data.Columns.Length > 4 ? 54 : 48;
            double available = Math.Min(box.Height - header, weights.Sum() * 25);
            table.Append(TableRow(data.Columns, header, theme.Hero, theme.HeroInk, bold: true, 16));
            for (int index = 0; index < data.Rows.Length; index++)
                table.Append(TableRow(data.Rows[index], available * weights[index] / weights.Sum(),
                    index % 2 == 0 ? theme.Surface : theme.Paper, theme.Ink, bold: false, 14));
            Graphic("Data table", box with { Height = header + available },
                new D.GraphicData(table) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/table" }, data.Title);
        }

        private D.TableRow TableRow(string[] cells, double height, string background, string ink, bool bold, int size)
        {
            var row = new D.TableRow { Height = Emu(height) };
            row.Append(cells.Select(text => new D.TableCell(
                new D.TextBody(BodyProperties(), new D.ListStyle(), Paragraph(text, size, ink, false, bold, false, 0, false, null)),
                new D.TableCellProperties(OfficeDrawing.Fill(background))
                {
                    LeftMargin = (int)Emu(11), RightMargin = (int)Emu(11), TopMargin = (int)Emu(6), BottomMargin = (int)Emu(6),
                    Anchor = D.TextAnchoringTypeValues.Center,
                })));
            return row;
        }

        private void Graphic(string name, OfficeBox box, D.GraphicData data, string description) =>
            _shapes.Append(new P.GraphicFrame(
                new P.NonVisualGraphicFrameProperties(
                    new P.NonVisualDrawingProperties { Id = ++_id, Name = name, Description = description },
                    new P.NonVisualGraphicFrameDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                new P.Transform(Offset(box), Extents(box)), new D.Graphic(data)));

        private P.Shape Shape(string name, OfficeBox box, string? fill, bool text = false, D.ShapeTypeValues? geometry = null) => new(
            new P.NonVisualShapeProperties(new P.NonVisualDrawingProperties { Id = ++_id, Name = name },
                new P.NonVisualShapeDrawingProperties { TextBox = text }, new P.ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(Transform(box), new D.PresetGeometry(new D.AdjustValueList()) { Preset = geometry ?? D.ShapeTypeValues.Rectangle },
                fill is null ? new D.NoFill() : OfficeDrawing.Fill(fill), new D.Outline(new D.NoFill())));

        private D.Paragraph Paragraph(string text, int size, string color, bool heading, bool bold, bool italic, int gap,
            bool bullets, D.TextAlignmentTypeValues? align)
        {
            var settings = new D.ParagraphProperties(new D.LineSpacing(new D.SpacingPercent { Val = 108000 }),
                new D.SpaceAfter(new D.SpacingPoints { Val = gap * 100 }));
            if (align is { } alignment) settings.Alignment = alignment;
            if (bullets)
            {
                settings.LeftMargin = (int)Emu(23);
                settings.Indent = (int)Emu(-20);
                settings.Append(new D.CharacterBullet { Char = "•" });
            }
            var paragraph = new D.Paragraph(settings);
            string[] lines = text.Split('\n');
            for (int index = 0; index < lines.Length; index++)
            {
                if (index > 0) paragraph.Append(new D.Break());
                foreach (OfficeRun segment in OfficeInline.Read(lines[index]))
                {
                    string face = segment.Code ? "Consolas" : heading ? theme.HeadingFont : theme.BodyFont;
                    var props = new D.RunProperties(OfficeDrawing.Fill(color), new D.LatinFont { Typeface = face })
                        { FontSize = size * 100, Bold = bold || segment.Bold, Italic = italic || segment.Italic };
                    if (segment.Link is { } uri)
                    {
                        props.Underline = D.TextUnderlineValues.Single;
                        props.Append(new D.HyperlinkOnClick { Id = part.AddHyperlinkRelationship(uri, true).Id });
                    }
                    paragraph.Append(new D.Run(props, new D.Text(segment.Text)));
                }
            }
            return paragraph;
        }

        private static D.BodyProperties BodyProperties() => new(new D.NormalAutoFit())
        {
            Wrap = D.TextWrappingValues.Square, LeftInset = 0, RightInset = 0, TopInset = 0, BottomInset = 0,
        };
        private static D.Offset Offset(OfficeBox box) => new() { X = Emu(box.X), Y = Emu(box.Y) };
        private static D.Extents Extents(OfficeBox box) => new() { Cx = Emu(box.Width), Cy = Emu(box.Height) };
        private static D.Transform2D Transform(OfficeBox box) => new(Offset(box), Extents(box));
    }
}
