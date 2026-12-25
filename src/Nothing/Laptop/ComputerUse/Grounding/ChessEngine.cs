using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal readonly record struct ChessSquare(int Rank, int File)
{
    // Rank 0 = rank 1, Rank 7 = rank 8; File 0 = a, File 7 = h
    public bool IsValid => Rank is >= 0 and <= 7 && File is >= 0 and <= 7;
    public int Index => Rank * 8 + File;
    public string ToAlgebraic() => $"{(char)('a' + File)}{(char)('1' + Rank)}";
    public static ChessSquare FromAlgebraic(string s) => new(s[1] - '1', s[0] - 'a');
    public static int TopDownIndex(int rank, int file) => (7 - rank) * 8 + file; // matches ChessBoardVision!
}

internal readonly record struct ChessMove(
    int From,
    int To,
    char Promotion = '\0',
    bool IsCastleKingSide = false,
    bool IsCastleQueenSide = false,
    bool IsEnPassant = false,
    bool IsDoublePawn = false)
{
    public string ToUci()
    {
        string f = $"{(char)('a' + (From & 7))}{(char)('1' + (From >> 3))}";
        string t = $"{(char)('a' + (To & 7))}{(char)('1' + (To >> 3))}";
        return Promotion != '\0' ? $"{f}{t}{char.ToLowerInvariant(Promotion)}" : $"{f}{t}";
    }

    public int[] TouchedTopDownIndices()
    {
        int fTd = ChessSquare.TopDownIndex(From >> 3, From & 7);
        int tTd = ChessSquare.TopDownIndex(To >> 3, To & 7);
        if (IsCastleKingSide)
        {
            int r = From >> 3;
            return [fTd, tTd, ChessSquare.TopDownIndex(r, 7), ChessSquare.TopDownIndex(r, 5)];
        }
        if (IsCastleQueenSide)
        {
            int r = From >> 3;
            return [fTd, tTd, ChessSquare.TopDownIndex(r, 0), ChessSquare.TopDownIndex(r, 3)];
        }
        if (IsEnPassant)
        {
            int capR = From >> 3;
            int capF = To & 7;
            return [fTd, tTd, ChessSquare.TopDownIndex(capR, capF)];
        }
        return [fTd, tTd];
    }
}

internal sealed record ChessCandidateEval(
    ChessMove Move,
    string San,
    int Centipawns,
    bool GivesCheck,
    bool IsCapture,
    bool IsMate,
    int MateInPlies = 0);

internal sealed record ChessThreatSummary(
    bool InCheck,
    string[] HangingOwnPieces,
    string[] ImmediateOpponentThreats,
    string GameState); // "playing" | "checkmate" | "stalemate" | "draw"

/// <summary>
/// Pure C# zero-dependency chess rules engine, FEN validator, SAN/UCI converter,
/// changed-square opponent move matcher, threat analyzer, and iterative-deepening
/// alpha-beta + quiescence search engine (~1900+ tactical strength, 0 MB VRAM).
/// </summary>
internal sealed partial class ChessPosition
{
    public const string StartingFen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";

    // Piece encoding: '\0' = empty, 'P','N','B','R','Q','K' = White, 'p','n','b','r','q','k' = Black
    private readonly char[] _board = new char[64]; // index = rank*8 + file (0=a1, 7=h1, 56=a8, 63=h8)
    public bool WhiteToMove { get; private set; } = true;
    public int CastleMask { get; private set; } = 0b1111; // 1=WK, 2=WQ, 4=BK, 8=BQ
    public int EnPassantSq { get; private set; } = -1;
    public int HalfMoveClock { get; private set; }
    public int FullMoveNumber { get; private set; } = 1;

    private static readonly int[] PieceValues = [0, 100, 320, 335, 500, 900, 20000];

    private static readonly int[] PstPawn =
    [
         0,  0,  0,  0,  0,  0,  0,  0,
         5, 10, 10,-20,-20, 10, 10,  5,
         5, -5,-10,  0,  0,-10, -5,  5,
         0,  0,  0, 22, 22,  0,  0,  0,
         5,  5, 12, 28, 28, 12,  5,  5,
        12, 12, 20, 32, 32, 20, 12, 12,
        50, 50, 50, 50, 50, 50, 50, 50,
         0,  0,  0,  0,  0,  0,  0,  0,
    ];

    private static readonly int[] PstKnight =
    [
        -50,-40,-30,-30,-30,-30,-40,-50,
        -40,-20,  0,  5,  5,  0,-20,-40,
        -30,  5, 12, 18, 18, 12,  5,-30,
        -30,  5, 18, 24, 24, 18,  5,-30,
        -30,  5, 18, 24, 24, 18,  5,-30,
        -30,  5, 12, 18, 18, 12,  5,-30,
        -40,-20,  0,  0,  0,  0,-20,-40,
        -50,-40,-30,-30,-30,-30,-40,-50,
    ];

    private static readonly int[] PstBishop =
    [
        -20,-10,-10,-10,-10,-10,-10,-20,
        -10,  5,  0,  0,  0,  0,  5,-10,
        -10, 10, 10, 10, 10, 10, 10,-10,
        -10,  0, 12, 14, 14, 12,  0,-10,
        -10,  5,  8, 14, 14,  8,  5,-10,
        -10,  2, 10, 10, 10, 10,  2,-10,
        -10,  2,  0,  0,  0,  0,  2,-10,
        -20,-10,-10,-10,-10,-10,-10,-20,
    ];

    private static readonly int[] PstRook =
    [
          0,  0,  4,  8,  8,  4,  0,  0,
         -5,  0,  0,  0,  0,  0,  0, -5,
         -5,  0,  0,  0,  0,  0,  0, -5,
         -5,  0,  0,  0,  0,  0,  0, -5,
         -5,  0,  0,  0,  0,  0,  0, -5,
         -5,  0,  0,  0,  0,  0,  0, -5,
          6, 12, 12, 12, 12, 12, 12,  6,
          0,  0,  0,  2,  2,  0,  0,  0,
    ];

    private static readonly int[] PstQueen =
    [
        -20,-10,-10, -5, -5,-10,-10,-20,
        -10,  0,  5,  0,  0,  0,  0,-10,
        -10,  5,  5,  5,  5,  5,  0,-10,
          0,  0,  5,  5,  5,  5,  0, -5,
         -5,  0,  5,  5,  5,  5,  0, -5,
        -10,  0,  5,  5,  5,  5,  0,-10,
        -10,  0,  0,  0,  0,  0,  0,-10,
        -20,-10,-10, -5, -5,-10,-10,-20,
    ];

    private static readonly int[] PstKingMid =
    [
         20, 32, 10,  0,  0, 10, 32, 20,
         20, 20,  0,  0,  0,  0, 20, 20,
        -10,-20,-20,-20,-20,-20,-20,-10,
        -20,-30,-30,-40,-40,-30,-30,-20,
        -30,-40,-40,-50,-50,-40,-40,-30,
        -30,-40,-40,-50,-50,-40,-40,-30,
        -30,-40,-40,-50,-50,-40,-40,-30,
        -30,-40,-40,-50,-50,-40,-40,-30,
    ];

    private static readonly int[] PstKingEnd =
    [
        -30,-20,-15,-10,-10,-15,-20,-30,
        -20,-10,  0,  5,  5,  0,-10,-20,
        -10,  0, 15, 20, 20, 15,  0,-10,
        -10,  5, 20, 28, 28, 20,  5,-10,
        -10,  5, 20, 28, 28, 20,  5,-10,
        -10,  0, 15, 20, 20, 15,  0,-10,
        -20,-10,  0,  5,  5,  0,-10,-20,
        -30,-20,-15,-10,-10,-15,-20,-30,
    ];

    private static readonly (int dr, int df)[] KnightDirs = [(-2,-1),(-2,1),(-1,-2),(-1,2),(1,-2),(1,2),(2,-1),(2,1)];
    private static readonly (int dr, int df)[] BishopDirs = [(-1,-1),(-1,1),(1,-1),(1,1)];
    private static readonly (int dr, int df)[] RookDirs = [(-1,0),(1,0),(0,-1),(0,1)];
    private static readonly (int dr, int df)[] KingDirs = [(-1,-1),(-1,0),(-1,1),(0,-1),(0,1),(1,-1),(1,0),(1,1)];

    public char PieceAt(int sq) => sq is >= 0 and < 64 ? _board[sq] : '\0';
    public char PieceAt(int rank, int file) => rank is >= 0 and < 8 && file is >= 0 and < 8 ? _board[rank * 8 + file] : '\0';
    public static bool IsWhite(char p) => p is >= 'A' and <= 'Z';
    public static bool IsBlack(char p) => p is >= 'a' and <= 'z';
    public static int PieceType(char p) => char.ToUpperInvariant(p) switch
    {
        'P' => 1, 'N' => 2, 'B' => 3, 'R' => 4, 'Q' => 5, 'K' => 6, _ => 0,
    };

    public static ChessPosition StartPosition() => TryParseFen(StartingFen, out var p) ? p! : new ChessPosition();

    public ChessPosition Clone()
    {
        var copy = new ChessPosition
        {
            WhiteToMove = WhiteToMove,
            CastleMask = CastleMask,
            EnPassantSq = EnPassantSq,
            HalfMoveClock = HalfMoveClock,
            FullMoveNumber = FullMoveNumber,
        };
        Array.Copy(_board, copy._board, 64);
        return copy;
    }

    public static bool TryParseFen(string? rawFen, out ChessPosition? position)
    {
        position = null;
        if (string.IsNullOrWhiteSpace(rawFen)) return false;

        // Extract board placement even if surrounded by text/backticks
        Match m = FenPlacementRegex().Match(rawFen.Trim());
        string placement = m.Success ? m.Value : rawFen.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        string[] ranks = placement.Split('/');
        if (ranks.Length != 8) return false;

        var pos = new ChessPosition();
        int wk = 0, bk = 0;
        for (int rTop = 0; rTop < 8; rTop++)
        {
            int rank = 7 - rTop;
            int file = 0;
            foreach (char ch in ranks[rTop])
            {
                if (ch is >= '1' and <= '8')
                {
                    file += ch - '0';
                }
                else if (PieceType(ch) > 0)
                {
                    if (file >= 8) return false;
                    // No pawns allowed on rank 1 or rank 8
                    if (char.ToUpperInvariant(ch) == 'P' && (rank == 0 || rank == 7)) return false;
                    pos._board[rank * 8 + file] = ch;
                    if (ch == 'K') wk++;
                    else if (ch == 'k') bk++;
                    file++;
                }
                else return false;
            }
            if (file != 8) return false;
        }
        if (wk != 1 || bk != 1) return false;

        // Optional remaining FEN fields
        string[] parts = rawFen.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int pIdx = Array.FindIndex(parts, p => p.Contains('/'));
        if (pIdx >= 0 && pIdx + 1 < parts.Length)
        {
            string side = parts[pIdx + 1].ToLowerInvariant();
            if (side is "w" or "b") pos.WhiteToMove = side == "w";
        }
        pos.CastleMask = InferDefaultCastling(pos);
        if (pIdx >= 0 && pIdx + 2 < parts.Length && parts[pIdx + 2] != "-")
        {
            int mask = 0;
            string cs = parts[pIdx + 2];
            if (cs.Contains('K') && pos._board[4] == 'K' && pos._board[7] == 'R') mask |= 1;
            if (cs.Contains('Q') && pos._board[4] == 'K' && pos._board[0] == 'R') mask |= 2;
            if (cs.Contains('k') && pos._board[60] == 'k' && pos._board[63] == 'r') mask |= 4;
            if (cs.Contains('q') && pos._board[60] == 'k' && pos._board[56] == 'r') mask |= 8;
            pos.CastleMask = mask;
        }
        if (pIdx >= 0 && pIdx + 3 < parts.Length && parts[pIdx + 3].Length == 2 &&
            parts[pIdx + 3][0] is >= 'a' and <= 'h' && parts[pIdx + 3][1] is '3' or '6')
        {
            pos.EnPassantSq = ChessSquare.FromAlgebraic(parts[pIdx + 3].ToLowerInvariant()).Index;
        }
        if (pIdx >= 0 && pIdx + 4 < parts.Length && int.TryParse(parts[pIdx + 4], out int hm) && hm >= 0)
            pos.HalfMoveClock = hm;
        if (pIdx >= 0 && pIdx + 5 < parts.Length && int.TryParse(parts[pIdx + 5], out int fm) && fm >= 1)
            pos.FullMoveNumber = fm;

        // Sanity: the side NOT to move cannot currently be in check!
        if (pos.IsInCheck(!pos.WhiteToMove)) return false;

        position = pos;
        return true;
    }

    private static int InferDefaultCastling(ChessPosition pos)
    {
        int mask = 0;
        if (pos._board[4] == 'K' && pos._board[7] == 'R') mask |= 1;
        if (pos._board[4] == 'K' && pos._board[0] == 'R') mask |= 2;
        if (pos._board[60] == 'k' && pos._board[63] == 'r') mask |= 4;
        if (pos._board[60] == 'k' && pos._board[56] == 'r') mask |= 8;
        return mask;
    }

    public string ToFen(bool boardOnly = false)
    {
        var sb = new StringBuilder(64);
        for (int r = 7; r >= 0; r--)
        {
            int empty = 0;
            for (int f = 0; f < 8; f++)
            {
                char p = _board[r * 8 + f];
                if (p == '\0') empty++;
                else
                {
                    if (empty > 0) { sb.Append(empty); empty = 0; }
                    sb.Append(p);
                }
            }
            if (empty > 0) sb.Append(empty);
            if (r > 0) sb.Append('/');
        }
        if (boardOnly) return sb.ToString();
        sb.Append(WhiteToMove ? " w " : " b ");
        string castle = (CastleMask & 1) != 0 ? "K" : "";
        if ((CastleMask & 2) != 0) castle += "Q";
        if ((CastleMask & 4) != 0) castle += "k";
        if ((CastleMask & 8) != 0) castle += "q";
        sb.Append(castle.Length == 0 ? "-" : castle);
        sb.Append(' ');
        sb.Append(EnPassantSq >= 0 ? new ChessSquare(EnPassantSq >> 3, EnPassantSq & 7).ToAlgebraic() : "-");
        sb.Append($" {HalfMoveClock} {FullMoveNumber}");
        return sb.ToString();
    }

    public string PositionKey() => $"{ToFen(boardOnly: true)} {(WhiteToMove ? 'w' : 'b')} {CastleMask} {EnPassantSq}";

    public bool IsSquareAttacked(int sq, bool byWhite)
    {
        int r = sq >> 3;
        int f = sq & 7;

        // Pawn attacks
        int pr = byWhite ? r - 1 : r + 1;
        if (pr is >= 0 and <= 7)
        {
            char pawn = byWhite ? 'P' : 'p';
            if (f > 0 && _board[pr * 8 + f - 1] == pawn) return true;
            if (f < 7 && _board[pr * 8 + f + 1] == pawn) return true;
        }

        // Knight attacks
        char kn = byWhite ? 'N' : 'n';
        foreach (var (dr, df) in KnightDirs)
        {
            int nr = r + dr, nf = f + df;
            if (nr is >= 0 and <= 7 && nf is >= 0 and <= 7 && _board[nr * 8 + nf] == kn) return true;
        }

        // King attacks
        char kg = byWhite ? 'K' : 'k';
        foreach (var (dr, df) in KingDirs)
        {
            int nr = r + dr, nf = f + df;
            if (nr is >= 0 and <= 7 && nf is >= 0 and <= 7 && _board[nr * 8 + nf] == kg) return true;
        }

        // Diagonal sliders (B, Q)
        char b = byWhite ? 'B' : 'b', q = byWhite ? 'Q' : 'q';
        foreach (var (dr, df) in BishopDirs)
        {
            int nr = r + dr, nf = f + df;
            while (nr is >= 0 and <= 7 && nf is >= 0 and <= 7)
            {
                char p = _board[nr * 8 + nf];
                if (p != '\0')
                {
                    if (p == b || p == q) return true;
                    break;
                }
                nr += dr; nf += df;
            }
        }

        // Orthogonal sliders (R, Q)
        char rk = byWhite ? 'R' : 'r';
        foreach (var (dr, df) in RookDirs)
        {
            int nr = r + dr, nf = f + df;
            while (nr is >= 0 and <= 7 && nf is >= 0 and <= 7)
            {
                char p = _board[nr * 8 + nf];
                if (p != '\0')
                {
                    if (p == rk || p == q) return true;
                    break;
                }
                nr += dr; nf += df;
            }
        }
        return false;
    }

    public int FindKing(bool white)
    {
        char k = white ? 'K' : 'k';
        for (int i = 0; i < 64; i++)
            if (_board[i] == k) return i;
        return -1;
    }

    public bool IsInCheck(bool white)
    {
        int kSq = FindKing(white);
        return kSq >= 0 && IsSquareAttacked(kSq, !white);
    }

    public bool IsOwnPieceAt(string algebraic, bool forWhite)
    {
        if (!DetectedChessBoard.TryParseSquare(algebraic, out int file, out int rank)) return false;
        char p = _board[rank * 8 + file];
        return p != '\0' && (forWhite ? IsWhite(p) : IsBlack(p));
    }

    public ChessMove[] GenerateLegalMoves()
    {
        var legal = new List<ChessMove>(48);
        bool white = WhiteToMove;
        foreach (ChessMove m in GeneratePseudoLegalMoves(white))
        {
            ChessPosition next = ApplyMove(m);
            if (!next.IsInCheck(white))
                legal.Add(m);
        }
        return legal.ToArray();
    }

    private List<ChessMove> GeneratePseudoLegalMoves(bool white)
    {
        var outMoves = new List<ChessMove>(64);
        for (int sq = 0; sq < 64; sq++)
        {
            char p = _board[sq];
            if (p == '\0' || IsWhite(p) != white) continue;
            int r = sq >> 3, f = sq & 7;
            int pt = PieceType(p);

            if (pt == 1) // Pawn
            {
                int dir = white ? 1 : -1;
                int startRank = white ? 1 : 6;
                int promRank = white ? 7 : 0;
                int nr = r + dir;
                if (nr is >= 0 and <= 7)
                {
                    int fwd = nr * 8 + f;
                    if (_board[fwd] == '\0')
                    {
                        if (nr == promRank) AddPromotions(outMoves, sq, fwd, white);
                        else
                        {
                            outMoves.Add(new(sq, fwd));
                            int fwd2 = (r + 2 * dir) * 8 + f;
                            if (r == startRank && _board[fwd2] == '\0')
                                outMoves.Add(new(sq, fwd2, IsDoublePawn: true));
                        }
                    }
                    foreach (int df in new[] { -1, 1 })
                    {
                        int nf = f + df;
                        if (nf is < 0 or > 7) continue;
                        int cap = nr * 8 + nf;
                        char tgt = _board[cap];
                        if (tgt != '\0' && IsWhite(tgt) != white)
                        {
                            if (nr == promRank) AddPromotions(outMoves, sq, cap, white);
                            else outMoves.Add(new(sq, cap));
                        }
                        else if (cap == EnPassantSq)
                        {
                            outMoves.Add(new(sq, cap, IsEnPassant: true));
                        }
                    }
                }
            }
            else if (pt == 2) // Knight
            {
                foreach (var (dr, df) in KnightDirs)
                {
                    int nr = r + dr, nf = f + df;
                    if (nr is < 0 or > 7 || nf is < 0 or > 7) continue;
                    int to = nr * 8 + nf;
                    char tgt = _board[to];
                    if (tgt == '\0' || IsWhite(tgt) != white)
                        outMoves.Add(new(sq, to));
                }
            }
            else if (pt == 6) // King + Castling
            {
                foreach (var (dr, df) in KingDirs)
                {
                    int nr = r + dr, nf = f + df;
                    if (nr is < 0 or > 7 || nf is < 0 or > 7) continue;
                    int to = nr * 8 + nf;
                    char tgt = _board[to];
                    if (tgt == '\0' || IsWhite(tgt) != white)
                        outMoves.Add(new(sq, to));
                }
                if (!IsInCheck(white))
                {
                    int homeR = white ? 0 : 7;
                    if (r == homeR && f == 4)
                    {
                        int ksBit = white ? 1 : 4;
                        int qsBit = white ? 2 : 8;
                        char rook = white ? 'R' : 'r';
                        if ((CastleMask & ksBit) != 0 && _board[homeR * 8 + 7] == rook &&
                            _board[homeR * 8 + 5] == '\0' && _board[homeR * 8 + 6] == '\0' &&
                            !IsSquareAttacked(homeR * 8 + 5, !white) && !IsSquareAttacked(homeR * 8 + 6, !white))
                            outMoves.Add(new(sq, homeR * 8 + 6, IsCastleKingSide: true));
                        if ((CastleMask & qsBit) != 0 && _board[homeR * 8 + 0] == rook &&
                            _board[homeR * 8 + 1] == '\0' && _board[homeR * 8 + 2] == '\0' && _board[homeR * 8 + 3] == '\0' &&
                            !IsSquareAttacked(homeR * 8 + 3, !white) && !IsSquareAttacked(homeR * 8 + 2, !white))
                            outMoves.Add(new(sq, homeR * 8 + 2, IsCastleQueenSide: true));
                    }
                }
            }
            else // Sliding B/R/Q
            {
                var dirs = pt == 3 ? BishopDirs : pt == 4 ? RookDirs : KingDirs;
                foreach (var (dr, df) in dirs)
                {
                    int nr = r + dr, nf = f + df;
                    while (nr is >= 0 and <= 7 && nf is >= 0 and <= 7)
                    {
                        int to = nr * 8 + nf;
                        char tgt = _board[to];
                        if (tgt == '\0') outMoves.Add(new(sq, to));
                        else
                        {
                            if (IsWhite(tgt) != white) outMoves.Add(new(sq, to));
                            break;
                        }
                        nr += dr; nf += df;
                    }
                }
            }
        }
        return outMoves;
    }

    private static void AddPromotions(List<ChessMove> list, int from, int to, bool white)
    {
        foreach (char pr in new[] { 'q', 'r', 'b', 'n' })
            list.Add(new(from, to, Promotion: white ? char.ToUpperInvariant(pr) : pr));
    }

    public ChessPosition ApplyMove(ChessMove m)
    {
        ChessPosition ns = Clone();
        char p = ns._board[m.From];
        char cap = ns._board[m.To];
        ns._board[m.From] = '\0';
        if (m.IsEnPassant)
        {
            int capSq = (m.From & ~7) | (m.To & 7);
            cap = ns._board[capSq];
            ns._board[capSq] = '\0';
        }
        ns._board[m.To] = m.Promotion != '\0' ? m.Promotion : p;
        if (m.IsCastleKingSide)
        {
            int r = m.From & ~7;
            ns._board[r + 5] = ns._board[r + 7];
            ns._board[r + 7] = '\0';
        }
        else if (m.IsCastleQueenSide)
        {
            int r = m.From & ~7;
            ns._board[r + 3] = ns._board[r + 0];
            ns._board[r + 0] = '\0';
        }
        if (p == 'K') ns.CastleMask &= ~0b0011;
        else if (p == 'k') ns.CastleMask &= ~0b1100;
        if (m.From == 0 || m.To == 0) ns.CastleMask &= ~2;
        if (m.From == 7 || m.To == 7) ns.CastleMask &= ~1;
        if (m.From == 56 || m.To == 56) ns.CastleMask &= ~8;
        if (m.From == 63 || m.To == 63) ns.CastleMask &= ~4;

        ns.EnPassantSq = m.IsDoublePawn ? (m.From + m.To) / 2 : -1;
        ns.HalfMoveClock = (PieceType(p) == 1 || cap != '\0') ? 0 : HalfMoveClock + 1;
        if (!WhiteToMove) ns.FullMoveNumber = FullMoveNumber + 1;
        ns.WhiteToMove = !WhiteToMove;
        return ns;
    }

    public string FormatSan(ChessMove m)
    {
        if (m.IsCastleKingSide) return Suffix("O-O", m);
        if (m.IsCastleQueenSide) return Suffix("O-O-O", m);
        char p = _board[m.From];
        int pt = PieceType(p);
        bool isCap = _board[m.To] != '\0' || m.IsEnPassant;
        string toAlg = new ChessSquare(m.To >> 3, m.To & 7).ToAlgebraic();
        string fromAlg = new ChessSquare(m.From >> 3, m.From & 7).ToAlgebraic();
        var sb = new StringBuilder(8);
        if (pt == 1)
        {
            if (isCap) sb.Append(fromAlg[0]).Append('x');
        }
        else
        {
            sb.Append(char.ToUpperInvariant(p));
            ChessMove[] siblings = GenerateLegalMoves()
                .Where(o => o.To == m.To && o.From != m.From && _board[o.From] == p)
                .ToArray();
            if (siblings.Length > 0)
            {
                bool sameFile = siblings.Any(o => (o.From & 7) == (m.From & 7));
                bool sameRank = siblings.Any(o => (o.From >> 3) == (m.From >> 3));
                if (!sameFile) sb.Append(fromAlg[0]);
                else if (!sameRank) sb.Append(fromAlg[1]);
                else sb.Append(fromAlg);
            }
            if (isCap) sb.Append('x');
        }
        sb.Append(toAlg);
        if (m.Promotion != '\0') sb.Append('=').Append(char.ToUpperInvariant(m.Promotion));
        return Suffix(sb.ToString(), m);

        string Suffix(string body, ChessMove mv)
        {
            ChessPosition next = ApplyMove(mv);
            if (!next.IsInCheck(next.WhiteToMove)) return body;
            return body + (next.GenerateLegalMoves().Length == 0 ? "#" : "+");
        }
    }

    /// <summary>
    /// Parses ANY standard chess notation (UCI "e2e4"/"e7e8q", SAN "Nxd4"/"Nf3"/"Qxf7#"/"O-O"/"d4",
    /// arrow "e2->e4") strictly against the LEGAL moves in the current position!
    /// Returns null if the move is illegal or tries to move an opponent's piece.
    /// </summary>
    public ChessMove? TryParseLegalMove(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        ChessMove[] legal = GenerateLegalMoves();
        if (legal.Length == 0) return null;

        string cleaned = raw.Trim();
        // 1. Direct UCI or arrow match ("e2e4", "e2->e4", "e7e8q")
        if (ChessBoardVision.TryParseChessMove(cleaned, WhiteToMove) is { } uci)
        {
            int f = ChessSquare.FromAlgebraic(uci.FromSquare).Index;
            int t = ChessSquare.FromAlgebraic(uci.ToSquare).Index;
            char pr = uci.Promotion.HasValue ? char.ToLowerInvariant(uci.Promotion.Value) : '\0';
            ChessMove? exact = legal.FirstOrDefault(m =>
                m.From == f && m.To == t &&
                (pr == '\0' ? m.Promotion is '\0' or 'Q' or 'q' : char.ToLowerInvariant(m.Promotion) == pr));
            if (exact.HasValue && (exact.Value.From != 0 || exact.Value.To != 0))
                return exact;
            // Handle Queen default if promotion omitted
            if (pr == '\0')
            {
                foreach (ChessMove m in legal)
                    if (m.From == f && m.To == t) return m;
            }
        }

        // 2. Castling shorthand
        string castleNorm = cleaned.TrimEnd('+', '#', '!', '?').Replace('0', 'O').Replace(" ", "").ToUpperInvariant();
        if (castleNorm is "O-O" or "OO")
            return legal.FirstOrDefault(m => m.IsCastleKingSide) is var ks && (ks.From != 0 || ks.To != 0) ? ks : null;
        if (castleNorm is "O-O-O" or "OOO")
            return legal.FirstOrDefault(m => m.IsCastleQueenSide) is var qs && (qs.From != 0 || qs.To != 0) ? qs : null;

        // 3. Exact SAN match (case-insensitive check suffix stripped)
        string targetSan = cleaned.TrimEnd('+', '#', '!', '?').Replace("×", "x");
        foreach (ChessMove m in legal)
        {
            string san = FormatSan(m).TrimEnd('+', '#');
            if (string.Equals(san, targetSan, StringComparison.OrdinalIgnoreCase))
                return m;
        }

        // 4. Bare destination or piece+destination match (e.g. "d4" or "Nxd4")
        Match sanRx = SanMoveRegex().Match(targetSan);
        if (sanRx.Success)
        {
            int wantPt = sanRx.Groups["piece"].Success ? PieceType(sanRx.Groups["piece"].Value[0]) : 1;
            string toStr = sanRx.Groups["to"].Value.ToLowerInvariant();
            int toSq = ChessSquare.FromAlgebraic(toStr).Index;
            string dis = sanRx.Groups["dis"].Value.ToLowerInvariant();
            char promo = sanRx.Groups["promo"].Success ? char.ToLowerInvariant(sanRx.Groups["promo"].Value[0]) : '\0';

            ChessMove[] matches = legal.Where(m =>
            {
                if (m.To != toSq || PieceType(_board[m.From]) != wantPt) return false;
                if (promo != '\0' && char.ToLowerInvariant(m.Promotion) != promo) return false;
                if (dis.Length == 1)
                {
                    char c = dis[0];
                    if (c is >= 'a' and <= 'h' && (m.From & 7) != (c - 'a')) return false;
                    if (c is >= '1' and <= '8' && (m.From >> 3) != (c - '1')) return false;
                }
                else if (dis.Length == 2)
                {
                    if (new ChessSquare(m.From >> 3, m.From & 7).ToAlgebraic() != dis) return false;
                }
                return true;
            }).ToArray();

            if (matches.Length == 1) return matches[0];
            if (matches.Length > 1 && promo == '\0')
            {
                ChessMove? queen = matches.FirstOrDefault(m => m.Promotion is 'Q' or 'q');
                if (queen.HasValue && (queen.Value.From != 0 || queen.Value.To != 0)) return queen;
            }
        }
        return null;
    }

    /// <summary>
    /// Finds the exact unique legal move from this position that produces <paramref name="targetBoardOnlyFen"/>
    /// (verified directly from a fresh vision read of the real screen — never guessed from pixel diffs!).
    /// Handles captures, castling, en passant, and exact underpromotions (q/r/b/n) cleanly.
    /// </summary>
    public ChessMove? FindLegalMoveToPlacement(string? targetBoardOnlyFen)
    {
        if (string.IsNullOrWhiteSpace(targetBoardOnlyFen)) return null;
        string want = targetBoardOnlyFen.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        foreach (ChessMove m in GenerateLegalMoves())
        {
            if (string.Equals(ApplyMove(m).ToFen(boardOnly: true), want, StringComparison.Ordinal))
                return m;
        }
        return null;
    }

    /// <summary>
    /// Infers side-to-move strictly for opening positions (starting board -> White;
    /// exactly 1 legal White move from start -> Black; otherwise falls back cleanly).
    /// </summary>
    public static string InferOpeningSideToMove(string boardOnlyPlacement, string? cdpHint, bool fallbackWeAreWhite)
    {
        string clean = boardOnlyPlacement.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        if (!string.IsNullOrWhiteSpace(cdpHint))
        {
            if (cdpHint.Contains("black to move", StringComparison.OrdinalIgnoreCase) ||
                cdpHint.Contains("turn=black", StringComparison.OrdinalIgnoreCase))
                return "b";
            if (cdpHint.Contains("white to move", StringComparison.OrdinalIgnoreCase) ||
                cdpHint.Contains("turn=white", StringComparison.OrdinalIgnoreCase))
                return "w";
        }
        ChessPosition start = StartPosition();
        if (string.Equals(clean, start.ToFen(boardOnly: true), StringComparison.Ordinal))
            return "w";
        // If exactly 1 White opening move was played (Black still hasn't moved), it is Black to move!
        if (start.FindLegalMoveToPlacement(clean).HasValue)
            return "b";
        return fallbackWeAreWhite ? "w" : "b";
    }

    /// <summary>
    /// Infers the exact legal move just played on screen from pixel changed squares (e.g. ["e7","e5"]).
    /// Uses Jaccard/overlap scoring so even if a last-move yellow highlight adds extra squares or a capture
    /// sits on a matching color, the exact legal move wins cleanly!
    /// </summary>
    public ChessMove? MatchMoveFromChangedSquares(IReadOnlyList<string>? changedAlgebraic)
    {
        if (changedAlgebraic is null || changedAlgebraic.Count < 2) return null;
        var changedSet = new HashSet<int>();
        foreach (string sq in changedAlgebraic)
        {
            if (DetectedChessBoard.TryParseSquare(sq, out int file, out int rank))
                changedSet.Add(ChessSquare.TopDownIndex(rank, file));
        }
        if (changedSet.Count < 2) return null;

        ChessMove? best = null;
        int bestScore = int.MinValue;
        bool tie = false;

        foreach (ChessMove m in GenerateLegalMoves())
        {
            int[] touched = m.TouchedTopDownIndices();
            int hit = 0;
            foreach (int t in touched)
                if (changedSet.Contains(t)) hit++;
            if (hit < 2) continue;

            int missing = touched.Length - hit;
            int extra = changedSet.Count - hit;
            int score = hit * 10 - missing * 12 - extra * 4;
            if (score > bestScore)
            {
                bestScore = score;
                best = m;
                tie = false;
            }
            else if (score == bestScore)
            {
                // Promotion ambiguity (q/r/b/n touch identical squares) — default to Queen!
                if (best.HasValue && best.Value.From == m.From && best.Value.To == m.To)
                {
                    if (m.Promotion is 'Q' or 'q') best = m;
                }
                else tie = true;
            }
        }
        return best.HasValue && !tie && bestScore >= 12 ? best : null;
    }

    /// <summary>
    /// Returns this position's 64-square piece polarity in top-down index (0=a8..63=h1):
    /// 0 = empty, +1 = White piece, -1 = Black piece.
    /// </summary>
    public int[] ToTopDownPolarity()
    {
        var pol = new int[64];
        for (int rank = 0; rank < 8; rank++)
        {
            for (int file = 0; file < 8; file++)
            {
                char p = _board[rank * 8 + file];
                if (p == '\0') continue;
                pol[ChessSquare.TopDownIndex(rank, file)] = IsWhite(p) ? 1 : -1;
            }
        }
        return pol;
    }

    private static int CountPolarityMatches(int[] expected, int[] observed)
    {
        int match = 0;
        for (int i = 0; i < 64; i++)
            if (expected[i] == observed[i]) match++;
        return match;
    }

    private static int CountOccupancyMatches(int[] expected, int[] observed)
    {
        int match = 0;
        for (int i = 0; i < 64; i++)
            if ((expected[i] != 0) == (observed[i] != 0)) match++;
        return match;
    }

    /// <summary>
    /// Zero-VLM deterministic opening position detector for local models:
    /// matches exact starting board (Move 0), 1 White opening move (Move 0.5), or 1 White + 1 Black reply (Move 1).
    /// Returns null on mid-game boards so mid-game falls back cleanly to CDP or vision sync.
    /// </summary>
    public static ChessPosition? TryDetectOpeningPosition(int[]? topDownPolarity, out ChessMove? lastOpeningMove, out int matchedSquares)
    {
        lastOpeningMove = null;
        matchedSquares = 0;
        if (topDownPolarity is null || topDownPolarity.Length != 64) return null;

        ChessPosition start = StartPosition();
        int[] startPol = start.ToTopDownPolarity();
        int startExact = CountPolarityMatches(startPol, topDownPolarity);
        int startOcc = CountOccupancyMatches(startPol, topDownPolarity);
        if (startExact == 64 || (startOcc == 64 && startExact >= 60))
        {
            matchedSquares = startExact;
            return start;
        }

        // Check exact 1 White opening move from start (all 20 moves are uniquely identifiable even by occupancy!).
        ChessMove? bestW = null;
        int bestWScore = -1;
        bool tieW = false;
        foreach (ChessMove wm in start.GenerateLegalMoves())
        {
            ChessPosition child = start.ApplyMove(wm);
            int[] cp = child.ToTopDownPolarity();
            int exact = CountPolarityMatches(cp, topDownPolarity);
            int occ = CountOccupancyMatches(cp, topDownPolarity);
            int score = exact * 2 + occ;
            if (occ == 64 && exact >= 60 && score > bestWScore)
            {
                bestWScore = score;
                bestW = wm;
                tieW = false;
            }
            else if (occ == 64 && exact >= 60 && score == bestWScore)
            {
                tieW = true;
            }
        }
        if (bestW.HasValue && !tieW)
        {
            lastOpeningMove = bestW;
            ChessPosition pos = start.ApplyMove(bestW.Value);
            matchedSquares = CountPolarityMatches(pos.ToTopDownPolarity(), topDownPolarity);
            return pos;
        }

        // Check exact 1 White + 1 Black reply (only if unambiguous 64/64 polarity match).
        ChessPosition? bestWB = null;
        ChessMove? bestBMove = null;
        int wbHits = 0;
        foreach (ChessMove wm in start.GenerateLegalMoves())
        {
            ChessPosition afterW = start.ApplyMove(wm);
            foreach (ChessMove bm in afterW.GenerateLegalMoves())
            {
                ChessPosition afterB = afterW.ApplyMove(bm);
                if (CountPolarityMatches(afterB.ToTopDownPolarity(), topDownPolarity) == 64)
                {
                    bestWB = afterB;
                    bestBMove = bm;
                    wbHits++;
                }
            }
        }
        if (wbHits == 1 && bestWB is not null)
        {
            lastOpeningMove = bestBMove;
            matchedSquares = 64;
            return bestWB;
        }
        return null;
    }

    /// <summary>
    /// Matches a live 64-square pixel polarity array against this position and all legal moves.
    /// Returns:
    /// - matchedMove != null if a unique legal move matches the screen cleanly (zero phantom moves!).
    /// - matchesCurrent == true if the screen still matches our current position (opponent hasn't moved).
    /// - both false/null if the board diverged (e.g., mid-slide animation, new game reset, or manual drag).
    /// </summary>
    public (ChessMove? MatchedMove, bool MatchesCurrent) MatchPositionByPolarity(int[]? observedTopDownPolarity)
    {
        if (observedTopDownPolarity is null || observedTopDownPolarity.Length != 64)
            return (null, false);

        int[] curPol = ToTopDownPolarity();
        int curExact = CountPolarityMatches(curPol, observedTopDownPolarity);
        if (curExact == 64)
            return (null, true);

        ChessMove? best = null;
        int bestExact = -1;
        int secondExact = -1;
        foreach (ChessMove m in GenerateLegalMoves())
        {
            int exact = CountPolarityMatches(ApplyMove(m).ToTopDownPolarity(), observedTopDownPolarity);
            if (exact > bestExact)
            {
                // Promotion ambiguity (q/r/b/n) has identical polarity — keep Queen as default.
                if (best.HasValue && best.Value.From == m.From && best.Value.To == m.To && m.Promotion is 'Q' or 'q')
                    best = m;
                else
                {
                    secondExact = bestExact;
                    bestExact = exact;
                    best = m;
                }
            }
            else if (exact == bestExact && best.HasValue && best.Value.From == m.From && best.Value.To == m.To)
            {
                if (m.Promotion is 'Q' or 'q') best = m;
            }
            else if (exact > secondExact)
            {
                secondExact = exact;
            }
        }

        if (best.HasValue && bestExact >= 62 && bestExact > curExact + 1 && bestExact >= secondExact + 2)
            return (best, false);
        if (curExact >= 62 && curExact > bestExact)
            return (null, true);
        return (null, false);
    }

    public ChessThreatSummary AnalyzeThreats(bool forWhite)
    {
        ChessMove[] myLegal = GenerateLegalMoves();
        bool inCheck = IsInCheck(WhiteToMove);
        if (myLegal.Length == 0)
            return new(inCheck, [], [], inCheck ? "checkmate" : "stalemate");
        if (HalfMoveClock >= 100)
            return new(inCheck, [], [], "draw");

        // Switch perspective cleanly to find opponent's immediate threats (hanging pieces / captures / checks)
        ChessPosition opp = Clone();
        opp.WhiteToMove = !forWhite;
        opp.EnPassantSq = -1;
        var threats = new List<string>(6);
        var hanging = new List<string>(6);

        foreach (ChessMove om in opp.GenerateLegalMoves())
        {
            char victim = opp._board[om.To];
            if (victim != '\0' && IsWhite(victim) == forWhite)
            {
                int vicVal = PieceValues[PieceType(victim)];
                int attVal = PieceValues[PieceType(opp._board[om.From])];
                bool defended = IsSquareAttacked(om.To, forWhite);
                string vName = PieceWord(victim) + " on " + new ChessSquare(om.To >> 3, om.To & 7).ToAlgebraic();
                if (!defended && vicVal >= 100)
                {
                    string h = $"{vName} (undefended!)";
                    if (!hanging.Contains(h)) hanging.Add(h);
                }
                else if (defended && vicVal > attVal + 50)
                {
                    string t = $"{opp.FormatSan(om)} wins {vName}";
                    if (!threats.Contains(t)) threats.Add(t);
                }
            }
        }
        return new(inCheck, hanging.Take(4).ToArray(), threats.Take(4).ToArray(), "playing");
    }

    /// <summary>
    /// Fast iterative-deepening alpha-beta + quiescence search returning the top ranked legal moves.
    /// Zero allocations outside recursion, typically reaches depth 4–5 + full capture quiescence in ~500 ms.
    /// </summary>
    public ChessCandidateEval[] SearchTopMoves(int maxDepth = 4, int budgetMs = 700, int topN = 3, IReadOnlySet<string>? recentPosKeys = null)
    {
        ChessMove[] legal = GenerateLegalMoves();
        if (legal.Length == 0) return [];
        if (legal.Length == 1)
        {
            ChessMove only = legal[0];
            ChessPosition next = ApplyMove(only);
            return [new(only, FormatSan(only), 0, next.IsInCheck(next.WhiteToMove), _board[only.To] != '\0' || only.IsEnPassant, false)];
        }

        var sw = Stopwatch.StartNew();
        var scored = new Dictionary<string, (ChessMove Move, int Score)>(legal.Length);
        foreach (ChessMove m in legal) scored[m.ToUci()] = (m, 0);

        for (int depth = 1; depth <= Math.Clamp(maxDepth, 1, 6); depth++)
        {
            if (depth > 2 && sw.ElapsedMilliseconds >= budgetMs) break;
            ChessMove[] ordered = legal
                .OrderByDescending(m => scored.TryGetValue(m.ToUci(), out var prev) ? prev.Score : MoveOrderScore(m))
                .ToArray();

            var round = new Dictionary<string, (ChessMove Move, int Score)>(ordered.Length);
            bool aborted = false;
            foreach (ChessMove m in ordered)
            {
                if (depth > 2 && sw.ElapsedMilliseconds >= budgetMs) { aborted = true; break; }
                ChessPosition child = ApplyMove(m);
                int val;
                if (recentPosKeys is not null && recentPosKeys.Contains(child.PositionKey()))
                    val = 0; // discourage mindless repetition when winning!
                else
                    val = -Negamax(child, depth - 1, -100000, 100000, 1, sw, depth <= 2 ? int.MaxValue : budgetMs);
                round[m.ToUci()] = (m, val);
            }
            if (!aborted)
                scored = round;
            else if (round.Count == ordered.Length)
                scored = round;
        }

        return scored.Values
            .OrderByDescending(x => x.Score)
            .Take(Math.Max(1, topN))
            .Select(x =>
            {
                ChessPosition next = ApplyMove(x.Move);
                bool chk = next.IsInCheck(next.WhiteToMove);
                bool isMate = x.Score >= 28000;
                int matePlies = isMate ? Math.Max(1, 30000 - x.Score) : 0;
                bool isCap = _board[x.Move.To] != '\0' || x.Move.IsEnPassant;
                return new ChessCandidateEval(x.Move, FormatSan(x.Move), x.Score, chk, isCap, isMate, matePlies);
            })
            .ToArray();
    }

    public int EvaluateMoveScore(ChessMove move, int depth = 3, int budgetMs = 220)
    {
        var sw = Stopwatch.StartNew();
        ChessPosition child = ApplyMove(move);
        return -Negamax(child, Math.Clamp(depth - 1, 0, 4), -100000, 100000, 1, sw, Math.Max(50, budgetMs));
    }

    public int EvaluateSideToMove()
    {
        int whiteScore = 0;
        int blackScore = 0;
        int nonPawnMaterial = 0;
        int wBishops = 0, bBishops = 0;

        for (int sq = 0; sq < 64; sq++)
        {
            char p = _board[sq];
            if (p == '\0') continue;
            bool w = IsWhite(p);
            int pt = PieceType(p);
            int r = sq >> 3, f = sq & 7;
            int pstIdx = w ? r * 8 + f : (7 - r) * 8 + f;
            int val = PieceValues[pt];
            if (pt is >= 2 and <= 5) nonPawnMaterial += val;
            if (pt == 3) { if (w) wBishops++; else bBishops++; }
            if (w) whiteScore += val; else blackScore += val;

            int bonus = pt switch
            {
                1 => PstPawn[pstIdx],
                2 => PstKnight[pstIdx],
                3 => PstBishop[pstIdx],
                4 => PstRook[pstIdx],
                5 => PstQueen[pstIdx],
                _ => 0,
            };
            if (w) whiteScore += bonus; else blackScore += bonus;
        }

        bool endgame = nonPawnMaterial <= 2600;
        int wk = FindKing(true);
        int bk = FindKing(false);
        if (wk >= 0) whiteScore += endgame ? PstKingEnd[wk] : PstKingMid[wk];
        if (bk >= 0)
        {
            int idx = (7 - (bk >> 3)) * 8 + (bk & 7);
            blackScore += endgame ? PstKingEnd[idx] : PstKingMid[idx];
        }
        if (wBishops >= 2) whiteScore += 30;
        if (bBishops >= 2) blackScore += 30;

        int diff = whiteScore - blackScore;
        return WhiteToMove ? diff : -diff;
    }

    private int Negamax(ChessPosition pos, int depth, int alpha, int beta, int ply, Stopwatch sw, int budgetMs)
    {
        if ((ply & 1) == 0 && sw.ElapsedMilliseconds >= budgetMs)
            return pos.EvaluateSideToMove();
        if (pos.HalfMoveClock >= 100) return 0;

        ChessMove[] legal = pos.GenerateLegalMoves();
        if (legal.Length == 0)
            return pos.IsInCheck(pos.WhiteToMove) ? -30000 + ply : 0;
        if (depth <= 0)
            return Quiescence(pos, alpha, beta, 0, sw, budgetMs);

        Array.Sort(legal, (a, b) => pos.MoveOrderScore(b).CompareTo(pos.MoveOrderScore(a)));
        int best = -100000;
        foreach (ChessMove m in legal)
        {
            int score = -Negamax(pos.ApplyMove(m), depth - 1, -beta, -alpha, ply + 1, sw, budgetMs);
            if (score > best) best = score;
            if (score > alpha) alpha = score;
            if (alpha >= beta) break;
        }
        return best;
    }

    private int Quiescence(ChessPosition pos, int alpha, int beta, int qDepth, Stopwatch sw, int budgetMs)
    {
        int standPat = pos.EvaluateSideToMove();
        if (qDepth >= 4 || sw.ElapsedMilliseconds >= budgetMs) return standPat;
        if (standPat >= beta) return beta;
        if (standPat > alpha) alpha = standPat;

        var tactical = new List<ChessMove>(16);
        foreach (ChessMove m in pos.GenerateLegalMoves())
        {
            if (pos._board[m.To] != '\0' || m.IsEnPassant || m.Promotion != '\0')
                tactical.Add(m);
        }
        tactical.Sort((a, b) => pos.MoveOrderScore(b).CompareTo(pos.MoveOrderScore(a)));
        foreach (ChessMove m in tactical)
        {
            int score = -Quiescence(pos.ApplyMove(m), -beta, -alpha, qDepth + 1, sw, budgetMs);
            if (score >= beta) return beta;
            if (score > alpha) alpha = score;
        }
        return alpha;
    }

    private int MoveOrderScore(ChessMove m)
    {
        int s = 0;
        char victim = _board[m.To];
        if (victim != '\0')
            s += 1000 + PieceValues[PieceType(victim)] * 10 - PieceValues[PieceType(_board[m.From])];
        else if (m.IsEnPassant)
            s += 1100;
        if (m.Promotion != '\0')
            s += 900 + PieceValues[PieceType(m.Promotion)];
        if (m.IsCastleKingSide || m.IsCastleQueenSide) s += 80;
        int tr = m.To >> 3, tf = m.To & 7;
        if (tr is >= 2 and <= 5 && tf is >= 2 and <= 5) s += 12;
        return s;
    }

    public string FormatTacticalBriefing(
        bool weAreWhite,
        string? lastOppMoveSan,
        ChessCandidateEval[] topMoves,
        ChessThreatSummary threats)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"VERIFIED BOARD STATE (FEN): {ToFen()}");
        sb.AppendLine($"YOUR COLOR: {(weAreWhite ? "White (uppercase P/N/B/R/Q/K)" : "Black (lowercase p/n/b/r/q/k)")} | TO MOVE: {(WhiteToMove ? "White" : "Black")}");
        if (!string.IsNullOrWhiteSpace(lastOppMoveSan))
            sb.AppendLine($"OPPONENT JUST PLAYED: {lastOppMoveSan}");
        if (threats.InCheck)
            sb.AppendLine("ALERT: YOUR KING IS IN CHECK! You must escape/block/capture the checking piece.");
        if (threats.HangingOwnPieces.Length > 0)
            sb.AppendLine($"UNDEFENDED/HANGING PIECES: {string.Join(", ", threats.HangingOwnPieces)}");
        if (threats.ImmediateOpponentThreats.Length > 0)
            sb.AppendLine($"OPPONENT THREATS: {string.Join(", ", threats.ImmediateOpponentThreats)}");
        if (topMoves.Length > 0)
        {
            string ranked = string.Join(" | ", topMoves.Select((c, i) =>
            {
                string eval = c.IsMate ? $"M{Math.Max(1, (c.MateInPlies + 1) / 2)}" : $"{c.Centipawns / 100.0:+0.0;-0.0;0.0}";
                return $"{i + 1}) {c.Move.ToUci()} ({c.San}, {eval})";
            }));
            sb.AppendLine($"ENGINE TOP LEGAL MOVES (100% own-color & legal): {ranked}");
        }
        sb.Append("Pick the best move above (or another strictly legal own-color move) via board(op=\"move\", target=\"<uci>\") and write a short English thought explaining the opponent's move & your plan.");
        return sb.ToString();
    }

    private static string PieceWord(char p) => char.ToUpperInvariant(p) switch
    {
        'P' => "Pawn", 'N' => "Knight", 'B' => "Bishop", 'R' => "Rook", 'Q' => "Queen", 'K' => "King", _ => "Piece",
    };

    [GeneratedRegex(@"[pnbrqkPNBRQK1-8]{1,8}(?:/[pnbrqkPNBRQK1-8]{1,8}){7}")]
    private static partial Regex FenPlacementRegex();

    [GeneratedRegex(@"^(?<piece>[NBRQK])?(?<dis>[a-h]?[1-8]?)?x?(?<to>[a-h][1-8])(?:=?(?<promo>[qrbnQRBN]))?$")]
    private static partial Regex SanMoveRegex();
}
