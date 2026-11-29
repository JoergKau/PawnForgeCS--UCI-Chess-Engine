// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · ProbCut: a shallow search of good captures that proves a beta cutoff
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using PawnForge.Core.Board;
using PawnForge.Core.TranspositionTable;
using TTable = PawnForge.Core.TranspositionTable.TTable;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// ProbCut (off by default, lever <c>UseProbCut</c>): at a non-PV node whose evaluation is
    /// far above beta, a capture that passes a SEE filter, holds the cut in quiescence and then
    /// in a verification search four plies shallower ends the node with that score.
    /// </summary>
    /// <param name="staticEval">The evaluation the pruning decisions use.</param>
    /// <param name="rawStaticEval">The uncorrected evaluation (cached with the stored entry).</param>
    /// <param name="probe">The table entry of the position (meaningful when <paramref name="hadProbe"/>).</param>
    /// <param name="ttMove">The table move, tried first by the capture picker.</param>
    /// <param name="extensionsUsed">Extension plies accumulated along the path (threaded to the children).</param>
    /// <param name="result">The node's score when the method returns true.</param>
    /// <returns>True when ProbCut ends the node (the caller returns <paramref name="result"/>).</returns>
    private bool TryProbCut(Position pos, int depth, int beta, int ply, bool isPvNode, bool inCheck, bool cutNode,
        int staticEval, int rawStaticEval, bool hadProbe, in TTEntry probe, Move ttMove, int extensionsUsed,
        out int result)
    {
        result = 0;
        // ProbCut Pruning - Conservative implementation (depth >= 5, not in check, not PV)
        // Checks if a shallow search can establish a beta cutoff, indicating the position is "too good"
        // appendix: PAWNFORGE-ONLY (the reference dropped ProbCut for this net) —
        // gated by UseProbCut so the next gate session can A/B "the reference's system" (off).
        if (UseProbCut && depth >= 5 && !isPvNode && !inCheck && Math.Abs(beta) < 30000)
        {
            // ProbCut beta with improving heuristic: beta + 235, minus 63 when improving
            int probCutBeta = beta + 235;
            if (ply >= 2 && staticEval > _td.EvalStack[ply - 2])
            {
                probCutBeta -= 63; // Position is improving
            }

            // Only attempt if static eval suggests a cutoff is likely
            if (staticEval >= probCutBeta && (hadProbe == false || probe.Value >= probCutBeta - 1))
            {
                int seeThreshold = probCutBeta - staticEval;
                int probCutDepth = depth - 4;

                // Generate and test capturing moves only (fast verification)
                Span<Move> probGenBuf = _td.MoveBuffers[ply][0];
                Span<ScoredMove> probCapsBuf = _td.ScoredMoveBuffers[ply][0];
                Span<ScoredMove> probQuietsBuf = _td.ScoredMoveBuffers[ply][1];
                Span<Move> probBadBuf = _td.MoveBuffers[ply][1];

                var probPicker = new MovePicker(pos, ttMove, null, null, default, null, null, null, null, _td.CaptureHistory, 
                                               true, UseCapturesOnlyMovegen, UseLazySee, probGenBuf, probCapsBuf, probQuietsBuf, probBadBuf); // onlyCaptures=true

                Move probMove;
                while ((probMove = probPicker.Next()) != Move.None)
                {
                    // SEE filter - skip moves that don't look promising enough
                    if (!pos.SeeGe(probMove, seeThreshold))
                        continue;

                    // Make the move
                    // Get moving piece BEFORE MakePublicMove (board will be modified)
                    Piece probMovingPiece = pos.GetMovingPiece(probMove);
                    var probCaptured = pos.MakePublicMove(probMove);
                    _evaluator.MakeMove(pos, probMove, probMovingPiece, probCaptured);

                    // Check legality
                    if (pos.IsKingAttacked(1 - pos.SideToMove))
                    {
                        _evaluator.UnmakeMove();
                        pos.UnmakePublicMove(probMove, probCaptured);
                        continue;
                    }

                    // 1. Quiescence check first (fast)
                    int cutScore = -Quiescence(pos, -probCutBeta, -probCutBeta + 1, ply + 1);

                    // 2. If qs holds the cut, do reduced depth search (verification)
                    if (cutScore >= probCutBeta)
                    {
                        Move dummy = default;
                        _tt.Prefetch(pos.ZobristKey);
                        // verificationSearch=true prevents the verification search
                        cutScore = -Negamax(pos, probCutDepth, -probCutBeta, -probCutBeta + 1, ref dummy, ply + 1, cutNode: !cutNode, verificationSearch: true, pathExtensions: extensionsUsed);
                    }

                    _evaluator.UnmakeMove();
                    pos.UnmakePublicMove(probMove, probCaptured);

                    if (_signal.ShouldStop)
                        { result = 0; return true; }

                    // If cut holds, return it
                    if (cutScore >= probCutBeta)
                    {
                        // Store in TT for future reference (cache this node's raw static eval too —
                        // Phase 5a; ProbCut is !inCheck-gated so rawStaticEval is always valid here).
                        _tt.Store(pos.ZobristKey, cutScore, probCutDepth, NodeType.LowerBound, probMove, _currentAge, ply, rawStaticEval);
                        { result = cutScore; return true; }
                    }
                }
            }
        }

        return false;
    }
}
