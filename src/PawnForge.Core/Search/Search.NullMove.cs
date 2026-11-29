// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · null-move pruning with the verified-null mate clamp and the verification seal
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using PawnForge.Core.Board;
using PawnForge.Core.TranspositionTable;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// Tries a null move at a node whose evaluation already reaches beta: if giving the opponent
    /// a free move still fails high on a reduced search, the node fails high. Suppressed in
    /// pawn-and-king-only positions (zugzwang). With verified null move, a fail-high deeper than
    /// 14 plies is confirmed by a reduced search of the node itself under a seal that keeps the
    /// verification from launching nested verifications.
    /// </summary>
    /// <param name="staticEval">The evaluation the pruning decisions use.</param>
    /// <param name="probe">The table entry of the position (meaningful when <paramref name="hadProbe"/>).</param>
    /// <param name="extensionsUsed">Extension plies accumulated along the path (threaded to the children).</param>
    /// <param name="result">The node's score when the method returns true.</param>
    /// <returns>True when the null move ends the node (the caller returns <paramref name="result"/>).</returns>
    private bool TryNullMove(Position pos, int depth, int beta, int ply, bool isRoot, bool inCheck, bool cutNode,
        Move excludedMove, int staticEval, bool hadProbe, in TTEntry probe, int extensionsUsed, out int result)
    {
        result = 0;
        // Null Move Pruning — calibrated to the reference 1024 NNUE
        // Null-Move Pruning: depth >= NmpMinDepth, not in check, not at the root.
        // Formula: R = NmpBaseReduction + depth / NmpDepthDivisor + evalBonus.
        // Reduction terms are Track 2 SPSA levers (defaults = legacy literals).
        //
        // Rider (b)'s verification seal: `NmpSealPly` is 0
        // unless a deep verification search is running, so `ply >= _td.NmpSealPly` is a
        // no-op on the default path and suppresses NMP inside verification subtrees when
        // `UseVerifiedNmp` is armed.
        // Rider (c) of the audit's pack — the TT-record gate `!ttHit || cutNode ||
        // score >= beta` — is ALREADY this condition (shipped NMP guard), so it needs no
        // toggle.
        if (UseNullMovePruning && !isRoot && depth >= NmpMinDepth && !inCheck && staticEval >= beta
            && ply >= _td.NmpSealPly
            && (!hadProbe || cutNode || probe.Value >= beta))
        {
            // Zugzwang guard (Req 5): suppress NMP in pawn-and-king-only positions
            // In pure pawn endgames, having to move can be detrimental (zugzwang), violating the NMP null-move assumption.
            bool pawnKingOnly = (pos.Occupancy[pos.SideToMove]
                                 & ~pos.Pieces[pos.SideToMove][0]   // exclude pawns
                                 & ~pos.Pieces[pos.SideToMove][5])  // exclude king
                                == 0;
            if (!pawnKingOnly)
            {
                // Cross-engine standard: base reduction R = 3 + d/4, plus an
                // eval-scaled bonus min(3, (eval−β)/82) — the eval-scaled
                // bonus term is the classic HCE-standard shape.
                // Our zugzwang + TT guards stay (documented safety shape).
                // `UseRefNmpEvalScale` swaps in the reference's
                // exact eval-proportional shape: min((staticEval − beta)/191, 4)
                // (the reference's scale 191 / max reduction 4) instead
                // of the shipped min(…/200, 3) knobs. Independent arm.
                int evalBonus = UseRefNmpEvalScale
                    ? Math.Min((staticEval - beta) / 191, 4)
                    : Math.Clamp((staticEval - beta) / NmpBonusDivisor, 0, NmpBonusMax);
                int R = NmpBaseReduction + depth / NmpDepthDivisor + evalBonus;
                if (R >= depth) R = depth - 1;
                
                // Make Null Move
                pos.MakeNullMove();
                _evaluator.MakeMove(pos, Move.None, Piece.Empty, Piece.Empty);
                _tt.Prefetch(pos.ZobristKey);
                Move nullDummy = default;
                // Search with reduced depth
                // Null-move child: the opposite node type (a node we expect to fail low).
                int score = -Negamax(pos, depth - 1 - R, -beta, -beta + 1, ref nullDummy, ply + 1, cutNode: !cutNode, pathExtensions: extensionsUsed);
                _evaluator.UnmakeMove();
                pos.UnmakeNullMove();
                
                if (_signal.ShouldStop) { result = 0; return true; }

                if (score >= beta)
                {
                    if (!UseVerifiedNmp)
                    {
                        // Legacy: mate-line fail-highs are IGNORED (a mate score is not
                        // trusted through a null search, so the node keeps searching);
                        // everything else cuts off fail-hard at beta.
                        if (Math.Abs(score) < 30000)
                            { result = beta; return true; }
                    }
                    else if (_td.NmpSealPly > 0 || depth <= 14)
                    {
                        // ── verified-null mate clamp ─────────────────
                        // the reference and the design reference agree: on the
                        // direct path (inside a seal, or depth ≤ 14) a MATE-line score is
                        // clamped to beta before the cut — the fail-high is real but the
                        // mate distance is not trusted through a null move — while a
                        // non-mate fail-high returns the score fail-soft (the parent's
                        // alpha raise is free EBF). The rule lives in NmpFailHighScore.
                        { result = NmpFailHighScore(score, beta); return true; }
                    }
                    else
                    {
                        // ── deep verification with self-limiting seal ─
                        // the reference: at depth > 14, re-search the SAME
                        // node WITHOUT the null move at the null child's depth on a
                        // [beta−1, beta] window; only a confirmed fail-high cuts off. The
                        // seal (3·(depth−1−R)/4 + ply, the reference's td.nmpPly) suppresses NMP
                        // at the shallow plies of the verification subtree, so a nested
                        // null move takes the resp. direct path above instead of launching
                        // its own verification — verifications chain-limit themselves.
                        _td.NmpSealPly = (3 * (depth - 1 - R) / 4) + ply;
                        Move verifyDummy = default;
                        // `excludedMove` is threaded through: PF's NMP is not gated on
                        // `excludedMove.IsNone` (unlike the reference's singularSearch guard), so a
                        // verification inside a singular-extension probe must keep searching
                        // the same exclusion context — otherwise it would silently include
                        // the excluded TT move in the re-search.
                        int verifScore = Negamax(pos, depth - 1 - R, beta - 1, beta, ref verifyDummy, ply,
                                                 cutNode: true, excludedMove: excludedMove, pathExtensions: extensionsUsed);
                        _td.NmpSealPly = 0;
                        if (_signal.ShouldStop) { result = 0; return true; }
                        if (verifScore >= beta)
                            { result = score; return true; }
                        // Verification failed: the null-move fail-high is NOT confirmed —
                        // fall through and search this node normally.
                    }
                }
            }
        }

        return false;
    }
}
