// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · the node's exit: transposition-table store and correction-history update
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using PawnForge.Core.Board;
using PawnForge.Core.Tb;
using PawnForge.Core.TranspositionTable;
using TTable = PawnForge.Core.TranspositionTable.TTable;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// Stores the node's result in the transposition table and feeds the correction histories.
    /// Runs once at the end of every node that completed its move loop with at least one legal
    /// move. Nothing is stored for a singular-verification node (its window is artificial).
    /// </summary>
    /// <param name="bestValue">The node's score.</param>
    /// <param name="originalAlpha">Alpha before the table narrowed the window: decides the bound.</param>
    /// <param name="beta">The node's beta: a score at or above it is a lower bound.</param>
    /// <param name="bestMove">The best move found by the loop.</param>
    /// <param name="ttMove">The table move the node started with (kept as the hint of a fail-low node).</param>
    /// <param name="rawStaticEval">The uncorrected static evaluation (cached in the entry).</param>
    /// <param name="staticEval">The corrected evaluation (the correction histories learn against it).</param>
    /// <param name="ttPv">Whether the node counts as principal-variation-proven.</param>
    /// <param name="prevMove">The move that produced the node.</param>
    /// <param name="prevPieceIndex">The piece type that made <paramref name="prevMove"/>, or -1.</param>
    private void StoreNodeResult(Position pos, int bestValue, int originalAlpha, int beta, Move bestMove,
        Move ttMove, int depth, int ply, bool inCheck, Move excludedMove, int rawStaticEval, int staticEval,
        bool ttPv, Move prevMove, int prevPieceIndex)
    {
        // store in TT
        NodeType flag = NodeType.Exact;
        // When every move failed low (UpperBound), bestMove holds whichever
        // move the loop happened to try first — typically the TT/killer-ordered
        // move — but it was not confirmed as best. Propagating it would let a
        // poor move accumulate priority in future searches.
        // Store the incoming TT hint (ttMove) instead: it is the best ordering
        // information we have for this position. If no prior hint exists, ttMove
        // is Move.None, which is the safe fallback — no stale move is forwarded.
        // Exact and LowerBound nodes are unaffected: moveToStore stays bestMove.
        Move moveToStore = bestMove;
        if (bestValue <= originalAlpha)
        {
            flag = NodeType.UpperBound;
            moveToStore = ttMove; // preserve prior ordering hint, not fail-low first-tried move
        }
        else if (bestValue >= beta)
            flag = NodeType.LowerBound;
        
        // Pass ply to Store for mate score adjustment.
        // Phase 5a /: also cache this node's RAW static eval so a future visit can skip the
        // static evaluation. rawStaticEval is NoStaticEval when the node was in check (no eval
        // computed) — Store treats that sentinel as "nothing to cache".
        if (excludedMove.IsNone)
        {
            // : the `ttPv` argument marks this entry as PV-proven (full-window node, or
            // a node whose probed entry already carried the flag — see the ttPv derivation at
            // the top of the node). the reference's HashEntry carries the same bit (TranspositionTable
            // put(..., ttPv)); it propagates the PV signal through the tree across searches and
            // feeds the LMR v2 ttPv reduce-less term.
            _tt.Store(pos.ZobristKey, bestValue, depth, flag, moveToStore, _currentAge, ply,
                      inCheck ? TTable.NoStaticEval : rawStaticEval, ttPv);

            // Update Correction History (Exact nodes only — legacy pawn-only additive design;
            // used when Search.UseRefCorrectionHistory is OFF)
            if (UseCorrectionHistory && !UseRefCorrectionHistory && flag == NodeType.Exact
                && !inCheck && Math.Abs(bestValue) < 30000)
            {
                int diff = bestValue - staticEval;
                int idx = (int)(pos.PawnKey & 16383);
                int current = _td.CorrectionHistory[pos.SideToMove][idx];

                // Slow learning: additive bonus with clamping
                int bonus = diff * 16;
                if (bonus > 512) bonus = 512;
                if (bonus < -512) bonus = -512;

                _td.CorrectionHistory[pos.SideToMove][idx] = Math.Clamp(current + bonus, -16384, 16384);
            }

            // ── reference-style 4-term correction-history update
            // (the reference's correction-history machinery) ──
            // Each table holds a depth-weighted running average of (score − staticEval):
            // newValue = diff · 64; newWeight = min(depth+1, 16)
            // update = (old·(64−newWeight) + newValue·newWeight) / 64, clamp ±2048
            // the reference's update conditions, mirrored exactly:
            // !inCheck, !singularSearch, score defined, quiet best move (or none), and
            // not a "trusted" bound result (LOWER already ≥ eval / UPPER already ≤ eval —
            // those carry no NEW eval-error information).
            // TB GATE (Syzygy/eval interaction fix, 2026-09-08): a node above a tablebase
            // leaf carries bestValue = ±TbWinScore (29900) while its staticEval is a
            // normal ~±1000s — a diff of ~±30,000 that would slam the correction tables
            // to their ±2048 clamp and poison every position sharing that material key
            // with a bogus ±127 cp correction. Tablebase-derived scores are exact, not
            // eval-error information, so they are excluded like mate scores.
            if (UseCorrectionHistory && UseRefCorrectionHistory
                && !inCheck && excludedMove.IsNone && Math.Abs(bestValue) < 30000
                && Math.Abs(bestValue) < Syzygy.TbWinScore
                && (moveToStore.IsNone
                    // quiet check (Bug 149 fix): "quiet" means the destination is not occupied by
                    // the OPPONENT (a capture), and the move is neither en passant nor a promotion
                    // - the reference's board.isQuiet(bestMove) at the same point. The board is
                    // already unmade/restored at this store site, so pos.SideToMove IS the mover
                    // and the opponent occupancy is the correct side to test. The previous code
                    // tested the MOVER'S OWN occupancy, which is never set at a legal move's
                    // destination, so the first disjunct was dead code and every ordinary capture
                    // passed as quiet, folding capture noise into the correction tables.
                    || IsQuietStoreMove(pos, moveToStore))
                && !(flag == NodeType.LowerBound && rawStaticEval >= bestValue)
                && !(flag == NodeType.UpperBound && rawStaticEval <= bestValue))
            {
                int diff = bestValue - staticEval;   // staticEval here is the CORRECTED eval (reference parity)
                int newValue = diff * 64;            // CorrectionHistoryTable.SCALE
                int newWeight = Math.Min(depth + 1, 16);
                int oldWeight = 64 - newWeight;
                int side = pos.SideToMove;

                UpdateCorrTable(_td.CorrectionPawn, side, (int)(pos.PawnKey & 16383), oldWeight, newValue, newWeight);
                UpdateCorrTable(_td.CorrectionNonPawn[0], side, (int)(pos.NonPawnKeyWhite & 16383), oldWeight, newValue, newWeight);
                UpdateCorrTable(_td.CorrectionNonPawn[1], side, (int)(pos.NonPawnKeyBlack & 16383), oldWeight, newValue, newWeight);
                if (!prevMove.IsNone && prevPieceIndex >= 0)
                    UpdateCorrTable(_td.CorrectionCont[side], prevPieceIndex, prevMove.To, oldWeight, newValue, newWeight);
            }
        }
    }
}
