// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · what a beta cutoff teaches the move-ordering tables
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using PawnForge.Core.Board;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// Updates the ordering heuristics after <paramref name="m"/> caused a beta cutoff: the
    /// cutoff counters, and for a quiet move the killers, the butterfly and continuation
    /// histories (bonus for the cutoff move, malus for the quiets that failed low before it) and
    /// the countermove; for a capture the capture history.
    /// </summary>
    /// <param name="isCapture">Whether the cutoff move is a capture (en passant included).</param>
    /// <param name="legalMoves">How many legal moves the node has tried, the cutoff move included.</param>
    /// <param name="quietsSearched">The quiet moves that were searched and failed low, in order.</param>
    /// <param name="prevMove">The move that produced the node (or none).</param>
    /// <param name="prevPrevMove">The move two plies earlier (or none).</param>
    /// <param name="contHist">Continuation slice of the 1-ply context, or null.</param>
    /// <param name="contHist2">Continuation slice of the 2-ply context, or null.</param>
    /// <param name="contHist4">Continuation slice of the 4-ply context, or null.</param>
    /// <param name="contHist6">Continuation slice of the 6-ply context, or null.</param>
    private void OnBetaCutoff(Position pos, Move m, bool isCapture, int depth, int ply, int legalMoves,
        ReadOnlySpan<Move> quietsSearched, Move prevMove, Move prevPrevMove,
        short[]? contHist, short[]? contHist2, short[]? contHist4, short[]? contHist6)
    {
        if (SearchDiagnostics.Enabled) _td.Stats.RecordCutoff(legalMoves - 1);
        // Beta Cutoff
        // LMR v2 term (g) bookkeeping (the reference: count the
        // beta cutoff at this node's stack slot. Because a cutoff breaks the loop,
        // the counter accumulates ACROSS visits that reuse this slot until the
        // grandparent's entry resets it two plies back — the "cutoff-hot zone"
        // signal the fail-high-count LMR term consumes at children.
        _td.FailHighCountStack[ply]++;
        if (!isCapture)
        {
            // Update Killers
            UpdateKillers(m, ply);
            // Update History
            UpdateHistory(pos.SideToMove, m, depth, quietsSearched);
            
            // Update Counter & Continuation history on a quiet beta cutoff.
            //
            // Continuation history rewards the cutoff move CONDITIONED on a move
            // played N plies earlier (the "prev-to-current" pairing). PawnForge reads
            // FOUR ply-distances — 1, 2, 4, 6 — in both move ordering
            // (MovePicker.ScoreQuiet) and history pruning. All four MUST therefore be
            // written here, or a read table stays permanently ~0 and is pure overhead
            // (a wasted read plus a wasted x7/8 aging pass over a [2][64][64][64]
            // array every iteration). Prior to this fix only the 1-ply and 2-ply
            // tables were updated; the 4-ply and 6-ply tables were read + aged but
            // never populated (see docs). Each table is guarded by its own
            // "was there a move at that ply distance?" flag (the contHistN slice is
            // non-null exactly when prevNPlyMove existed).
            if (!prevMove.IsNone)
            {
                _td.CounterMoves[prevMove.From, prevMove.To] = m;
                if (contHist != null)
                {
                     UpdateContHistory(contHist, m, depth);
                }
            }
            if (!prevPrevMove.IsNone && contHist2 != null)
            {
                UpdateContHistory(contHist2, m, depth);
            }
            if (contHist4 != null)
            {
                UpdateContHistory(contHist4, m, depth);
            }
            if (contHist6 != null)
            {
                UpdateContHistory(contHist6, m, depth);
            }

            // HIST1 (2026-09-10): continuation-history MALUS for the failed-low
            // quiets (was bonus-only). The tables are indexed by THIS node's
            // previous-move context, which is shared by every move searched here,
            // so the same table slices apply — only [From][To] differ. Gravity
            // bounds each entry; the malus is what keeps the tables discriminating.
            int contMalusDepth = depth;
            for (int i = 0; i < quietsSearched.Length; i++)
            {
                Move bad = quietsSearched[i];
                if (contHist != null) UpdateContHistory(contHist, bad, contMalusDepth, bonus: false);
                if (!prevPrevMove.IsNone && contHist2 != null) UpdateContHistory(contHist2, bad, contMalusDepth, bonus: false);
                if (contHist4 != null) UpdateContHistory(contHist4, bad, contMalusDepth, bonus: false);
                if (contHist6 != null) UpdateContHistory(contHist6, bad, contMalusDepth, bonus: false);
            }
        }
        else
        {
            // Update Capture History on beta cutoff
            var piece = pos.GetPieceAt(m.From);
            if (piece != Piece.Empty)
            {
                int pieceIdx = PieceToIndex(piece);
                var capturedPiece = pos.GetPieceAt(m.To);
                int capturedIdx = capturedPiece.ToIndex();

                if (pieceIdx >= 0 && pieceIdx < 6 && capturedIdx >= 0 && capturedIdx < 6)
                {
                    // HIST1: gravity-bounded linear bonus (was += d², cap 200000)
                    UpdateCaptureHistory(pieceIdx, m.To, capturedIdx, depth);
                }
            }
        }
    }
}
