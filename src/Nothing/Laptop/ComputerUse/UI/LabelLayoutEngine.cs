using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Nothing.ComputerUse;

/// <summary>
/// Deterministic C# spatial auto-placement, overlap avoidance, non-crossing Bezier callout layout,
/// named-color mapping, and fast local DXGI luminance auto-contrast engine.
/// Keeps 2B models completely free of pixel math and hex contrast calculations!
/// </summary>
internal static class LabelLayoutEngine
{
    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface UiRegular = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static readonly Dictionary<string, string> NamedColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = "#FF453A",
        ["crimson"] = "#FF3B30",
        ["coral"] = "#FF6961",
        ["green"] = "#34C759",
        ["emerald"] = "#30D158",
        ["mint"] = "#63E6BE",
        ["lime"] = "#A3E635",
        ["blue"] = "#3B9EFF",
        ["sky"] = "#60A5FA",
        ["indigo"] = "#6366F1",
        ["navy"] = "#1E3A8A",
        ["cyan"] = "#40C8E0",
        ["teal"] = "#32ADE6",
        ["yellow"] = "#FFD60A",
        ["gold"] = "#FACC15",
        ["amber"] = "#FFC857",
        ["orange"] = "#FF9F0A",
        ["purple"] = "#BF5AF2",
        ["violet"] = "#AF52DE",
        ["magenta"] = "#E879F9",
        ["pink"] = "#FF375F",
        ["rose"] = "#FB7185",
        ["white"] = "#F5F5F7",
        ["silver"] = "#D1D5DB",
        ["gray"] = "#A0A0AA",
        ["grey"] = "#A0A0AA",
        ["slate"] = "#64748B",
        ["charcoal"] = "#26262C",
        ["black"] = "#111114",
        ["dark"] = "#111114",
    };

    public static IReadOnlyCollection<string> ColorNames => NamedColors.Keys;

    public static double? ComputeDefaultTtlSeconds(
        string text,
        LabelStyle style,
        string kind,
        bool isStreaming,
        bool waitForReply,
        bool pinned)
    {
        if (pinned || waitForReply) return null;
        if (kind is "checklist" or "scoreboard" or "timer" or "clock" or "confirm") return null;
        if (kind == "callout") return 8.0;
        if (isStreaming) return null;
        int len = text?.Length ?? 0;
        int words = string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        // Average human reading speed (~200 WPM = 0.30 s/word) + 2.8 s glance buffer, never cutting off long paragraphs!
        double effWords = Math.Max(words, len / 5.5);
        return Math.Clamp(2.8 + effWords * 0.30, 4.0, 60.0);
    }

    public static Color? TryParseColor(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        string s = spec.Trim();
        if (NamedColors.TryGetValue(s, out string? hex)) s = hex;
        try { return (Color)ColorConverter.ConvertFromString(s); }
        catch { return null; }
    }

    public static LabelStyle ParseStyle(string? style, string kind)
    {
        if (kind == "confirm") return LabelStyle.ConfirmBadge;
        if (kind == "checklist") return LabelStyle.Card;
        return (style ?? "auto").Trim().ToLowerInvariant() switch
        {
            "pill" or "capsule" => LabelStyle.Pill,
            "plain" or "text" or "inline" => LabelStyle.Plain,
            "card" or "box" or "note" => LabelStyle.Card,
            "banner" or "title" or "headline" => LabelStyle.Banner,
            "badge" or "chip" or "tag" => LabelStyle.Badge,
            "confirm" or "confirm_badge" => LabelStyle.ConfirmBadge,
            _ => LabelStyle.Auto,
        };
    }

    /// <summary>
    /// Samples perceived luminance (0..255) & std-dev behind a physical rect using DXGI/BitBlt in RAM.
    /// Zero disk/GPU shader stalls; executes in &lt; 1 ms on cached desktop frames.
    /// </summary>
    public static (double MeanLuma, double StdDev) SampleBackgroundLuminance(ScreenCaptureEngine? capture, ScreenRect rect, nint hintHwnd = 0)
    {
        if (capture is null || rect.IsEmpty) return (32, 0);
        try
        {
            CapturedFrame? frame = capture.CaptureScreenRect(rect, hintHwnd);
            if (frame is null || frame.BgraPixels.Length < 4 || frame.Width < 1 || frame.Height < 1)
                return (32, 0);

            int cols = Math.Min(9, frame.Width);
            int rows = Math.Min(5, frame.Height);
            double sum = 0, sumSq = 0;
            int n = 0;
            for (int r = 0; r < rows; r++)
            {
                int y = rows == 1 ? frame.Height / 2 : (int)((r + 0.5) * frame.Height / rows);
                for (int c = 0; c < cols; c++)
                {
                    int x = cols == 1 ? frame.Width / 2 : (int)((c + 0.5) * frame.Width / cols);
                    int idx = (y * frame.Width + x) * 4;
                    if (idx + 2 >= frame.BgraPixels.Length) continue;
                    double b = frame.BgraPixels[idx];
                    double g = frame.BgraPixels[idx + 1];
                    double red = frame.BgraPixels[idx + 2];
                    double luma = 0.299 * red + 0.587 * g + 0.114 * b;
                    sum += luma;
                    sumSq += luma * luma;
                    n++;
                }
            }
            if (n == 0) return (32, 0);
            double mean = sum / n;
            double variance = Math.Max(0, sumSq / n - mean * mean);
            return (mean, Math.Sqrt(variance));
        }
        catch
        {
            return (32, 0);
        }
    }

    public static (LabelStyle ResolvedStyle, bool DarkBackdrop) ResolveVisualContrast(
        LabelStyle requested,
        string? backdropMode,
        ScreenCaptureEngine? capture,
        ScreenRect physBounds,
        nint hintHwnd)
    {
        if (requested == LabelStyle.ConfirmBadge) return (LabelStyle.ConfirmBadge, true);
        if (requested == LabelStyle.Pill) return (LabelStyle.Pill, backdropMode != "light");
        if (requested == LabelStyle.Card) return (LabelStyle.Card, backdropMode != "light");

        (double mean, double stdDev) = SampleBackgroundLuminance(capture, physBounds, hintHwnd);
        bool lightBg = mean >= 145.0;
        bool cluttered = stdDev >= 52.0;

        if (backdropMode == "dark") return (LabelStyle.Card, true);
        if (backdropMode == "light") return (LabelStyle.Card, false);

        if (requested == LabelStyle.Plain)
        {
            // If underlying desktop region is noisy/cluttered, softly upgrade to frosted card for readability!
            return cluttered
                ? (LabelStyle.Card, !lightBg)
                : (LabelStyle.Plain, !lightBg);
        }

        // Auto: short conversational text uses pill below HUD; plain surface-blended on clean regions, frosted card if cluttered.
        return cluttered ? (LabelStyle.Card, !lightBg) : (LabelStyle.Plain, !lightBg);
    }

    public static bool IsDetailedRequest(string? userGoal)
    {
        if (string.IsNullOrWhiteSpace(userGoal)) return false;
        string g = userGoal.ToLowerInvariant();
        string[] markers =
        [
            "in detail", "detailed", "more detail", "full detail", "all details",
            "step by step", "step-by-step", "walk me through", "explain thoroughly",
            "comprehensive", "elaborate", "deep dive", "everything about",
            "full summary", "full explanation", "long explanation", "lots of detail",
            "lot of detail", "more context", "lots of context", "lot of context",
            "in depth", "in-depth", "complete guide", "complete list", "list all",
            "explain everything", "give me details",
        ];
        return markers.Any(m => g.Contains(m, StringComparison.Ordinal));
    }

    /// <summary>
    /// Keeps floating labels sleek and concise by default (~1-2 short lines), expanding only when
    /// the user explicitly asks for detailed context.
    /// </summary>
    public static string CompactLabelText(string text, bool allowDetailed, LabelStyle style)
    {
        if (allowDetailed || string.IsNullOrWhiteSpace(text)) return text;
        string normalized = System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s+", " ");
        int maxChars = style switch
        {
            LabelStyle.Pill or LabelStyle.Badge => 72,
            LabelStyle.Banner => 92,
            _ => 130,
        };
        if (normalized.Length <= maxChars) return normalized;

        // Prefer ending cleanly at a sentence boundary within the budget.
        int bestSentenceEnd = -1;
        int minSentence = Math.Max(20, maxChars / 3);
        for (int i = minSentence; i < maxChars && i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (c is '.' or '!' or '?' && (i + 1 == normalized.Length || normalized[i + 1] == ' '))
                bestSentenceEnd = i + 1;
        }
        if (bestSentenceEnd > 0)
            return normalized[..bestSentenceEnd].Trim();

        int cut = normalized.LastIndexOf(' ', maxChars - 1);
        if (cut < minSentence) cut = maxChars - 1;
        return normalized[..cut].TrimEnd(',', ';', ':', '-', ' ') + "…";
    }

    public static (int PhysW, int PhysH) MeasureLabelPhysSize(
        string text,
        LabelStyle style,
        double scale,
        double dpiScale,
        bool hasStreamingDot,
        string[]? checklistItems = null,
        string kind = "label",
        double? fontPt = null,
        bool isDetailed = false)
    {
        double clampedScale = Math.Clamp(scale, 0.5, 6.0);
        if (kind == "scoreboard")
            return ((int)Math.Ceiling(268 * Math.Min(2.4, clampedScale) * dpiScale), (int)Math.Ceiling(142 * Math.Min(2.4, clampedScale) * dpiScale));
        if (kind == "timer")
            return ((int)Math.Ceiling(226 * Math.Min(2.4, clampedScale) * dpiScale), (int)Math.Ceiling(62 * Math.Min(2.4, clampedScale) * dpiScale));
        if (kind == "clock")
            return ((int)Math.Ceiling(204 * Math.Min(2.4, clampedScale) * dpiScale), (int)Math.Ceiling((string.IsNullOrWhiteSpace(text) ? 54 : 72) * Math.Min(2.4, clampedScale) * dpiScale));

        double maxDipW = style switch
        {
            LabelStyle.Banner => Math.Min(780, (isDetailed ? 520 : 360) * Math.Clamp(clampedScale, 0.8, 2.2)),
            LabelStyle.Pill => Math.Min(760, (isDetailed ? 380 : 252) * Math.Clamp(clampedScale, 0.7, 2.8)),
            LabelStyle.Card => Math.Min(720, (isDetailed ? 420 : 248) * Math.Clamp(clampedScale, 0.7, 2.8)),
            LabelStyle.ConfirmBadge => 320,
            LabelStyle.Badge => 200 * Math.Clamp(clampedScale, 0.7, 2.0),
            _ => Math.Min(760, (isDetailed ? 420 : 260) * Math.Clamp(clampedScale, 0.7, 2.8)),
        };

        if (checklistItems is { Length: > 0 })
        {
            double maxLineW = string.IsNullOrWhiteSpace(text) ? 160 : MeasureDip(text, 12.2 * clampedScale, true, maxDipW, dpiScale).Width + 42;
            double totalH = string.IsNullOrWhiteSpace(text) ? 18 : MeasureDip(text, 12.2 * clampedScale, true, maxDipW, dpiScale).Height + 22;
            foreach (string item in checklistItems)
            {
                Size sz = MeasureDip(item, 11.4 * clampedScale, false, maxDipW - 36, dpiScale);
                maxLineW = Math.Max(maxLineW, sz.Width + 52);
                totalH += Math.Max(20 * clampedScale, sz.Height + 8);
            }
            return (Math.Max(140, (int)Math.Ceiling(maxLineW * dpiScale)), Math.Max(44, (int)Math.Ceiling((totalH + 8) * dpiScale)));
        }

        string display = hasStreamingDot ? text + "  ●" : text;
        double fontDip = fontPt.HasValue
            ? Math.Clamp(fontPt.Value, 9.0, 96.0)
            : style switch
            {
                LabelStyle.ConfirmBadge => 11.0,
                LabelStyle.Badge => 10.5 * clampedScale,
                LabelStyle.Banner => 14.5 * clampedScale,
                LabelStyle.Plain => 12.8 * clampedScale,
                LabelStyle.Pill => 11.8 * clampedScale,
                _ => 11.5 * clampedScale,
            };
        Size textSz = MeasureDip(string.IsNullOrEmpty(display) ? " " : display, fontDip, style != LabelStyle.Card, maxDipW, dpiScale);
        double padX = style switch
        {
            LabelStyle.Banner => 34,
            LabelStyle.Badge => 18,
            LabelStyle.Pill => 24 * Math.Min(1.8, clampedScale),
            LabelStyle.Card => 26,
            LabelStyle.ConfirmBadge => 22,
            _ => 12,
        };
        double padY = style switch
        {
            LabelStyle.Banner => 18,
            LabelStyle.Badge => 10,
            LabelStyle.Pill => 12 * Math.Min(1.6, clampedScale),
            LabelStyle.Card => 15,
            LabelStyle.ConfirmBadge => 12,
            _ => 8,
        };
        return (
            Math.Max(56, (int)Math.Ceiling((textSz.Width + padX) * dpiScale)),
            Math.Max(26, (int)Math.Ceiling((textSz.Height + padY) * dpiScale)));
    }

    public static ScreenRect PlaceLabel(
        string anchor,
        int physW,
        int physH,
        nint targetHwnd,
        ScreenRect hudRect,
        ScreenRect? targetElBounds,
        ScreenRect? focusedElBounds,
        IEnumerable<ScreenRect> existingLabels,
        double dpiScale)
    {
        Drawing.Rectangle work = GetMonitorWorkArea(targetHwnd, hudRect);
        ScreenRect win = targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd)
            ? ScreenCaptureEngine.GetClientScreenBounds(targetHwnd)
            : new ScreenRect(work.Left, work.Top, work.Width, work.Height);
        if (win.IsEmpty) win = new ScreenRect(work.Left, work.Top, work.Width, work.Height);

        int gap = Math.Max(10, (int)Math.Round(12 * dpiScale));
        int margin = Math.Max(12, (int)Math.Round(18 * dpiScale));
        int hudPad = Math.Max(12, (int)Math.Round(18 * dpiScale));
        ScreenRect paddedHud = !hudRect.IsEmpty
            ? new ScreenRect(hudRect.X - hudPad, hudRect.Y - hudPad, hudRect.Width + hudPad * 2, hudRect.Height + hudPad * 2)
            : ScreenRect.Empty;

        var occupied = existingLabels.Where(r => !r.IsEmpty).ToList();
        if (focusedElBounds is { IsEmpty: false } f) occupied.Add(f);
        if (!paddedHud.IsEmpty) occupied.Add(paddedHud);

        string a = (anchor ?? "center").Trim().ToLowerInvariant();
        if (TryParseExactCoords(a, work, physW, physH, margin, out ScreenRect exact))
            return AvoidHudOverlap(exact, paddedHud, work, gap, margin);

        if (a == "hud")
        {
            int x = !hudRect.IsEmpty ? hudRect.CenterX - physW / 2 : work.Left + (work.Width - physW) / 2;
            int y = !hudRect.IsEmpty ? Math.Max(paddedHud.Bottom + gap, work.Top + (int)Math.Round(96 * dpiScale)) : work.Top + (int)Math.Round(96 * dpiScale);
            return StackDownAvoiding(ClampRect(x, y, physW, physH, work, margin), occupied, work, gap, margin);
        }

        if (a == "confirm" && targetElBounds is { IsEmpty: false } cb)
        {
            int x = cb.CenterX - physW / 2;
            int y = cb.Y - physH - gap;
            if (y < work.Top + margin) y = cb.Bottom + gap;
            return ClampRect(x, y, physW, physH, work, margin);
        }

        if (targetElBounds is { IsEmpty: false } tb)
        {
            if (a.StartsWith("above:", StringComparison.Ordinal))
                return ClampRect(tb.CenterX - physW / 2, tb.Y - physH - gap, physW, physH, work, margin);
            if (a.StartsWith("below:", StringComparison.Ordinal))
                return ClampRect(tb.CenterX - physW / 2, tb.Bottom + gap, physW, physH, work, margin);
            if (a.StartsWith("left_of:", StringComparison.Ordinal))
                return ClampRect(tb.X - physW - gap, tb.CenterY - physH / 2, physW, physH, work, margin);
            if (a.StartsWith("right_of:", StringComparison.Ordinal))
                return ClampRect(tb.Right + gap, tb.CenterY - physH / 2, physW, physH, work, margin);
            if (a.StartsWith("near", StringComparison.Ordinal))
            {
                ScreenRect[] candidates =
                [
                    ClampRect(tb.Right + gap, tb.CenterY - physH / 2, physW, physH, work, margin),
                    ClampRect(tb.X - physW - gap, tb.CenterY - physH / 2, physW, physH, work, margin),
                    ClampRect(tb.X, tb.Bottom + gap, physW, physH, work, margin),
                    ClampRect(tb.X, tb.Y - physH - gap, physW, physH, work, margin),
                ];
                foreach (ScreenRect cand in candidates)
                {
                    if (!cand.Intersects(tb) && !occupied.Any(cand.Intersects))
                        return cand;
                }
                return StackDownAvoiding(candidates[2], [tb, .. occupied], work, gap, margin);
            }
        }

        // Full 9-point monitor grid!
        int topY = work.Top + margin;
        int midY = work.Top + (work.Height - physH) / 2;
        int botY = work.Bottom - physH - margin;
        int leftX = work.Left + margin;
        int midX = work.Left + (work.Width - physW) / 2;
        int rightX = work.Right - physW - margin;

        ScreenRect? gridHit = a switch
        {
            "top_left" or "upper_left" => ClampRect(leftX, topY, physW, physH, work, margin),
            "top" or "top_center" or "top_middle" => ClampRect(midX, Math.Max(topY, !paddedHud.IsEmpty ? paddedHud.Bottom + gap : topY), physW, physH, work, margin),
            "top_right" or "upper_right" => ClampRect(rightX, topY, physW, physH, work, margin),
            "bottom_left" or "lower_left" => ClampRect(leftX, botY, physW, physH, work, margin),
            "bottom" or "bottom_center" or "bottom_middle" => ClampRect(midX, botY, physW, physH, work, margin),
            "bottom_right" or "lower_right" => ClampRect(rightX, botY, physW, physH, work, margin),
            "left" => ClampRect(leftX, midY, physW, physH, work, margin),
            "right" => ClampRect(rightX, midY, physW, physH, work, margin),
            "center" or "middle" or "auto" => ClampRect(midX, midY, physW, physH, work, margin),
            _ => null,
        };
        if (gridHit is { } gh)
        {
            ScreenRect placed = a.StartsWith("bottom", StringComparison.Ordinal)
                ? AvoidHudOverlap(gh, paddedHud, work, gap, margin)
                : StackDownAvoiding(gh, occupied, work, gap, margin);
            return AvoidHudOverlap(placed, paddedHud, work, gap, margin);
        }

        if (a == "side_right")
        {
            int outerSpace = work.Right - win.Right - margin;
            int x = outerSpace >= physW + gap ? win.Right + gap : work.Right - physW - margin;
            int y = Math.Max(work.Top + (int)Math.Round(76 * dpiScale), win.Y + (int)Math.Round(24 * dpiScale));
            return AvoidHudOverlap(StackDownAvoiding(ClampRect(x, y, physW, physH, work, margin), occupied, work, gap, margin), paddedHud, work, gap, margin);
        }

        if (a == "side_left")
        {
            int outerSpace = win.X - work.Left - margin;
            int x = outerSpace >= physW + gap ? win.X - physW - gap : work.Left + margin;
            int y = Math.Max(work.Top + (int)Math.Round(76 * dpiScale), win.Y + (int)Math.Round(24 * dpiScale));
            return AvoidHudOverlap(StackDownAvoiding(ClampRect(x, y, physW, physH, work, margin), occupied, work, gap, margin), paddedHud, work, gap, margin);
        }

        // Fallback: center of the screen, strictly avoiding the HUD and existing labels!
        ScreenRect centered = ClampRect(midX, midY, physW, physH, work, margin);
        return AvoidHudOverlap(StackDownAvoiding(centered, occupied, work, gap, margin), paddedHud, work, gap, margin);
    }

    public static CalloutEntry[] LayoutCallouts(
        IReadOnlyList<(string Text, string? TargetRef, ScreenRect TargetBounds)> raw,
        string? sideHint,
        nint targetHwnd,
        ScreenRect hudRect,
        IEnumerable<ScreenRect> existingLabels,
        double dpiScale)
    {
        if (raw.Count == 0) return [];
        Drawing.Rectangle work = GetMonitorWorkArea(targetHwnd, hudRect);
        int gap = Math.Max(8, (int)Math.Round(10 * dpiScale));
        int margin = Math.Max(12, (int)Math.Round(18 * dpiScale));
        int maxColW = (int)Math.Round(240 * dpiScale);

        double avgX = raw.Average(r => r.TargetBounds.IsEmpty ? work.Left + work.Width / 2.0 : r.TargetBounds.CenterX);
        bool useLeft = (sideHint ?? "auto").ToLowerInvariant() switch
        {
            "left" or "side_left" => true,
            "right" or "side_right" => false,
            _ => avgX > work.Left + work.Width * 0.52,
        };

        // Sort top-to-bottom by target Y so curved Bezier leader lines NEVER cross each other!
        var ordered = raw.OrderBy(r => r.TargetBounds.CenterY).ToArray();
        var results = new List<CalloutEntry>(ordered.Length);
        var occupied = existingLabels.Where(r => !r.IsEmpty).ToList();

        int colX = useLeft ? work.Left + margin : work.Right - maxColW - margin;
        int cursorY = Math.Max(work.Top + (int)Math.Round(78 * dpiScale),
            ordered[0].TargetBounds.IsEmpty ? work.Top + 100 : ordered[0].TargetBounds.Y - 20);

        foreach (var item in ordered)
        {
            (int w, int h) = MeasureLabelPhysSize(item.Text, LabelStyle.Card, 0.92, dpiScale, hasStreamingDot: false);
            w = Math.Min(w, maxColW);
            int idealY = item.TargetBounds.IsEmpty ? cursorY : item.TargetBounds.CenterY - h / 2;
            int y = Math.Max(cursorY, idealY);
            ScreenRect placed = ClampRect(useLeft ? colX : work.Right - w - margin, y, w, h, work, margin);
            placed = StackDownAvoiding(placed, occupied, work, gap, margin);
            occupied.Add(placed);
            cursorY = placed.Bottom + gap;
            results.Add(new CalloutEntry(item.Text, item.TargetRef, item.TargetBounds, placed));
        }

        return results.ToArray();
    }

    private static ScreenRect StackDownAvoiding(ScreenRect start, List<ScreenRect> occupied, Drawing.Rectangle work, int gap, int margin)
    {
        ScreenRect cur = start;
        for (int iter = 0; iter < 16; iter++)
        {
            ScreenRect? blocker = occupied.FirstOrDefault(o => cur.Intersects(o));
            if (blocker is null || blocker.Value.IsEmpty) break;
            int nextY = blocker.Value.Bottom + gap;
            if (nextY + cur.Height <= work.Bottom - margin)
                cur = cur with { Y = nextY };
            else
            {
                // Column full — shift horizontally toward center to avoid clipping offscreen!
                int shiftX = cur.CenterX > work.Left + work.Width / 2
                    ? cur.X - cur.Width - gap
                    : cur.Right + gap;
                cur = ClampRect(shiftX, work.Top + margin + 64, cur.Width, cur.Height, work, margin);
                break;
            }
        }
        return cur;
    }

    public static ScreenRect NudgeRect(ScreenRect cur, string direction, nint targetHwnd, ScreenRect hudRect, double dpiScale)
    {
        Drawing.Rectangle work = GetMonitorWorkArea(targetHwnd, hudRect);
        int margin = Math.Max(10, (int)Math.Round(16 * dpiScale));
        int stepX = Math.Max(48, (int)Math.Round(work.Width * 0.08));
        int stepY = Math.Max(40, (int)Math.Round(work.Height * 0.08));
        int nx = cur.X;
        int ny = cur.Y;
        switch (direction.Trim().ToLowerInvariant())
        {
            case "up": ny -= stepY; break;
            case "down": ny += stepY; break;
            case "left": nx -= stepX; break;
            case "right": nx += stepX; break;
        }
        return ClampRect(nx, ny, cur.Width, cur.Height, work, margin);
    }

    private static ScreenRect AvoidHudOverlap(ScreenRect rect, ScreenRect paddedHud, Drawing.Rectangle work, int gap, int margin)
    {
        if (paddedHud.IsEmpty || !rect.Intersects(paddedHud)) return rect;
        int belowY = paddedHud.Bottom + gap;
        if (belowY + rect.Height <= work.Bottom - margin)
            return ClampRect(rect.X, belowY, rect.Width, rect.Height, work, margin);
        int aboveY = paddedHud.Y - rect.Height - gap;
        if (aboveY >= work.Top + margin)
            return ClampRect(rect.X, aboveY, rect.Width, rect.Height, work, margin);
        int rightX = paddedHud.Right + gap;
        if (rightX + rect.Width <= work.Right - margin)
            return ClampRect(rightX, rect.Y, rect.Width, rect.Height, work, margin);
        int leftX = paddedHud.X - rect.Width - gap;
        if (leftX >= work.Left + margin)
            return ClampRect(leftX, rect.Y, rect.Width, rect.Height, work, margin);
        return rect;
    }

    public static bool IsGlobalPreferenceAnchor(string? anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor)) return false;
        string a = anchor.Trim().ToLowerInvariant();
        if (a is "auto" or "hud" or "confirm") return false;
        if (a.StartsWith("near:", StringComparison.Ordinal) ||
            a.StartsWith("above:", StringComparison.Ordinal) ||
            a.StartsWith("below:", StringComparison.Ordinal) ||
            a.StartsWith("left_of:", StringComparison.Ordinal) ||
            a.StartsWith("right_of:", StringComparison.Ordinal))
            return false;
        return a is "top_left" or "upper_left" or "top" or "top_center" or "top_middle" or
            "top_right" or "upper_right" or "bottom_left" or "lower_left" or
            "bottom" or "bottom_center" or "bottom_middle" or "bottom_right" or "lower_right" or
            "left" or "right" or "side_left" or "side_right" or "center" or "middle" ||
            a.StartsWith("at:", StringComparison.Ordinal) ||
            a.StartsWith("px:", StringComparison.Ordinal);
    }

    public static string NormalizeAnchorName(string anchor) => (anchor ?? "center").Trim().ToLowerInvariant() switch
    {
        "upper_left" => "top_left",
        "upper_right" => "top_right",
        "lower_left" => "bottom_left",
        "lower_right" => "bottom_right",
        "top" or "top_middle" => "top_center",
        "bottom" or "bottom_middle" => "bottom_center",
        "middle" or "auto" or "hud" => "center",
        "left" => "side_left",
        "right" => "side_right",
        var other => other,
    };

    public static string DescribeAnchor(string? anchor) => NormalizeAnchorName(anchor ?? "center") switch
    {
        "top_left" => "top left",
        "top_center" => "top center",
        "top_right" => "top right",
        "side_left" => "left side",
        "side_right" => "right side",
        "bottom_left" => "bottom left",
        "bottom_center" => "bottom center",
        "bottom_right" => "bottom right",
        "center" => "center",
        var custom => custom,
    };

    public static string? ParseNaturalAnchor(string low)
    {
        if (low.Contains("top left") || low.Contains("top-left") || low.Contains("upper left") || low.Contains("upper-left")) return "top_left";
        if (low.Contains("top right") || low.Contains("top-right") || low.Contains("upper right") || low.Contains("upper-right")) return "top_right";
        if (low.Contains("bottom left") || low.Contains("bottom-left") || low.Contains("lower left") || low.Contains("lower-left")) return "bottom_left";
        if (low.Contains("bottom right") || low.Contains("bottom-right") || low.Contains("lower right") || low.Contains("lower-right")) return "bottom_right";
        if (low.Contains("top center") || low.Contains("top middle") || low.Contains("at the top") || low.Contains("on top") || low.Contains("on the top") || low.Contains("to the top")) return "top_center";
        if (low.Contains("bottom center") || low.Contains("bottom middle") || low.Contains("at the bottom") || low.Contains("on the bottom") || low.Contains("to the bottom")) return "bottom_center";
        if (low.Contains("in the center") || low.Contains("at the center") || low.Contains("to the center") || low.Contains("middle of the screen") || low.Contains("in the middle") || low.Contains("center of the screen") || low.Contains("center it") || low.Contains("default position")) return "center";
        if (low.Contains("to the right") || low.Contains("on the right") || low.Contains("at the right") || low.Contains("right side")) return "side_right";
        if (low.Contains("to the left") || low.Contains("on the left") || low.Contains("at the left") || low.Contains("left side")) return "side_left";
        var pctMatch = System.Text.RegularExpressions.Regex.Match(low, @"(\d{1,3})\s*%\s*(?:,|and|\s+)\s*(\d{1,3})\s*%");
        if (pctMatch.Success)
            return $"at:{pctMatch.Groups[1].Value}%,{pctMatch.Groups[2].Value}%";
        var relBelow = System.Text.RegularExpressions.Regex.Match(low, @"\b(?:under|below)\s+(?:the\s+)?([a-z0-9]+)");
        if (relBelow.Success)
            return $"below:{relBelow.Groups[1].Value}";
        var relAbove = System.Text.RegularExpressions.Regex.Match(low, @"\b(?:above|over)\s+(?:the\s+)?([a-z0-9]+)");
        if (relAbove.Success)
            return $"above:{relAbove.Groups[1].Value}";
        return null;
    }

    private static bool TryParseExactCoords(string a, Drawing.Rectangle work, int physW, int physH, int margin, out ScreenRect result)
    {
        result = ScreenRect.Empty;
        if (a.StartsWith("at:", StringComparison.Ordinal))
        {
            string body = a[3..].Trim();
            string[] parts = body.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 2 &&
                double.TryParse(parts[0].TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out double px) &&
                double.TryParse(parts[1].TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out double py))
            {
                bool isPct = body.Contains('%') || (px <= 100 && py <= 100);
                int x = isPct ? work.Left + (int)Math.Round(work.Width * Math.Clamp(px, 0, 100) / 100.0) - physW / 2 : (int)Math.Round(px);
                int y = isPct ? work.Top + (int)Math.Round(work.Height * Math.Clamp(py, 0, 100) / 100.0) - physH / 2 : (int)Math.Round(py);
                result = ClampRect(x, y, physW, physH, work, margin);
                return true;
            }
        }
        if (a.StartsWith("px:", StringComparison.Ordinal))
        {
            string[] parts = a[3..].Trim().Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y))
            {
                result = ClampRect(x, y, physW, physH, work, margin);
                return true;
            }
        }
        return false;
    }

    private static ScreenRect ClampRect(int x, int y, int w, int h, Drawing.Rectangle work, int margin)
    {
        int maxX = Math.Max(work.Left + margin, work.Right - w - margin);
        int maxY = Math.Max(work.Top + margin, work.Bottom - h - margin);
        return new ScreenRect(Math.Clamp(x, work.Left + margin, maxX), Math.Clamp(y, work.Top + margin, maxY), w, h);
    }

    private static Drawing.Rectangle GetMonitorWorkArea(nint targetHwnd, ScreenRect hudRect)
    {
        if (targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd))
            return Forms.Screen.FromHandle(targetHwnd).WorkingArea;
        if (!hudRect.IsEmpty)
            return Forms.Screen.FromPoint(new Drawing.Point(hudRect.CenterX, hudRect.CenterY)).WorkingArea;
        return Forms.Screen.PrimaryScreen?.WorkingArea ?? new Drawing.Rectangle(0, 0, 1920, 1080);
    }

    private static Size MeasureDip(string text, double fontDip, bool bold, double maxDipW, double dpiScale)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            bold ? UiTypeface : UiRegular, fontDip, Brushes.White, dpiScale)
        {
            MaxTextWidth = Math.Max(60, maxDipW),
        };
        return new Size(ft.WidthIncludingTrailingWhitespace, ft.Height);
    }
}
