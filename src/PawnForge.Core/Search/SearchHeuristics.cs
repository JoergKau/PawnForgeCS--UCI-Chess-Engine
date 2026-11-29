using System;
using System.Numerics;

namespace PawnForge.Core.Search;

/// <summary>
/// Static helpers updating the search heuristics tables (all per-thread,
/// living in ThreadData): killer moves, butterfly history, capture history
/// and continuation history.
///
/// HIST1 SCHEME : every update goes
/// through the GRAVITY formula h += u − h·|u|/MAX (the reference's bound-keeper,
///native constants), replacing the old plain
/// `+=` with a ±200,000 hard clamp. Bonuses/maluses are LINEAR in depth
/// (reference-style), not depth². The v1 LMR path consumes the combined quiet
/// score continuously via <see cref="LmrHistoryTerm1024"/> — sub-ply
/// granularity, bounded ±2.35 plies.
///
/// AGING IS KEPT (×7/8 per iteration, d ≥ 4): the initial plan to remove it
/// was reverted the same day — PF's history PERSISTS across searches and the
/// per-iteration aging is the saturation regulator (without it, tables ride
/// the gravity cap ±8033 within one long search and POISON the next one:
/// observed as a mate-in-4 battery flip to cp 1581 in the unit suite).
/// Gravity + aging has steady state h* = 7u·MAX/(MAX+7u) ≈ ±4108 (u = 1202) —
/// exactly the reference-magnitude band the LMR divisor (3419) is tuned for.
/// the reference himself ships without aging, but his per-move searches are short;
/// PF's persistent-history design needs the regulator.
/// </summary>
public static class SearchHeuristics
{
    // ── HIST1 per-table scale constants (reference-tuned starting values) ──
    public const int ButterflyMax = 8033;
    public const int ContMax = 8003;
    public const int CaptureMax = 8488;

    public const int ButterflyBonusScale = 207, ButterflyBonusMax = 1202;
    public const int ButterflyMalusScale = 200, ButterflyMalusMax = 1255;
    public const int ContBonusScale = 204, ContBonusMax = 1229;
    public const int ContMalusScale = 205, ContMalusMax = 1067;
    public const int CaptureBonusScale = 192, CaptureBonusMax = 1250;
    public const int CaptureMalusScale = 211, CaptureMalusMax = 1185;

    // ── LMR history term (HIST1): continuous, clamped, in 1024ths ──
    public const int LmrHistoryClamp = 8033;   // = ButterflyMax; combined quiet score is clamped here
    public const int LmrQuietHistoryDiv = 3419; // tunable weight, in 1024ths
    public const int LmrNoisyHistoryDiv = 3257; // tunable weight, in 1024ths (unused in v1: LMR quiets only)
    public const int LmrUnit = 1024;

    /// <summary>
    /// Gravity update: h += u − h·|u|/MAX. For |h| &lt; MAX and |u| ≤ MAX the
    /// result stays within (−MAX, MAX) — no explicit clamp needed (and none
    /// allowed: the asymptote IS the bound-keeper).
    /// </summary>
    public static int Gravity(int h, int update, int max)
        => h + update - (int)((long)h * Math.Abs(update) / max);

    /// <summary>
    /// LMR history term (HIST1): clamped continuous contribution in 1024ths of
    /// a ply. Max magnitude 8033/3258·1024 ≈ 2524 (= 2.47 plies) — bounded by
    /// construction, unlike the old unclamped `history/8192` whole-ply term
    /// that could reach ±24 plies at the old table cap.
    ///
    /// `precise` selects the multiply-before-divide
    /// form `(long)h · 1024 / divisor` instead of `h / divisor · 1024`. The legacy form
    /// truncates every |h| &lt; divisor to ZERO (so most ordinary history scores contribute
    /// nothing); the precise form keeps the sub-ply fraction, 1024× finer modulation. Only
    /// the v1 LMR call site uses the flag; the v2 block keeps the reference's own divide-first shape.
    /// </summary>
    public static int LmrHistoryTerm1024(int combinedHist, bool quiet, bool precise = false)
    {
        int h = combinedHist;
        if (h > LmrHistoryClamp) h = LmrHistoryClamp;
        else if (h < -LmrHistoryClamp) h = -LmrHistoryClamp;
        int divisor = quiet ? LmrQuietHistoryDiv : LmrNoisyHistoryDiv;
        return precise
            ? (int)((long)h * LmrUnit / divisor)
            : h / divisor * LmrUnit;
    }

    /// <summary>
    /// Updates the killer moves table for a given ply.
    /// Killers are quiet moves that caused a beta cutoff and are tried early in sibling nodes.
    /// </summary>
    public static void UpdateKillers(Move[][] killers, Move m, int ply)
    {
        if (ply >= 256) return;
        var k = killers[ply];
        if (!m.Equals(k[0]))
        {
            // Shift killers down
            k[3] = k[2];
            k[2] = k[1];
            k[1] = k[0];
            k[0] = m;
        }
    }

    /// <summary>
    /// HIST1 butterfly history (gravity-bounded ±8033): linear bonus for the
    /// cutoff move, linear malus for the failed-low quiets.
    /// </summary>
    public static void UpdateHistory(ThreadData td, int side, Move m, int depth, ReadOnlySpan<Move> badMoves)
    {
        short[] table = td.ButterflyHistory;
        int u = Math.Min(ButterflyBonusScale * depth, ButterflyBonusMax);
        ref short h = ref table[ButterflyIndex(side, m.From, m.To)];
        h = (short)Gravity(h, u, ButterflyMax);

        int mu = Math.Min(ButterflyMalusScale * depth, ButterflyMalusMax);
        for (int i = 0; i < badMoves.Length; i++)
        {
            Move bad = badMoves[i];
            ref short hb = ref table[ButterflyIndex(side, bad.From, bad.To)];
            hb = (short)Gravity(hb, -mu, ButterflyMax);
        }
    }

    /// <summary>Index of a butterfly-history cell in the flat table: side * 4096 + from * 64 + to.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static int ButterflyIndex(int side, int from, int to) => (side << 12) | (from << 6) | to;

    /// <summary>Index of a capture-history cell in the flat table: (attacker type * 64 + to) * 6 + victim type.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static int CaptureIndex(int attacker, int to, int victim) => (attacker * 64 + to) * 6 + victim;

    /// <summary>Index of a cell inside one continuation slice: from * 64 + to.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static int CellIndex(int from, int to) => (from << 6) | to;

    /// <summary>Index of a continuation slice in a continuation table: side * 64 + previous target square.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static int SliceIndex(int side, int previousTo) => (side << 6) | previousTo;

    /// <summary>
    /// HIST1 continuation history (gravity-bounded ±8003): linear bonus for a
    /// cutoff move, linear malus for a failed-low quiet (bonus=false). The
    /// malus is NEW — the old scheme was bonus-only, which let the tables
    /// saturate positively and lose all discriminating power.
    /// </summary>
    public static void UpdateContHistory(short[] slice, Move m, int depth, bool bonus = true)
    {
        int u = bonus
            ? Math.Min(ContBonusScale * depth, ContBonusMax)
            : -Math.Min(ContMalusScale * depth, ContMalusMax);
        ref short h = ref slice[CellIndex(m.From, m.To)];
        h = (short)Gravity(h, u, ContMax);
    }

    /// <summary>
    /// HIST1 capture history (gravity-bounded ±8488): linear bonus for a
    /// cutoff capture. Kept bonus-only (PF tracks no searched-captures list;
    /// capture ordering is SEE/MVV-dominated and the asymmetric pull is
    /// bounded by gravity) — deviation from the design doc noted in HIST1.
    /// </summary>
    public static void UpdateCaptureHistory(ThreadData td, int pieceIdx, int to, int victimIdx, int depth)
    {
        int u = Math.Min(CaptureBonusScale * depth, CaptureBonusMax);
        ref short h = ref td.CaptureHistory[CaptureIndex(pieceIdx, to, victimIdx)];
        h = (short)Gravity(h, u, CaptureMax);
    }

    /// <summary>
    /// HIST1: ages all history tables by ×7/8 (12.5 % decay) per completed
    /// iteration (d ≥ 4). KEPT after the aging-removal experiment poisoned
    /// cross-search state (see class doc): gravity bounds each cell, aging
    /// keeps it away FROM the bound — steady state ≈ ±4108, the the reference
    /// magnitude the LMR divisor assumes.
    /// </summary>
    public static void AgeHistory(ThreadData td)
    {
        AgeRow(td.ButterflyHistory);
        AgeRow(td.CaptureHistory);
        AgeContinuationHistory(td.ContinuationHistory1Ply);
        AgeContinuationHistory(td.ContinuationHistory2Ply);
        AgeContinuationHistory(td.ContinuationHistory4Ply);
        AgeContinuationHistory(td.ContinuationHistory6Ply);
    }

    /// <summary>
    /// Ages a continuation history table by reducing all values by 12.5%.
    /// The four tables hold about one million cells together and are aged once per
    /// iteration of every search thread, so every slice is aged with the vector loop of
    /// <see cref="AgeRow"/>; the result is identical to the scalar form.
    /// </summary>
    private static void AgeContinuationHistory(short[][] table)
    {
        for (int i = 0; i < table.Length; i++)
            AgeRow(table[i]);
    }

    /// <summary>
    /// Multiplies every cell of a row by 7/8, truncating toward zero: <c>(x * 7) / 8</c>.
    /// The vector form works on 16-bit lanes without widening. For a cell magnitude
    /// <c>a = |x|</c> the truncated product is <c>a - ((a + 7) >> 3)</c>, and the sign is put
    /// back with the usual <c>(r ^ s) - s</c> where <c>s = x >> 15</c>. The cells are
    /// bit-identical to the scalar expression for every |x| up to 32,760 (cells never exceed
    /// 8,488 in magnitude, the gravity bound).
    /// </summary>
    internal static void AgeRow(short[] row)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && row.Length >= Vector<short>.Count)
        {
            var seven = new Vector<short>(7);
            int last = row.Length - Vector<short>.Count;
            for (; i <= last; i += Vector<short>.Count)
            {
                Vector<short> x = new Vector<short>(row, i);
                Vector<short> sign = Vector.ShiftRightArithmetic(x, 15);
                Vector<short> a = Vector.Abs(x);
                Vector<short> r = a - Vector.ShiftRightLogical(a + seven, 3);
                ((r ^ sign) - sign).CopyTo(row, i);
            }
        }
        for (; i < row.Length; i++)
            row[i] = (short)((row[i] * 7) / 8);
    }

    /// <summary>
    /// Converts a piece to its index in history tables (0-5 for P,N,B,R,Q,K).
    /// </summary>
    public static int PieceToIndex(Piece p)
        => (uint)((int)p - 1) < 12u ? p.ToIndex() : -1; // Empty and out-of-range values: -1
}
