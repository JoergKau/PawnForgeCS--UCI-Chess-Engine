// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · the node's transposition-table stage: probe, depth extension, cutoffs
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using PawnForge.Core.Board;
using PawnForge.Core.TranspositionTable;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// Probes the table for the node and acts on the entry: a table extension of the depth, the
    /// exact / lower / upper-bound cutoffs (never at the root, which must always run its move
    /// loop), the PV shrink of the extension trio, window narrowing, and the secondary
    /// table-only ProbCut.
    /// </summary>
    /// <param name="depth">Remaining depth; may be extended or shrunk by the entry.</param>
    /// <param name="alpha">Lower bound; may be raised by a lower-bound entry.</param>
    /// <param name="beta">Upper bound; may be lowered by an upper-bound entry.</param>
    /// <param name="pvMove">Receives the entry's move when the node returns on the entry.</param>
    /// <param name="probe">The entry (default when there was none).</param>
    /// <param name="hadProbe">Whether the table held an entry for the position.</param>
    /// <param name="ttPv">Whether the node counts as PV-proven (full window or a PV-flagged entry).</param>
    /// <param name="allowTTCutoff">False for a position that already repeats: no table cutoffs.</param>
    /// <param name="result">The node's score when the method returns true.</param>
    /// <returns>True when the entry ends the node (the caller returns <paramref name="result"/>).</returns>
    private bool ProbeTranspositionTable(Position pos, ref int depth, ref int alpha, ref int beta, ref Move pvMove,
        int ply, bool isRoot, bool isPvNode, bool inCheck, bool cutNode, out TTEntry probe, out bool hadProbe,
        out bool ttPv, out bool allowTTCutoff, out int result)
    {
        result = 0;
        // Probe TT
        // Pass ply to Probe for mate score adjustment
        probe = default;
        hadProbe = _tt.Probe(pos.ZobristKey, out probe, ply, pos);
        if (SearchDiagnostics.Enabled) _td.Stats.RecordTtProbe(hadProbe);

        // ttPv (the reference engine): a node counts as
        // "PV-proven" when it is searched with a full window OR the probed TT entry itself
        // was stored by a PV-proven node. the reference derives it locally (no parameter threading):
        // entries set the flag at store time (see the final Store below), so the signal
        // propagates through the tree purely via the TT. Consumed by the LMR v2 ttPv
        // reduce-less term and the noisy-LMR ttPv exemption.
        ttPv = isPvNode || (hadProbe && probe.IsPv);
        
        // CRITICAL: Check for repetitions before allowing TT cutoffs
        // If this position has appeared before, we MUST search it fresh to detect the potential
        // threefold repetition. Using cached scores here causes the "repetition hunting" bug:
        // - 1st occurrence: Engine evaluates as +3.00, stores in TT
        // - 2nd occurrence: TT returns +3.00, but doesn't see next move leads to 3-fold (draw = 0)
        // - Engine plays into the repetition thinking it's winning
        allowTTCutoff = !DisableTTCutoffForRepetitions || pos.GetRepetitionCount() == 0;

        // ── TT extension (the reference's TtExtDepth) ─────────────
        // The reference— when a TT entry is already deep enough
        // for a cutoff (`probe.Depth >= depth + (isPvNode ? 2 : 0)`), looks like a plausible
        // cutoff (`probe.Value <= alpha || cutNode`), and yet is OUT of bounds (a LOWER
        // bound below beta / an UPPER bound above alpha — the stored value DISAGREES with
        // this window), the position is more interesting than this shallow window suggests:
        // grant one extra ply (depth++), at pre-extension depth <= TtExtensionMaxDepth (6).
        // EXACT entries are excluded by construction — they are always "within bounds"
        // (the reference prunes on them instead; PF's cutoff block handles that case). The check
        // runs BEFORE the cutoff block so alpha/beta are the un-narrowed window values
        // (the reference's ordering), and `allowTTCutoff` keeps PF's repetition protection: a
        // repeated position must not have its depth anchored to a cached entry.
        // PF probes only at depth >= 1, so there is no depth-0 extension like the reference's
        // QS-side one (that space belongs to D1's depth-0 QS keying).
        if (UseTtExtension && !isRoot && hadProbe && allowTTCutoff
            && probe.Flag != NodeType.Exact
            && probe.Depth >= depth + (isPvNode ? 2 : 0)
            && (probe.Value <= alpha || cutNode)
            && depth <= TtExtensionMaxDepth)
        {
            bool ttOutOfBounds = probe.Flag == NodeType.LowerBound
                ? probe.Value < beta     // a lower bound below beta disagrees with the window
                : probe.Value > alpha;   // an upper bound above alpha disagrees with the window
            if (ttOutOfBounds) depth++;
        }

        if (hadProbe && allowTTCutoff)
        {
            // The SHRINK half of the reference's TT
            // grow/shrink: at a PV node whose probed entry is deep
            // enough and WITHIN bounds, reduce this node's depth by one and keep searching
            // instead of taking the TT return. The GROW half is (`UseTtExtension`),
            // deliberately not duplicated here. `depth > 1` keeps the node out of the
            // depth-0 move-loop case; the trio master + sub-toggle gate it.
            bool trioTtShrink = UseExtensionTrio && UseTrioTtShrink && isPvNode && !isRoot && depth > 1;
            if (probe.Depth >= depth)
            {
                if (probe.Flag == NodeType.Exact)
                {
                    // At non-root nodes, trust the exact stored value — it was
                    // searched at sufficient depth and is fully reliable.
                    // At the root we must always complete the move loop: returning
                    // here would hand back whatever move happens to be cached,
                    // which may be stale or from a completely different line.
                    // The TT move is still used for ordering via the ttMove
                    // extraction below, so move-order quality is fully preserved.
                    if (!isRoot)
                    {
                        if (trioTtShrink)
                        {
                            depth--; // PV depth-shrink: verify the line instead of returning
                        }
                        else
                        {
                            pvMove = probe.BestMove;
                            { result = probe.Value; return true; }
                        }
                    }
                    // Root: fall through so the move loop runs and confirms the best move.
                }
                if (probe.Flag == NodeType.LowerBound)
                {
                    // Early TT-Cut History Update: reward the cutoff move
                    // Update history tables when we get a TT cutoff with a quiet move
                    // Only if we found the move quickly (moveCount < 4 in previous ply)
                    if (!probe.BestMove.IsNone && !isPvNode)
                    {
                        var occThem = pos.GetOccupancy(1 - pos.SideToMove);
                        bool isCapture = probe.BestMove.IsEnPassant || Bitboard.IsSet(occThem, probe.BestMove.To) || probe.BestMove.Promoted != 0;
                        
                        if (!isCapture && ply > 0 && _td.MoveCountStack[ply - 1] < 4)
                        {
                            // HIST1: gravity-bounded butterfly bonus (was += d², cap 200000)
                            int u = Math.Min(SearchHeuristics.ButterflyBonusScale * depth, SearchHeuristics.ButterflyBonusMax);
                            int side = pos.SideToMove;
                            ref short h = ref _td.ButterflyHistory[SearchHeuristics.ButterflyIndex(side, probe.BestMove.From, probe.BestMove.To)];
                            h = (short)SearchHeuristics.Gravity(h, u, SearchHeuristics.ButterflyMax);
                        }
                    }
                    
                    // At the root a LowerBound cutoff would return the cached
                    // move without running the move loop. Only cut at non-root nodes;
                    // at the root, the window is driven by IterativeDeepening aspiration.
                    if (!isRoot)
                    {
                        if (probe.Value >= beta)
                        {
                            if (trioTtShrink)
                            {
                                depth--; // within bounds at a PV node → shrink, no narrowing
                            }
                            else
                            {
                                pvMove = probe.BestMove;
                                { result = probe.Value; return true; }
                            }
                        }
                        else
                        {
                            alpha = Math.Max(alpha, probe.Value);
                        }
                    }
                }
                else if (probe.Flag == NodeType.UpperBound)
                {
                    // At the root an UpperBound cutoff would return the move stored
                    // from a fail-low node — not a confirmed best move — without
                    // executing any search. Only cut at non-root nodes; at the root,
                    // the window is driven by IterativeDeepening aspiration.
                    if (!isRoot)
                    {
                        if (probe.Value <= alpha)
                        {
                            if (trioTtShrink)
                            {
                                depth--; // within bounds at a PV node → shrink, no narrowing
                            }
                            else
                            {
                                pvMove = probe.BestMove;
                                { result = probe.Value; return true; }
                            }
                        }
                        else
                        {
                            beta = Math.Min(beta, probe.Value);
                        }
                    }
                }

                // Window collapsed through combined bound narrowing (LowerBound
                // raised alpha, UpperBound lowered beta). Only short-circuit at
                // non-root nodes; the root must always execute the move loop.
                if (!isRoot && alpha >= beta)
                {
                    pvMove = probe.BestMove;
                    { result = probe.Value; return true; }
                }
            }

            // Secondary "small ProbCut": fires from the TT probe alone, tolerating an entry up
            // to 4 plies SHALLOWER than the main cutoff path above requires. No move generation,
            // no child search - purely a comparison on data already in scope.
            //
            // CRITICAL SAFETY: !isRoot-guarded. This check must NEVER return a value at the root
            // without the move loop running - the root must always confirm its best move by
            // actual search (the same invariant the Exact/LowerBound/UpperBound paths above
            // already enforce with their !isRoot guards).
            //
            // !isPvNode: consistent with the existing (full) ProbCut block further down in this
            // method, which is also non-PV-only.
            //
            // Mate-score exclusion uses the same `< 30000` idiom the existing ProbCut block uses
            // (mate-score convention is 31000 - plies), so this shortcut never fires near a mate.
            if (UseSecondaryProbCut && !isRoot && !isPvNode && !inCheck
                && probe.Flag == NodeType.LowerBound
                && probe.Depth >= depth - 4
                && Math.Abs(beta) < 30000 && Math.Abs(probe.Value) < 30000)
            {
                const int SecondaryProbCutMargin = 200;
                int probCutBeta = beta + SecondaryProbCutMargin;
                if (probe.Value >= probCutBeta)
                {
                    // No pvMove assignment: like the fail-soft RFP/razoring early returns, this
                    // path does not claim to know the position's best move, only that it is at
                    // least this good.
                    { result = probCutBeta; return true; }
                }
            }
        }

        return false;
    }
}
