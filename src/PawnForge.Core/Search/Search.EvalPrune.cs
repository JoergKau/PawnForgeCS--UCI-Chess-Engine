// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · the two pruning rules that decide from the static evaluation alone
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using PawnForge.Core.Board;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// Tries reverse futility pruning and then razoring at a node. Both run only at non-PV
    /// nodes that are not in check and not a singular verification; reverse futility lets a node
    /// whose evaluation is far above beta fail high (verified by a quiescence search deeper
    /// down), razoring drops a node whose evaluation is very low into quiescence.
    /// </summary>
    /// <param name="staticEval">The evaluation the pruning decisions use.</param>
    /// <param name="improving">Whether the evaluation rose compared with two plies earlier.</param>
    /// <param name="result">The node's score when the method returns true.</param>
    /// <returns>True when a rule ends the node (the caller returns <paramref name="result"/>).</returns>
    private bool TryEvalPrune(Position pos, int depth, int alpha, int beta, int ply, bool isRoot, bool isPvNode,
        bool inCheck, Move excludedMove, int staticEval, bool improving, out int result)
    {
        result = 0;
        // Reverse Futility Pruning (RFP) / Static Null Move Pruning. Condition: not in check, not
        // root, not a PV node, no excluded move. The rule lives in PruningRules.Rfp: a static
        // evaluation far above beta fails high at once at low depth and, deeper, once a
        // null-window quiescence search around beta agrees. `improving` only counts when the
        // improving flag is switched on; the worsening signal is the sum of this node's and the
        // opponent's last static evaluation being positive.
        if (UseReverseFutilityPruning && !inCheck && !isRoot && !isPvNode && excludedMove.IsNone)
        {
            bool rfpWorsening = ply >= 1 && staticEval + _td.EvalStack[ply - 1] > 0;
            RfpVerdict rfp = PruningRules.Rfp(
                staticEval, beta, depth, UseImprovingFlag && improving, rfpWorsening,
                RfpMaxDepth, RfpScale, RfpImprovingBonus, RfpVerifyBand);
            if (rfp.Action == RfpAction.Cutoff)
            {
                { result = rfp.Score; return true; }
            }
            if (rfp.Action == RfpAction.Verify)
            {
                // This node is already counted, so the verification enters quiescence without
                // counting it again (Bug 152).
                int verified = QuiescenceCounted(pos, beta - 1, beta, ply);
                if (_signal.ShouldStop) { result = 0; return true; }
                if (verified >= beta) { result = verified; return true; }
            }
        }

        // Razoring — calibrated to the reference 1024 NNUE
        // If static eval is VERY low, and depth <= RazorMaxDepth, drop to qsearch.
        // Margin is a Track 2 SPSA lever (default = legacy literal).
        if (UseRazoring && !inCheck && !isRoot && !isPvNode && depth <= RazorMaxDepth && excludedMove.IsNone)
        {
             // Per-depth razor margins, originally transcribed verbatim as
             // 86 @d≤1 and 353 @d2-3; threshold = staticEval + margin <= alpha.
             // The reference's not-improving easing is layered on top
             // (val -= 20 when !improving) — the delta
             // DEFAULTS TO 0 (flat texel threshold, bit-identical; pinned by
             // ImprovingFlagTests). the reference's value via setoption:
             // RazorNotImprovingDelta=20.
             int val = staticEval + RazorMarginByDepth[Math.Min(depth, RazorMarginByDepth.Length - 1)];
             if (UseImprovingFlag && !improving) val -= RazorNotImprovingDelta;
             if (val <= alpha)
             {
                 // Verify with Quiescence
                 int q = QuiescenceCounted(pos, alpha, beta, ply); // this node is already counted (Bug 152)
                 if (q < alpha) { result = alpha; return true; }
             }
        }

        return false;
    }
}
