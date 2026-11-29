// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · pure helpers of the node function (classification, score shapes, draw score)
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using PawnForge.Core.Board;
using TTable = PawnForge.Core.TranspositionTable.TTable;
using PawnForge.Core.TranspositionTable;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// Quiet classification for the reference-style correction-history update gate (Bug 149 fix).
    /// A stored best move counts as quiet when its destination is NOT occupied by the opponent
    /// (an ordinary capture) and the move is neither an en-passant capture nor a promotion. This
    /// mirrors the reference's <c>board.isQuiet(bestMove)</c> evaluated on the node position at the
    /// store site (the board is already unmade there, so <c>pos.SideToMove</c> is the mover).
    /// Extracted from the node-exit gate so the classification is directly unit-testable: the
    /// pre-fix code tested the MOVER'S OWN occupancy at the destination, which is never set for a
    /// legal move, so the capture disjunct was dead code and every ordinary capture counted as
    /// quiet - polluting the correction tables with capture noise.
    /// </summary>
    /// <param name="pos">The node position (post-unmake) the move was stored from.</param>
    /// <param name="m">The best move being stored.</param>
    /// <returns>True when the move is quiet in the correction-history sense.</returns>
    internal static bool IsQuietStoreMove(Position pos, Move m)
    {
        if (m.IsNone) return true;
        return !(Bitboard.IsSet(pos.GetOccupancy(1 - pos.SideToMove), m.To)
                 || m.IsEnPassant || m.Promoted != 0);
    }

    /// <summary>
    /// the reference CorrectionHistoryTable.correction applied to one cell: depth-weighted running
    /// average of the eval-vs-search diff, clamped to ±2048 (MAX = SCALE·32), stored as short.
    /// <paramref name="row"/> indexes the side table; <paramref name="col"/> the key/move cell
    /// (the cont table is flattened to one row, so its column is piece·64 + to and the extra
    /// index is unused).
    /// </summary>
    private static void UpdateCorrTable(short[][] rowTable, int row, int col, int oldWeight, int newValue, int newWeight)
    {
        // Direct arithmetic, no delegate: the former Func<int,int> argument captured three locals,
        // so every node exit that updated the tables allocated a closure and four delegates.
        int oldValue = rowTable[row][col];
        rowTable[row][col] = (short)Math.Clamp((oldValue * oldWeight + newValue * newWeight) / 64, -2048, 2048);
    }

    /// <summary>
    /// TT-score gate (mirrors the reference's helper):
    /// may the probed TT score stand in for this position's
    /// static evaluation? Only when its bound is CONSISTENT with the raw eval —
    /// an EXACT value always may; a LOWER bound must be at least as high as the raw
    /// eval (a deeper search said "this is at least X", and X ≥ our 1-ply estimate);
    /// an UPPER bound at most as low. The same rule the strongest mainstream engines phrase as
    /// "ttValue can be used as a better position evaluation" (an exact bound carries
    /// both flag bits). Pure function of the entry and the raw eval — unit-testable.
    /// </summary>
    internal static bool CanUseTtScore(TTEntry entry, int rawStaticEval)
    {
        return entry.Flag == NodeType.Exact
            || (entry.Flag == NodeType.LowerBound && entry.Value >= rawStaticEval)
            || (entry.Flag == NodeType.UpperBound && entry.Value <= rawStaticEval);
    }

    /// <summary>
    /// The verified-null mate clamp
    /// (the reference's <c>Score.isMate(score) ? beta : score</c>; the design reference's
    /// <c>Math.Abs(score) &gt; TABLEBASE_WIN ? beta : score</c>):
    /// a null-search fail-high returns <paramref name="beta"/> when its score is
    /// MATE-LINE — a mate distance measured through a null move is not a real distance
    /// (the null move never happened), so the fail-high is kept but the mate claim is
    /// dropped — and the score itself otherwise (fail-soft propagation raises the
    /// parent's alpha for free). Pure function, unit-tested.
    /// </summary>
    internal static int NmpFailHighScore(int score, int beta)
        => Math.Abs(score) >= MateScoreBound ? beta : score;

    /// <summary>
    /// Draw score for a side: <c>Contempt · (2·stm − 1)</c>
    /// — White's draw value is −Contempt and Black's is +Contempt (the classic leading mainstream engines-9
    /// `DrawValue[WHITE]/[BLACK]` convention the audit's H1 formula names). With Contempt = 0
    /// every draw is exactly 0, so the compiled default is bit-identical. Pure function,
    /// unit-tested.
    /// </summary>
    internal static int DrawScoreFor(int contempt, int stm) => contempt * (2 * stm - 1);

    /// <summary>
    /// QS fail-high averaging (the reference qsearch
    ///: a non-mate fail-high returns `(score + beta)/2` instead of bare
    /// `beta`, softening the value the parent sees. Mate-line scores (either side) keep the
    /// bare beta clamp, and a score below beta is returned as the bare beta (this helper is
    /// only meaningful on the fail-high path). Pure function, unit-tested.
    /// </summary>
    internal static int QsFailHighScore(int score, int beta)
        => score >= beta && Math.Abs(score) < MateScoreBound && Math.Abs(beta) < MateScoreBound
            ? (score + beta) / 2
            : beta;

    /// <summary> The configured draw score for the side to move.</summary>
    private int DrawScore(int stm) => DrawScoreFor(Contempt, stm);
}
