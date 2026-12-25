using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal sealed record ChessBoardSquareDiff(
    string[] ChangedSquares,
    double MaxDelta,
    double[] CellDeltas);

internal sealed record ChessMoveAction(
    string FromSquare,
    string ToSquare,
    char? Promotion = null)
{
    public string ToUci() => Promotion.HasValue
        ? $"{FromSquare}{ToSquare}{char.ToLowerInvariant(Promotion.Value)}"
        : $"{FromSquare}{ToSquare}";
}

internal sealed record DetectedChessBoard(
    ScreenRect BoardRect,
    bool WhiteAtBottom,
    double Confidence,
    string ThemeHint = "auto")
{
    public double SquareWidth => BoardRect.Width / 8.0;
    public double SquareHeight => BoardRect.Height / 8.0;

    /// <summary>Returns exact physical screen bounds of algebraic square "a1".."h8".</summary>
    public ScreenRect GetSquareBounds(string algebraic)
    {
        if (!TryParseSquare(algebraic, out int file, out int rank))
            return ScreenRect.Empty;
        int vc = WhiteAtBottom ? file : 7 - file;
        int vr = WhiteAtBottom ? 7 - rank : rank;
        double sw = SquareWidth;
        double sh = SquareHeight;
        int x = BoardRect.X + (int)Math.Round(vc * sw);
        int y = BoardRect.Y + (int)Math.Round(vr * sh);
        int w = Math.Max(4, (int)Math.Round((vc + 1) * sw) - (int)Math.Round(vc * sw));
        int h = Math.Max(4, (int)Math.Round((vr + 1) * sh) - (int)Math.Round(vr * sh));
        return new ScreenRect(x, y, w, h);
    }

    public (int X, int Y) GetSquareCenter(string algebraic)
    {
        ScreenRect r = GetSquareBounds(algebraic);
        return r.IsEmpty ? (0, 0) : (r.CenterX, r.CenterY);
    }

    public string? SquareFromScreenPoint(int px, int py)
    {
        if (!BoardRect.Contains(px, py)) return null;
        int vc = Math.Clamp((int)((px - BoardRect.X) / SquareWidth), 0, 7);
        int vr = Math.Clamp((int)((py - BoardRect.Y) / SquareHeight), 0, 7);
        int file = WhiteAtBottom ? vc : 7 - vc;
        int rank = WhiteAtBottom ? 7 - vr : vr;
        return FormatSquare(file, rank);
    }

    public string FormatPromptContext(string? sideHint, IReadOnlyList<string>? changedSquares, IReadOnlyList<string>? moveHistory, string? cdpInfo = null)
    {
        string orient = WhiteAtBottom ? "white-bottom (a1 bottom-left, h8 top-right)" : "black-bottom (h1 bottom-left, a8 top-right)";
        string side = !string.IsNullOrWhiteSpace(sideHint) ? sideHint : (WhiteAtBottom ? "White" : "Black");
        var parts = new List<string>(5)
        {
            $"CHESS BOARD DETECTED: {BoardRect.ToCompactString()}, orientation={orient}, you={side}.",
            "HOW TO MOVE: Reply {\"steps\":[{\"tool\":\"board\",\"op\":\"move\",\"target\":\"e2e4\"}]} using exact algebraic squares from the labeled crop (e.g. e2e4, g1f3, e1g1 castle, e7e8q promote). C# clicks/drags the exact square centers and waits for the opponent automatically — NEVER press arrow keys!"
        };
        if (!string.IsNullOrWhiteSpace(cdpInfo))
            parts.Add(cdpInfo);
        if (changedSquares is { Count: > 0 })
            parts.Add($"LAST BOARD CHANGE: {string.Join(", ", changedSquares)} (highlighted in cyan on the board crop).");
        if (moveHistory is { Count: > 0 })
            parts.Add($"MOVES SO FAR ({moveHistory.Count}): {string.Join(" ", moveHistory.TakeLast(16))}");
        return string.Join("\n", parts);
    }

    public static bool TryParseSquare(string? sq, out int file, out int rank)
    {
        file = -1;
        rank = -1;
        if (string.IsNullOrWhiteSpace(sq) || sq.Trim().Length != 2) return false;
        string s = sq.Trim().ToLowerInvariant();
        if (s[0] is < 'a' or > 'h' || s[1] is < '1' or > '8') return false;
        file = s[0] - 'a';
        rank = s[1] - '1';
        return true;
    }

    public static string FormatSquare(int file, int rank) =>
        $"{(char)('a' + Math.Clamp(file, 0, 7))}{(char)('1' + Math.Clamp(rank, 0, 7))}";
}

/// <summary>
/// Universal, zero-dependency pixel chessboard detector, orientation classifier,
/// square-labeled high-resolution PNG crop renderer, and per-square change verifier.
/// Works on chess.com, lichess.org, HTML5 canvas, SVG, DOM, and desktop chess apps alike.
/// </summary>
internal static partial class ChessBoardVision
{
    public const int CellPatchDim = 10; // 10x10 RGB samples per square (catches thin piece outlines even white-on-light!)

    public static ChessMoveAction? TryParseChessMove(string? raw, bool whiteAtBottom = true)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        // Castling shorthand
        string compact = s.Replace("0", "O").Replace(" ", "").ToUpperInvariant();
        if (compact is "O-O" or "OO")
            return whiteAtBottom ? new("e1", "g1") : new("e8", "g8");
        if (compact is "O-O-O" or "OOO")
            return whiteAtBottom ? new("e1", "c1") : new("e8", "c8");

        Match m = UciMoveRegex().Match(s);
        if (!m.Success) return null;
        string from = m.Groups["from"].Value.ToLowerInvariant();
        string to = m.Groups["to"].Value.ToLowerInvariant();
        if (from == to) return null;
        char? promo = m.Groups["promo"].Success ? char.ToLowerInvariant(m.Groups["promo"].Value[0]) : null;
        return new ChessMoveAction(from, to, promo);
    }

    public static bool? InferSideFromGoal(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return null;
        string g = goal.ToLowerInvariant();
        bool mentionsWhite = Regex.IsMatch(g, @"\b(?:as|play|playing|move|am|be)\s+(?:the\s+)?white\b|\bwhite\s+pieces?\b");
        bool mentionsBlack = Regex.IsMatch(g, @"\b(?:as|play|playing|move|am|be)\s+(?:the\s+)?black\b|\bblack\s+pieces?\b");
        if (mentionsWhite && !mentionsBlack) return true;
        if (mentionsBlack && !mentionsWhite) return false;
        if (g.Contains("only white") || g.Contains("white side")) return true;
        if (g.Contains("only black") || g.Contains("black side")) return false;
        return null;
    }

    /// <summary>
    /// Detects a visible 8×8 chessboard inside <paramref name="frame"/> purely from pixel geometry
    /// and alternating checkerboard color validation. Returns null on non-chess screens.
    /// </summary>
    public static DetectedChessBoard? DetectBoard(CapturedFrame frame, bool? fallbackWhiteAtBottom = null, bool? explicitSideHint = null)
    {
        if (frame is null || frame.Width < 180 || frame.Height < 180 || frame.BgraPixels.Length < frame.Stride * frame.Height)
            return null;

        // Downsample to <= 480px wide for fast ~3 ms edge discovery
        int maxWork = 480;
        double workScale = Math.Min(1.0, (double)maxWork / Math.Max(frame.Width, frame.Height));
        int w = Math.Max(120, (int)Math.Round(frame.Width * workScale));
        int h = Math.Max(120, (int)Math.Round(frame.Height * workScale));
        var rgb = new byte[w * h * 3];
        var luma = new byte[w * h];
        DownsampleRgbLuma(frame, w, h, rgb, luma);

        int[] gx = new int[w * h];
        int[] gy = new int[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                int iL = (row + x - 1) * 3;
                int iR = (row + x + 1) * 3;
                gx[row + x] = Math.Abs(rgb[iR] - rgb[iL]) + Math.Abs(rgb[iR + 1] - rgb[iL + 1]) + Math.Abs(rgb[iR + 2] - rgb[iL + 2]);
            }
        }
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * w;
            int rowU = (y - 1) * w;
            int rowD = (y + 1) * w;
            for (int x = 0; x < w; x++)
            {
                int iU = (rowU + x) * 3;
                int iD = (rowD + x) * 3;
                gy[row + x] = Math.Abs(rgb[iD] - rgb[iU]) + Math.Abs(rgb[iD + 1] - rgb[iU + 1]) + Math.Abs(rgb[iD + 2] - rgb[iU + 2]);
            }
        }

        // Slide horizontal bands to find candidate 7-interior-line vertical sequences (works regardless of board position/theme!)
        int minBoard = Math.Max(48, (int)Math.Round(Math.Min(w, h) * 0.22));
        int maxBoard = (int)Math.Round(Math.Min(w, h) * 0.99);
        var xCandidates = new List<(int X0, int Size, double Score)>(32);
        var bandStep = Math.Max(8, h / 18);
        var bandHeight = Math.Max(28, h / 5);

        for (int by = 0; by < h - bandHeight / 2; by += bandStep)
        {
            int y1 = Math.Min(h, by + bandHeight);
            int rows = Math.Max(1, y1 - by);
            var proj = new float[w];
            for (int x = 2; x < w - 2; x++)
            {
                int strong = 0;
                for (int y = by; y < y1; y++)
                    if (gx[y * w + x] >= 48) strong++;
                proj[x] = strong / (float)rows;
            }
            int[] peaks = FindLinePeaks(proj, minFrac: 0.24f, minGap: Math.Max(5, minBoard / 12));
            CollectGridCandidates(peaks, proj, w, minBoard, maxBoard, xCandidates);
        }

        if (xCandidates.Count == 0)
        {
            // Fallback: full-height vertical projection for boards with slightly lower contrast (e.g. subtle gray/slate themes)
            var proj = new float[w];
            for (int x = 2; x < w - 2; x++)
            {
                int strong = 0;
                for (int y = 0; y < h; y++)
                    if (gx[y * w + x] >= 36) strong++;
                proj[x] = strong / (float)h;
            }
            int[] peaks = FindLinePeaks(proj, minFrac: 0.14f, minGap: Math.Max(5, minBoard / 12));
            CollectGridCandidates(peaks, proj, w, minBoard, maxBoard, xCandidates);
        }

        // Deduplicate X candidates into clusters
        var uniqueX = DeduplicateCandidates(xCandidates, tol: 5, limit: 10);

        double bestScore = 0;
        (int X, int Y, int W, int H) bestRect = default;
        string bestTheme = "auto";

        foreach (var xc in uniqueX)
        {
            int x0 = Math.Clamp(xc.X0, 0, w - 16);
            int x1 = Math.Clamp(xc.X0 + xc.Size, x0 + 16, w);
            int bw = x1 - x0;
            if (bw < minBoard) continue;

            // Project horizontal edges strictly inside [x0 .. x1]
            var yProj = new float[h];
            for (int y = 2; y < h - 2; y++)
            {
                int strong = 0;
                int row = y * w;
                for (int x = x0; x < x1; x++)
                    if (gy[row + x] >= 40) strong++;
                yProj[y] = strong / (float)bw;
            }
            int[] yPeaks = FindLinePeaks(yProj, minFrac: 0.20f, minGap: Math.Max(5, bw / 12));
            var yCands = new List<(int Y0, int Size, double Score)>(16);
            CollectGridCandidates(yPeaks, yProj, h, (int)(bw * 0.88), (int)(bw * 1.12), yCands, targetSize: bw);
            // Also directly slide candidate y0 with exact height=bw anchored at every strong horizontal peak
            foreach (int yp in yPeaks)
            {
                for (int k = 0; k <= 8; k++)
                {
                    int cy0 = yp - (int)Math.Round(k * bw / 8.0);
                    if (cy0 >= -2 && cy0 + bw <= h + 2)
                        yCands.Add((Math.Clamp(cy0, 0, Math.Max(0, h - bw)), bw, 0.5));
                }
            }

            foreach (var yc in DeduplicateCandidates(yCands, tol: 4, limit: 16))
            {
                double score = VerifyCheckerboardScore(rgb, w, h, x0, yc.X0, bw, bw, out string theme);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestRect = (x0, yc.X0, bw, bw);
                    bestTheme = theme;
                }
            }
        }

        if (bestScore < 0.72)
            return null;

        // Refine coordinates on the full-resolution frame by snapping each interior edge line to max gradient
        int fx0 = Math.Clamp((int)Math.Round(bestRect.X / workScale), 0, frame.Width - 64);
        int fy0 = Math.Clamp((int)Math.Round(bestRect.Y / workScale), 0, frame.Height - 64);
        int fsz = Math.Clamp((int)Math.Round(bestRect.W / workScale), 64, Math.Min(frame.Width, frame.Height));
        ScreenRect refinedLocal = RefineBoardEdgesFullRes(frame, fx0, fy0, fsz, fsz, searchRadius: Math.Max(6, (int)Math.Round(2.5 / workScale)));

        // Final full-resolution verification on the refined square
        double finalConf = VerifyCheckerboardScoreFullRes(frame, refinedLocal);
        if (finalConf < 0.70)
            return null;

        bool whiteBottom = DetectWhiteAtBottom(frame, refinedLocal, explicitSideHint, fallbackWhiteAtBottom);
        var screenBoard = new ScreenRect(
            frame.ScreenBounds.X + refinedLocal.X,
            frame.ScreenBounds.Y + refinedLocal.Y,
            refinedLocal.Width,
            refinedLocal.Height);
        return new DetectedChessBoard(screenBoard, whiteBottom, Math.Round(Math.Max(bestScore, finalConf), 3), bestTheme);
    }

    /// <summary>
    /// Computes per-square 6×6 RGB signatures (64 cells, order a8..h1 when whiteAtBottom).
    /// Immune to mouse cursors outside the board and subtle corner coordinate text.
    /// </summary>
    public static byte[]? CaptureBoardSignatures(CapturedFrame frame, DetectedChessBoard board)
    {
        if (frame is null || board is null) return null;
        int localX = board.BoardRect.X - frame.ScreenBounds.X;
        int localY = board.BoardRect.Y - frame.ScreenBounds.Y;
        if (localX < 0 || localY < 0 || localX + board.BoardRect.Width > frame.Width || localY + board.BoardRect.Height > frame.Height)
            return null;

        int perCell = CellPatchDim * CellPatchDim * 3;
        var sigs = new byte[64 * perCell];
        double sw = board.BoardRect.Width / 8.0;
        double sh = board.BoardRect.Height / 8.0;

        for (int rankFromTop = 0; rankFromTop < 8; rankFromTop++)
        {
            for (int colFromLeft = 0; colFromLeft < 8; colFromLeft++)
            {
                int file = board.WhiteAtBottom ? colFromLeft : 7 - colFromLeft;
                int rank = board.WhiteAtBottom ? 7 - rankFromTop : rankFromTop;
                int algIdx = (7 - rank) * 8 + file; // row 0 = rank 8 (a8..h8), row 7 = rank 1 (a1..h1)
                int baseOff = algIdx * perCell;
                double sx0 = localX + colFromLeft * sw;
                double sy0 = localY + rankFromTop * sh;

                int p = 0;
                for (int gy = 0; gy < CellPatchDim; gy++)
                {
                    int py = Math.Clamp((int)Math.Round(sy0 + (0.16 + 0.68 * (gy + 0.5) / CellPatchDim) * sh), 0, frame.Height - 1);
                    int rowOff = py * frame.Stride;
                    for (int gx = 0; gx < CellPatchDim; gx++)
                    {
                        int px = Math.Clamp((int)Math.Round(sx0 + (0.16 + 0.68 * (gx + 0.5) / CellPatchDim) * sw), 0, frame.Width - 1);
                        int off = rowOff + px * 4;
                        sigs[baseOff + p++] = frame.BgraPixels[off + 2]; // R
                        sigs[baseOff + p++] = frame.BgraPixels[off + 1]; // G
                        sigs[baseOff + p++] = frame.BgraPixels[off];     // B
                    }
                }
            }
        }
        return sigs;
    }

    public static ChessBoardSquareDiff CompareBoardSignatures(byte[]? before, byte[]? after, double cellChangeThreshold = 12.0)
    {
        const int pxPerCell = CellPatchDim * CellPatchDim;
        const int perCell = pxPerCell * 3;
        if (before is null || after is null || before.Length != 64 * perCell || after.Length != 64 * perCell)
            return new([], 0, new double[64]);

        var deltas = new double[64];
        var changed = new List<(string Sq, double Delta)>(8);
        double maxDelta = 0;

        for (int algIdx = 0; algIdx < 64; algIdx++)
        {
            int baseOff = algIdx * perCell;
            long sumAll = 0;
            long sumStrong = 0;
            int strongCount = 0;
            for (int px = 0; px < pxPerCell; px++)
            {
                int i = baseOff + px * 3;
                int d = Math.Abs(before[i] - after[i]) +
                        Math.Abs(before[i + 1] - after[i + 1]) +
                        Math.Abs(before[i + 2] - after[i + 2]);
                sumAll += d;
                // Per-pixel avg >= 16/ch catches white-on-cream ((248,248,246) vs (238,238,210) => 18.7/ch) and dark piece outlines!
                if (d >= 48)
                {
                    sumStrong += d;
                    strongCount++;
                }
            }
            double meanAll = sumAll / (double)perCell;
            double strongMean = strongCount > 0 ? sumStrong / (double)(strongCount * 3) : 0;
            double effective = strongCount >= Math.Max(6, pxPerCell / 12) && strongMean >= 16.5
                ? Math.Max(meanAll, strongMean * 0.85)
                : meanAll;

            deltas[algIdx] = effective;
            if (effective > maxDelta) maxDelta = effective;
            if (effective >= cellChangeThreshold)
            {
                int file = algIdx % 8;
                int rank = 7 - (algIdx / 8);
                changed.Add((DetectedChessBoard.FormatSquare(file, rank), effective));
            }
        }

        string[] ordered = changed
            .OrderByDescending(c => c.Delta)
            .Take(6)
            .Select(c => c.Sq)
            .ToArray();
        return new ChessBoardSquareDiff(ordered, maxDelta, deltas);
    }

    /// <summary>
    /// Renders a razor-sharp lossless PNG crop of the detected chessboard with bold external
    /// a–h / 1–8 coordinate margins (never covering any piece!), plus subtle cyan border highlights
    /// around the squares that changed on the opponent's last move.
    /// </summary>
    public static byte[]? RenderLabeledBoardPng(
        CapturedFrame frame,
        DetectedChessBoard board,
        IReadOnlyList<string>? highlightSquares = null,
        int targetBoardPx = 680)
    {
        int lx = board.BoardRect.X - frame.ScreenBounds.X;
        int ly = board.BoardRect.Y - frame.ScreenBounds.Y;
        int lw = board.BoardRect.Width;
        int lh = board.BoardRect.Height;
        if (lx < 0 || ly < 0 || lw < 64 || lh < 64 || lx + lw > frame.Width || ly + lh > frame.Height)
            return null;

        try
        {
            using Bitmap full = frame.ToBitmap();
            int boardOut = Math.Clamp(Math.Max(lw, lh) > targetBoardPx ? targetBoardPx : Math.Max(lw, lh), 480, 768);
            int margin = 34;
            int outW = boardOut + margin * 2;
            int outH = boardOut + margin * 2;

            using var canvas = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.FromArgb(28, 28, 30));
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

                g.DrawImage(full,
                    new Rectangle(margin, margin, boardOut, boardOut),
                    new Rectangle(lx, ly, lw, lh),
                    GraphicsUnit.Pixel);

                // Subtle cyan outer frame on changed squares (e.g. opponent's last move)
                if (highlightSquares is { Count: > 0 })
                {
                    double sq = boardOut / 8.0;
                    using var hiPen = new Pen(Color.FromArgb(220, 0x38, 0xBD, 0xF8), 3.0f);
                    foreach (string s in highlightSquares)
                    {
                        if (!DetectedChessBoard.TryParseSquare(s, out int file, out int rank)) continue;
                        int vc = board.WhiteAtBottom ? file : 7 - file;
                        int vr = board.WhiteAtBottom ? 7 - rank : rank;
                        float sx = (float)(margin + vc * sq + 1.5);
                        float sy = (float)(margin + vr * sq + 1.5);
                        g.DrawRectangle(hiPen, sx, sy, (float)(sq - 3), (float)(sq - 3));
                    }
                }

                // Crisp external a-h / 1-8 coordinate margins
                string files = board.WhiteAtBottom ? "abcdefgh" : "hgfedcba";
                string ranks = board.WhiteAtBottom ? "87654321" : "12345678";
                double cell = boardOut / 8.0;
                using var font = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Point);
                using var brush = new SolidBrush(Color.FromArgb(245, 245, 247));
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using var rimPen = new Pen(Color.FromArgb(90, 255, 255, 255), 1.0f);
                g.DrawRectangle(rimPen, margin - 1, margin - 1, boardOut + 1, boardOut + 1);

                for (int i = 0; i < 8; i++)
                {
                    float cx = (float)(margin + (i + 0.5) * cell);
                    float cy = (float)(margin + (i + 0.5) * cell);
                    string fl = files[i].ToString();
                    string rk = ranks[i].ToString();
                    g.DrawString(fl, font, brush, new RectangleF(cx - 20, 0, 40, margin), sf);
                    g.DrawString(fl, font, brush, new RectangleF(cx - 20, margin + boardOut, 40, margin), sf);
                    g.DrawString(rk, font, brush, new RectangleF(0, cy - 20, margin, 40), sf);
                    g.DrawString(rk, font, brush, new RectangleF(margin + boardOut, cy - 20, margin, 40), sf);
                }
            }

            using var ms = new MemoryStream();
            canvas.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Detects whether the bottom two ranks carry lighter (White) or darker (Black) pieces.
    /// Falls back cleanly to explicit goal hint, prior orientation, or true (White at bottom).
    /// </summary>
    public static bool DetectWhiteAtBottom(CapturedFrame frame, ScreenRect localBoard, bool? explicitSideHint = null, bool? fallback = null)
    {
        double topWeighted = 0, topWeight = 0;
        double botWeighted = 0, botWeight = 0;
        double sw = localBoard.Width / 8.0;
        double sh = localBoard.Height / 8.0;

        for (int row = 0; row < 8; row++)
        {
            if (row is >= 2 and <= 5) continue;
            for (int col = 0; col < 8; col++)
            {
                int sx = localBoard.X + (int)Math.Round(col * sw);
                int sy = localBoard.Y + (int)Math.Round(row * sh);
                int cw = Math.Max(8, (int)Math.Round(sw));
                int ch = Math.Max(8, (int)Math.Round(sh));

                // Square background color from clean 8% outer ring corners (away from pieces & coord text)
                (int br, int bg, int bb) = SampleSquareRingRgb(frame, sx, sy, cw, ch);

                // Piece pixels inside the center 60% that deviate strongly from the square background
                double sumLuma = 0;
                int hits = 0;
                int step = Math.Max(1, Math.Min(cw, ch) / 14);
                int xStart = sx + (int)(cw * 0.20);
                int xEnd = Math.Min(frame.Width - 1, sx + (int)(cw * 0.80));
                int yStart = sy + (int)(ch * 0.20);
                int yEnd = Math.Min(frame.Height - 1, sy + (int)(ch * 0.80));
                for (int y = yStart; y < yEnd; y += step)
                {
                    int rowOff = y * frame.Stride;
                    for (int x = xStart; x < xEnd; x += step)
                    {
                        int off = rowOff + x * 4;
                        int r = frame.BgraPixels[off + 2];
                        int g = frame.BgraPixels[off + 1];
                        int b = frame.BgraPixels[off];
                        int dist = Math.Abs(r - br) + Math.Abs(g - bg) + Math.Abs(b - bb);
                        if (dist >= 65)
                        {
                            sumLuma += (r * 3 + g * 6 + b) / 10.0;
                            hits++;
                        }
                    }
                }
                if (hits >= 10)
                {
                    double avgPieceLuma = sumLuma / hits;
                    if (row <= 1) { topWeighted += avgPieceLuma * hits; topWeight += hits; }
                    else { botWeighted += avgPieceLuma * hits; botWeight += hits; }
                }
            }
        }

        if (topWeight >= 25 && botWeight >= 25)
        {
            double topLuma = topWeighted / topWeight;
            double botLuma = botWeighted / botWeight;
            if (botLuma > topLuma + 22) return true;
            if (topLuma > botLuma + 22) return false;
        }
        return fallback ?? explicitSideHint ?? true;
    }

    /// <summary>
    /// Classifies each of the 64 squares (top-down index a8..h1) directly from pixels as
    /// 0 = empty, +1 = White (light) piece, -1 = Black (dark) piece.
    /// Zero-VLM, &lt;2 ms, and resilient to yellow/green last-move highlight tinting because each
    /// square is compared against its own perimeter ring color.
    /// </summary>
    public static int[]? DetectPiecePolarity(CapturedFrame frame, DetectedChessBoard board)
    {
        if (frame is null || board is null) return null;
        int localX = board.BoardRect.X - frame.ScreenBounds.X;
        int localY = board.BoardRect.Y - frame.ScreenBounds.Y;
        if (localX < 0 || localY < 0 || localX + board.BoardRect.Width > frame.Width || localY + board.BoardRect.Height > frame.Height)
            return null;

        double sw = board.BoardRect.Width / 8.0;
        double sh = board.BoardRect.Height / 8.0;
        var hitsArr = new int[64];
        var lumaArr = new double[64];

        for (int rankFromTop = 0; rankFromTop < 8; rankFromTop++)
        {
            for (int colFromLeft = 0; colFromLeft < 8; colFromLeft++)
            {
                int file = board.WhiteAtBottom ? colFromLeft : 7 - colFromLeft;
                int rank = board.WhiteAtBottom ? 7 - rankFromTop : rankFromTop;
                int algIdx = (7 - rank) * 8 + file; // 0=a8..63=h1

                int sx = localX + (int)Math.Round(colFromLeft * sw);
                int sy = localY + (int)Math.Round(rankFromTop * sh);
                int cw = Math.Max(8, (int)Math.Round(sw));
                int ch = Math.Max(8, (int)Math.Round(sh));

                (int br, int bg, int bb) = SampleSquareRingRgb(frame, sx, sy, cw, ch);
                double sumLuma = 0;
                int hits = 0;
                int total = 0;
                int step = Math.Max(1, Math.Min(cw, ch) / 16);
                int xStart = sx + (int)(cw * 0.22);
                int xEnd = Math.Min(frame.Width - 1, sx + (int)(cw * 0.78));
                int yStart = sy + (int)(ch * 0.20);
                int yEnd = Math.Min(frame.Height - 1, sy + (int)(ch * 0.80));
                for (int y = yStart; y < yEnd; y += step)
                {
                    int rowOff = y * frame.Stride;
                    for (int x = xStart; x < xEnd; x += step)
                    {
                        total++;
                        int off = rowOff + x * 4;
                        int r = frame.BgraPixels[off + 2];
                        int g = frame.BgraPixels[off + 1];
                        int b = frame.BgraPixels[off];
                        int dist = Math.Abs(r - br) + Math.Abs(g - bg) + Math.Abs(b - bb);
                        if (dist >= 54)
                        {
                            sumLuma += (r * 3 + g * 6 + b) / 10.0;
                            hits++;
                        }
                    }
                }
                hitsArr[algIdx] = total > 0 && hits * 100 >= total * 12 ? hits : 0;
                lumaArr[algIdx] = hits > 0 ? sumLuma / hits : 0;
            }
        }

        // Compute adaptive luma split between light and dark pieces on this specific theme/piece set.
        var occupiedLumas = new List<double>(32);
        for (int i = 0; i < 64; i++)
            if (hitsArr[i] > 0) occupiedLumas.Add(lumaArr[i]);
        if (occupiedLumas.Count < 2)
            return new int[64];
        occupiedLumas.Sort();
        double minL = occupiedLumas[0];
        double maxL = occupiedLumas[^1];
        double split = maxL - minL >= 35.0 ? (minL + maxL) / 2.0 : 128.0;

        var polarity = new int[64];
        for (int i = 0; i < 64; i++)
        {
            if (hitsArr[i] == 0) continue;
            polarity[i] = lumaArr[i] >= split ? 1 : -1;
        }
        return polarity;
    }

    private static (int R, int G, int B) SampleSquareRingRgb(CapturedFrame frame, int sx, int sy, int cw, int ch)
    {
        // Sample 8 perimeter points avoiding center piece and tiny bottom-right/top-left coord glyphs
        (double fx, double fy)[] pts =
        [
            (0.50, 0.08), (0.50, 0.92),
            (0.08, 0.50), (0.92, 0.50),
            (0.84, 0.14), (0.16, 0.86),
            (0.75, 0.09), (0.25, 0.91),
        ];
        int[] rs = new int[pts.Length], gs = new int[pts.Length], bs = new int[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            int px = Math.Clamp(sx + (int)(cw * pts[i].fx), 0, frame.Width - 1);
            int py = Math.Clamp(sy + (int)(ch * pts[i].fy), 0, frame.Height - 1);
            int off = py * frame.Stride + px * 4;
            rs[i] = frame.BgraPixels[off + 2];
            gs[i] = frame.BgraPixels[off + 1];
            bs[i] = frame.BgraPixels[off];
        }
        Array.Sort(rs);
        Array.Sort(gs);
        Array.Sort(bs);
        int mid = pts.Length / 2;
        return (rs[mid], gs[mid], bs[mid]);
    }

    private static void DownsampleRgbLuma(CapturedFrame frame, int w, int h, byte[] rgb, byte[] luma)
    {
        for (int y = 0; y < h; y++)
        {
            int sy = Math.Clamp((int)((y + 0.5) * frame.Height / h), 0, frame.Height - 1);
            int sRow = sy * frame.Stride;
            int dRow = y * w;
            for (int x = 0; x < w; x++)
            {
                int sx = Math.Clamp((int)((x + 0.5) * frame.Width / w), 0, frame.Width - 1);
                int off = sRow + sx * 4;
                byte b = frame.BgraPixels[off];
                byte g = frame.BgraPixels[off + 1];
                byte r = frame.BgraPixels[off + 2];
                int di = (dRow + x) * 3;
                rgb[di] = r;
                rgb[di + 1] = g;
                rgb[di + 2] = b;
                luma[dRow + x] = (byte)((r * 3 + g * 6 + b) / 10);
            }
        }
    }

    private static int[] FindLinePeaks(float[] proj, float minFrac, int minGap)
    {
        var raw = new List<(int Pos, float Val)>();
        for (int i = 2; i < proj.Length - 2; i++)
        {
            float v = proj[i];
            if (v < minFrac) continue;
            if (v >= proj[i - 1] && v >= proj[i + 1])
                raw.Add((i, v));
        }
        var kept = new List<int>();
        foreach (var p in raw.OrderByDescending(x => x.Val))
        {
            if (kept.All(k => Math.Abs(k - p.Pos) >= minGap))
                kept.Add(p.Pos);
            if (kept.Count >= 40) break;
        }
        kept.Sort();
        return kept.ToArray();
    }

    private static void CollectGridCandidates(
        int[] peaks,
        float[] proj,
        int limit,
        int minSize,
        int maxSize,
        List<(int Start, int Size, double Score)> output,
        int? targetSize = null)
    {
        if (peaks.Length < 5) return;
        for (int i = 0; i < peaks.Length; i++)
        {
            for (int j = i + 1; j < peaks.Length; j++)
            {
                int gap = peaks[j] - peaks[i];
                // Allow gap to represent 1, 2, or 3 squares in case one line was slightly weaker
                for (int div = 1; div <= 2; div++)
                {
                    double sq = gap / (double)div;
                    int size = (int)Math.Round(sq * 8.0);
                    if (size < minSize || size > maxSize) continue;
                    if (targetSize.HasValue && Math.Abs(size - targetSize.Value) > targetSize.Value * 0.12) continue;

                    // Test anchoring peaks[i] as interior line k (1..7) or outer border (0)
                    for (int k = 0; k <= 2; k++)
                    {
                        int start = peaks[i] - (int)Math.Round(k * sq);
                        if (start < -4 || start + size > limit + 4) continue;
                        int matched = 0;
                        float strength = 0;
                        for (int m = 1; m <= 7; m++)
                        {
                            int expected = start + (int)Math.Round(m * sq);
                            if (expected < 1 || expected >= limit - 1) continue;
                            float best = Math.Max(proj[expected], Math.Max(proj[expected - 1], proj[expected + 1]));
                            if (best >= 0.18f)
                            {
                                matched++;
                                strength += best;
                            }
                        }
                        if (matched >= 5)
                        {
                            int clampedStart = Math.Clamp(start, 0, Math.Max(0, limit - size));
                            output.Add((clampedStart, size, matched + strength));
                        }
                    }
                }
            }
        }
    }

    private static List<(int X0, int Size, double Score)> DeduplicateCandidates(
        List<(int X0, int Size, double Score)> raw,
        int tol,
        int limit)
    {
        var kept = new List<(int X0, int Size, double Score)>(limit);
        foreach (var c in raw.OrderByDescending(x => x.Score))
        {
            if (kept.All(k => Math.Abs(k.X0 - c.X0) > tol || Math.Abs(k.Size - c.Size) > tol * 2))
            {
                kept.Add(c);
                if (kept.Count >= limit) break;
            }
        }
        return kept;
    }

    private static double VerifyCheckerboardScore(byte[] rgb, int w, int h, int bx, int by, int bw, int bh, out string theme)
    {
        theme = "auto";
        if (bx < 0 || by < 0 || bx + bw > w || by + bh > h || bw < 48 || bh < 48) return 0;

        double sw = bw / 8.0;
        double sh = bh / 8.0;
        var sr = new int[64];
        var sg = new int[64];
        var sb = new int[64];
        var er = new List<int>(32);
        var eg = new List<int>(32);
        var eb = new List<int>(32);
        var or_ = new List<int>(32);
        var og = new List<int>(32);
        var ob = new List<int>(32);

        (double fx, double fy)[] ring = [(0.50, 0.10), (0.50, 0.90), (0.10, 0.50), (0.90, 0.50), (0.82, 0.15)];
        var tr = new int[5];
        var tg = new int[5];
        var tb = new int[5];

        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                int idx = r * 8 + c;
                double sx = bx + c * sw;
                double sy = by + r * sh;
                for (int p = 0; p < 5; p++)
                {
                    int px = Math.Clamp((int)Math.Round(sx + ring[p].fx * sw), 0, w - 1);
                    int py = Math.Clamp((int)Math.Round(sy + ring[p].fy * sh), 0, h - 1);
                    int di = (py * w + px) * 3;
                    tr[p] = rgb[di];
                    tg[p] = rgb[di + 1];
                    tb[p] = rgb[di + 2];
                }
                Array.Sort(tr); Array.Sort(tg); Array.Sort(tb);
                sr[idx] = tr[2]; sg[idx] = tg[2]; sb[idx] = tb[2];
                if ((r + c) % 2 == 0) { er.Add(tr[2]); eg.Add(tg[2]); eb.Add(tb[2]); }
                else { or_.Add(tr[2]); og.Add(tg[2]); ob.Add(tb[2]); }
            }
        }

        er.Sort(); eg.Sort(); eb.Sort();
        or_.Sort(); og.Sort(); ob.Sort();
        int m = er.Count / 2;
        int eR = er[m], eG = eg[m], eB = eb[m];
        int oR = or_[m], oG = og[m], oB = ob[m];

        int contrast = Math.Abs(eR - oR) + Math.Abs(eG - oG) + Math.Abs(eB - oB);
        if (contrast < 45) return 0;

        int match = 0;
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                int idx = r * 8 + c;
                bool isEven = (r + c) % 2 == 0;
                int expR = isEven ? eR : oR, expG = isEven ? eG : oG, expB = isEven ? eB : oB;
                int oppR = isEven ? oR : eR, oppG = isEven ? oG : eG, oppB = isEven ? oB : eB;
                int dExp = Math.Abs(sr[idx] - expR) + Math.Abs(sg[idx] - expG) + Math.Abs(sb[idx] - expB);
                int dOpp = Math.Abs(sr[idx] - oppR) + Math.Abs(sg[idx] - oppG) + Math.Abs(sb[idx] - oppB);
                if (dExp <= 48 && dExp + 18 < dOpp)
                    match++;
            }
        }

        double frac = match / 64.0;
        if (frac < 0.72) return 0;

        // Small penalty if immediate strip outside board continues the same alternating pattern (avoids cropped sub-grids!)
        double borderPenalty = 0;
        int halfSq = Math.Max(4, (int)Math.Round(sw * 0.5));
        if (bx >= halfSq + 2)
        {
            int outsideMatches = 0;
            for (int r = 0; r < 8; r++)
            {
                int py = Math.Clamp((int)Math.Round(by + (r + 0.5) * sh), 0, h - 1);
                int px = Math.Clamp(bx - halfSq, 0, w - 1);
                int di = (py * w + px) * 3;
                bool expectOdd = r % 2 == 0; // opposite of col 0!
                int d = Math.Abs(rgb[di] - (expectOdd ? oR : eR)) + Math.Abs(rgb[di + 1] - (expectOdd ? oG : eG)) + Math.Abs(rgb[di + 2] - (expectOdd ? oB : eB));
                if (d <= 28) outsideMatches++;
            }
            if (outsideMatches >= 6) borderPenalty += 0.28;
        }
        if (bx + bw + halfSq + 2 < w)
        {
            int outsideMatches = 0;
            for (int r = 0; r < 8; r++)
            {
                int py = Math.Clamp((int)Math.Round(by + (r + 0.5) * sh), 0, h - 1);
                int px = Math.Clamp(bx + bw + halfSq, 0, w - 1);
                int di = (py * w + px) * 3;
                bool expectEven = r % 2 == 0; // opposite of col 7!
                int d = Math.Abs(rgb[di] - (expectEven ? eR : oR)) + Math.Abs(rgb[di + 1] - (expectEven ? eG : oG)) + Math.Abs(rgb[di + 2] - (expectEven ? eB : oB));
                if (d <= 28) outsideMatches++;
            }
            if (outsideMatches >= 6) borderPenalty += 0.28;
        }

        theme = oG > oR + 12 && oG > oB + 12 ? "green"
            : oB > oR + 12 && oB > oG ? "blue"
            : oR > oB + 25 ? "wood"
            : "neutral";
        return Math.Max(0, frac - borderPenalty) + Math.Min(0.08, contrast / 4000.0);
    }

    private static ScreenRect RefineBoardEdgesFullRes(CapturedFrame frame, int x0, int y0, int bw, int bh, int searchRadius)
    {
        int w = frame.Width, h = frame.Height;
        double sw = bw / 8.0;
        double sh = bh / 8.0;

        // Collect the 7 interior vertical line peak offsets
        var vOffsets = new List<int>(7);
        for (int k = 1; k <= 7; k++)
        {
            int cx = x0 + (int)Math.Round(k * sw);
            int bestX = cx;
            long bestScore = -1;
            for (int dx = -searchRadius; dx <= searchRadius; dx++)
            {
                int tx = cx + dx;
                if (tx < 2 || tx >= w - 2) continue;
                long s = 0;
                for (int y = Math.Max(0, y0); y < Math.Min(h, y0 + bh); y += 3)
                {
                    int offL = y * frame.Stride + (tx - 1) * 4;
                    int offR = y * frame.Stride + (tx + 1) * 4;
                    s += Math.Abs(frame.BgraPixels[offR + 2] - frame.BgraPixels[offL + 2]) +
                         Math.Abs(frame.BgraPixels[offR + 1] - frame.BgraPixels[offL + 1]) +
                         Math.Abs(frame.BgraPixels[offR] - frame.BgraPixels[offL]);
                }
                if (s > bestScore) { bestScore = s; bestX = tx; }
            }
            vOffsets.Add(bestX);
        }

        // Collect the 7 interior horizontal line peak offsets
        var hOffsets = new List<int>(7);
        for (int k = 1; k <= 7; k++)
        {
            int cy = y0 + (int)Math.Round(k * sh);
            int bestY = cy;
            long bestScore = -1;
            for (int dy = -searchRadius; dy <= searchRadius; dy++)
            {
                int ty = cy + dy;
                if (ty < 2 || ty >= h - 2) continue;
                long s = 0;
                int rowU = (ty - 1) * frame.Stride;
                int rowD = (ty + 1) * frame.Stride;
                for (int x = Math.Max(0, x0); x < Math.Min(w, x0 + bw); x += 3)
                {
                    int px = x * 4;
                    s += Math.Abs(frame.BgraPixels[rowD + px + 2] - frame.BgraPixels[rowU + px + 2]) +
                         Math.Abs(frame.BgraPixels[rowD + px + 1] - frame.BgraPixels[rowU + px + 1]) +
                         Math.Abs(frame.BgraPixels[rowD + px] - frame.BgraPixels[rowU + px]);
                }
                if (s > bestScore) { bestScore = s; bestY = ty; }
            }
            hOffsets.Add(bestY);
        }

        // Linear fit on k = 1..7 => exact board origin & square size!
        (double vxStart, double vxStep) = FitGridLine(vOffsets);
        (double vyStart, double vyStep) = FitGridLine(hOffsets);
        int rx0 = Math.Clamp((int)Math.Round(vxStart), 0, Math.Max(0, w - 64));
        int ry0 = Math.Clamp((int)Math.Round(vyStart), 0, Math.Max(0, h - 64));
        int rw = Math.Clamp((int)Math.Round(vxStep * 8.0), 64, w - rx0);
        int rh = Math.Clamp((int)Math.Round(vyStep * 8.0), 64, h - ry0);
        return new ScreenRect(rx0, ry0, rw, rh);
    }

    private static (double Start, double Step) FitGridLine(IReadOnlyList<int> interiorCoords)
    {
        // Ordinary least squares for coord[i] = start + (i + 1) * step, i = 0..6
        double n = interiorCoords.Count;
        double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0;
        for (int i = 0; i < interiorCoords.Count; i++)
        {
            double x = i + 1;
            double y = interiorCoords[i];
            sumX += x; sumY += y; sumXX += x * x; sumXY += x * y;
        }
        double denom = n * sumXX - sumX * sumX;
        if (Math.Abs(denom) < 1e-6) return (0, 0);
        double step = (n * sumXY - sumX * sumY) / denom;
        double start = (sumY - step * sumX) / n;
        return (start, step);
    }

    private static double VerifyCheckerboardScoreFullRes(CapturedFrame frame, ScreenRect rect)
    {
        if (rect.Width < 64 || rect.Height < 64) return 0;
        double sw = rect.Width / 8.0;
        double sh = rect.Height / 8.0;
        var er = new List<int>(32); var eg = new List<int>(32); var eb = new List<int>(32);
        var or_ = new List<int>(32); var og = new List<int>(32); var ob = new List<int>(32);
        var cells = new (int R, int G, int B)[64];

        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                var col = SampleSquareRingRgb(frame,
                    rect.X + (int)Math.Round(c * sw),
                    rect.Y + (int)Math.Round(r * sh),
                    Math.Max(8, (int)Math.Round(sw)),
                    Math.Max(8, (int)Math.Round(sh)));
                cells[r * 8 + c] = col;
                if ((r + c) % 2 == 0) { er.Add(col.R); eg.Add(col.G); eb.Add(col.B); }
                else { or_.Add(col.R); og.Add(col.G); ob.Add(col.B); }
            }
        }
        er.Sort(); eg.Sort(); eb.Sort();
        or_.Sort(); og.Sort(); ob.Sort();
        int m = er.Count / 2;
        int eR = er[m], eG = eg[m], eB = eb[m];
        int oR = or_[m], oG = og[m], oB = ob[m];
        int contrast = Math.Abs(eR - oR) + Math.Abs(eG - oG) + Math.Abs(eB - oB);
        if (contrast < 45) return 0;

        int ok = 0;
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                var col = cells[r * 8 + c];
                bool even = (r + c) % 2 == 0;
                int dExp = Math.Abs(col.R - (even ? eR : oR)) + Math.Abs(col.G - (even ? eG : oG)) + Math.Abs(col.B - (even ? eB : oB));
                int dOpp = Math.Abs(col.R - (even ? oR : eR)) + Math.Abs(col.G - (even ? oG : eG)) + Math.Abs(col.B - (even ? oB : eB));
                if (dExp <= 48 && dExp + 18 < dOpp) ok++;
            }
        }
        return ok / 64.0;
    }

    [GeneratedRegex(@"(?i)\b(?<from>[a-h][1-8])\s*(?:->|to|[-x×:]|\s)?\s*(?<to>[a-h][1-8])(?:\s*=?\s*(?<promo>[qrbn]))?\b")]
    private static partial Regex UciMoveRegex();
}
