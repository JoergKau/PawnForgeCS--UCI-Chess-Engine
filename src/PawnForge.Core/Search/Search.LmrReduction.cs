// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · late-move reductions: the LMR-v2 early computation and the legacy v1 schedule
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using System.Numerics;
using PawnForge.Core.Board;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>The fixed-point unit of the reductions: 1024ths of a ply.</summary>
    private const int LmrUnit = 1024;

    /// <summary>
    /// The LMR-v2 reduction of a move in whole plies (the early computation: the move-loop
    /// pruning gates on the reduced depth, so the reduction is known before they run). Computed in
    /// 1024ths of a ply from a base table and the signed terms; 0 for a move that is not reducible.
    /// The clamp against the final child depth happens at the search site.
    /// </summary>
    private int LmrV2Reduction(in NodeContext c, in MoveInfo mi, int depth, int legalMoves, int alpha)
    {
        int ply = c.Ply;
        bool isRoot = c.IsRoot;
        bool isPvNode = c.IsPvNode;
        bool inCheck = c.InCheck;
        bool cutNode = c.CutNode;
        bool ttPv = c.TtPv;
        bool improving = c.Improving;
        int staticEval = c.StaticEval;
        int evalComplexity = c.EvalComplexity;
        bool lmrV2Handled = c.LmrV2Handled;
        bool isCapture = mi.IsCapture;
        bool isPromotion = mi.IsPromotion;
        bool givesCheck = mi.GivesCheck;
        int lmrHistoryScore = mi.HistoryScore;

        // ═══════════════════════════════════════════════════════════════════════════════
        // LMR v2 EARLY COMPUTATION (restructure, the reference.
        // ═══════════════════════════════════════════════════════════════════════════════
        // the reference computes the LMR reduction BEFORE the move-loop pruning blocks, because
        // those blocks gate on REDUCED depth (`reducedDepth = depth - reduction`): futility
        // and history pruning fire at nominal depths 8-10+ for moves the reduction already
        // sent near the horizon. That coupling is why alone (reductions without the
        // reducedDepth-gated pruning) regressed EBF to 2.326 — measured 2026-09-07. This
        // early block reproduces the reference's ordering for the v2 schedule; the legacy (v1)
        // schedule keeps computing its reduction at its original site further down, so
        // UseLmrV2 = false reproduces the pre-restructure behavior exactly.
        //
        // The combined history score is computed ONCE here (the reference's
        // `scoredMove.historyScore`) and shared by the LMR history term, the LMR-futile
        // margin, the reference's futility margin, and the reference's history pruning. Clamp to the reference's
        // quiet-history range (±8033) — PawnForge's tables run to ±200000, and the whole
        // point of the fixed-point terms is sub-ply modulation, not table-scale blowups.
        int reduction = 0;
        if (lmrV2Handled)
        {
            int lmrMinMoves = (isPvNode ? LmrV2MinPvMoves : LmrV2MinMoves) + (isRoot ? 1 : 0);
            bool lmrReducible = !isPromotion && (!isCapture || (UseLmrNoisyMoves && !ttPv));
            if (depth >= LmrV2MinDepth && legalMoves >= lmrMinMoves && lmrReducible
                && !inCheck && !givesCheck)
            {
                // ── BASE: quiet / noisy two-table design, 1024ths of a ply.
                int r = LmrV2BaseReduction(noisy: isCapture, depth, legalMoves);

                // All weights below are the reference
                //(re-verified against the source). The block is
                // calibrated as a SET — do not ship term-by-term.
                // ── Term (a): ttPv → reduce LESS (−911 ≈ −0.89 ply).
                if (UseLmrTermTtPv && ttPv)
                {
                    r -= LmrV2TtPvWeight;
                }

                // ── Term (b): cut node → reduce MORE (+2085 ≈ +2.04 ply).
                if (UseLmrTermCutNode && cutNode)
                {
                    r += LmrV2CutNodeWeight;
                }

                // ── Term (c): not improving → reduce MORE (+70 ≈ +0.07 ply) — the
                // CORRECTED Term 1 : modulates instead of dominating.
                // weight default corrected 275 → 70.
                if (UseLmrTermNotImproving && !improving)
                {
                    r += LmrV2NotImprovingWeight;
                }

                // ── Term (d): PV distance → reduce MORE (PF-only extra, default OFF).
                if (UseLmrTermPvDistance)
                {
                    r += Math.Min(_td.PvDistanceStack[ply] * LmrV2PvDistanceMult, LmrV2PvDistanceMax);
                }

                // ── Term (e): history → continuous ± (quiet div 3258, noisy div 3155).
                if (UseLmrTermHistory)
                {
                    int histDiv = isCapture ? LmrV2NoisyHistoryDiv : LmrV2QuietHistoryDiv;
                    r -= lmrHistoryScore / histDiv * LmrUnit;
                }

                // ── Term (f): "LMR-futile" → reduce MORE (+962 ≈ +0.94 ply): the SOFTER
                // tier of futility — don't skip the move, search it one extra ply shallower.
                if (UseLmrTermFutile)
                {
                    int lmrFutileMargin = LmrV2FutileMargin + depth * LmrV2FutileScale
                                          + lmrHistoryScore / LmrV2FutileHistDiv;
                    if (staticEval + lmrFutileMargin <= alpha)
                    {
                        r += LmrV2FutileWeight;
                    }
                }

                // ── Term (g): parent fail-high count → reduce MORE (+1035 ≈ +1.01 ply).
                if (UseLmrTermFailHighCount && !isRoot && ply > 0 && _td.FailHighCountStack[ply - 1] > 2)
                {
                    r += LmrV2FailHighCountWeight;
                }

                // ── Term (h): complexity → reduce LESS (see the eval region for the
                // pawn-only deviation note and the divisor derivation).
                if (UseLmrTermComplexity)
                {
                    r -= Math.Min(evalComplexity / LmrV2ComplexityDivisor, LmrV2ComplexityCap);
                }

                // ── FINAL: divide out the fixed point (Java-int-division truncation, then
                // floor at 0 — no negative reductions). The upper clamp against newDepth
                // happens at the search site (newDepth depends on extensions computed
                // further down the loop).
                reduction = r / LmrUnit;
                if (reduction < 0) reduction = 0;
            }
        }
        return reduction;
    }

    /// <summary>
    /// The legacy (v1) late-move reduction of a quiet move, or of a losing capture when
    /// <c>UseLmrNoisyMoves</c> is on, in whole plies: a base from the ln x ln table, adjusted in
    /// 1024ths of a ply by the not-improving, few-opponent-pieces, history, cut-node, PV-node and
    /// killer-or-counter terms, then clamped to the child depth.
    /// </summary>
    /// <param name="newDepth">The child's depth before the reduction (the clamp).</param>
    private int LmrV1Reduction(Position pos, in NodeContext c, in MoveInfo mi, int depth, int legalMoves, int newDepth,
        bool lmrV1NoisyCapture)
    {
        int reduction = 0;
        int ply = c.Ply;
        bool isRoot = c.IsRoot;
        bool isPvNode = c.IsPvNode;
        bool cutNode = c.CutNode;
        bool improving = c.Improving;
        int beta = c.Beta;
        Move counterMove = c.CounterMove;
        short[]? contHist = c.ContHist;
        short[]? contHist2 = c.ContHist2;
        short[]? contHist4 = c.ContHist4;
        short[]? contHist6 = c.ContHist6;
        Move m = mi.Move;
        bool givesCheck = mi.GivesCheck;

        // Fixed-point arithmetic: accumulate reduction in 1024ths of a ply, divide at end.
        // (LmrUnit is declared once above, shared with the v2 block.)
        int reduction1024;

        // ───────────────────────────────────────────────────────────────────────────────
        // BASE REDUCTION: Aggressive ln×ln schedule
        // ───────────────────────────────────────────────────────────────────────────────
        // At depth 20, move #16: ln(20) × ln(16) / 1.75 ≈ 3.0 × 2.8 / 1.75 ≈ 4.8 plies
        // This is significantly more aggressive than the legacy formula (1 + 16/8 = 3 plies).
        // The aggressive base is the foundation; modulating terms adjust from there.
        if (UseLmrTable)
        {
            // [ ] quiet leg: the v1 ln·ln table (whole plies → 1024ths);
            // noisy leg: the noisy base table (already in 1024ths).
            reduction1024 = lmrV1NoisyCapture
                ? LmrV2BaseReduction(noisy: true, depth, legalMoves)
                : LmrBaseReduction(depth, legalMoves) * LmrUnit;
        }
        else
        {
            // Legacy base formula (exact pre-Phase-3 fallback), scaled into 1024ths.
            // Kept for A/B testing and as a conservative fallback.
            int legacy = 1 + (legalMoves / 8);
            if (depth >= 6) legacy++;
            reduction1024 = legacy * LmrUnit;
        }

        // ───────────────────────────────────────────────────────────────────────────────
        // PHASE 3 RE-INVESTIGATION (2026-09-06): Term 1 re-enabled for retest.
        // Original finding (pre-Bug-10/11/12): Conservative futility (5/100) + legacy
        // LMR (1+moves/8): 282/300 WAC. + All 7 modulating terms: 279/300 WAC (FAIL).
        // Term 1 alone was the only term with measurable depth/EBF impact, but was
        // disabled alongside the others out of caution. Since then, three real bugs in
        // this exact code region were found and fixed: (move-number miscounting
        // affecting the base LMR reduction every term modulates), (Term 3's
        // ButterflyHistory read used the wrong side post-move — Term 1 does not touch
        // ButterflyHistory, so this doesn't directly explain a Term-1 regression, but
        // it confirms this code region had real defects contaminating prior WAC runs),
        // and (Negative Extensions' SEE call corrupted by a post-move board).
        // The move generator was also rewritten (check-aware masks). Re-testing Term 1
        // in isolation now that the surrounding code is verified correct.
        // ───────────────────────────────────────────────────────────────────────────────
        // ───────────────────────────────────────────────────────────────────────────────
        // MODULATING TERM 1: NOT Improving → Reduce MORE (+1 ply)
        // ───────────────────────────────────────────────────────────────────────────────
        // If the current position's static evaluation is NOT better than it was 2 plies ago
        // (same side to move both times), the position is trending down or stagnant. Late
        // quiet moves in deteriorating positions are less likely to be critical than in
        // improving ones. We can afford to reduce them more aggressively.
        //
        // This fires ~40-50% of the time (when position is not improving), which is the
        // RIGHT frequency for a "reduce MORE" term. Compare to the failed attempt in the
        // consolidated audit (b) which tried "−1 for improving" (reduce LESS), firing
        // ~50% of the time and canceling the base reduction.
        //
        // Example: Position eval 2 plies ago was +50 cp, now it's +30 cp → improving = false
        // → we're losing ground, so late moves are less likely to turn things around.
        if (UseTerm1NotImproving && !improving)
        {
            reduction1024 += 1 * LmrUnit; // +1.0 ply
        }

        // ───────────────────────────────────────────────────────────────────────────────
        // MODULATING TERM 2: Opponent Has Few Pieces → Reduce MORE (+1 ply)
        // ───────────────────────────────────────────────────────────────────────────────
        // When the opponent has 4 or fewer pieces (approaching a won endgame), late moves
        // in the position are rarely game-changing. The winning side typically has a large
        // material advantage and multiple winning continuations; the exact move order matters
        // less. We can reduce late moves more aggressively in these positions because even
        // if we miss a "best" move, the evaluation will still show a winning advantage.
        //
        // This fires ~10-20% of the time (in won endgames), which is appropriate for a
        // "reduce MORE" term.
        //
        // Design note: We count all opponent pieces (not just non-pawns) to catch positions
        // like K+2P vs K+P where the side to move is winning but needs to avoid stalemate
        // tricks. Even here, late quiet moves are less critical than forcing moves.
        int opponentPieceCount = BitOperations.PopCount(pos.Occupancy[1 - pos.SideToMove]);
        if (opponentPieceCount <= 4)
        {
            reduction1024 += 1 * LmrUnit; // +1.0 ply
        }

        // ───────────────────────────────────────────────────────────────────────────────
        // MODULATING TERM 3: History Score → Continuous adjustment (±history/8192 plies)
        // ───────────────────────────────────────────────────────────────────────────────
        // Butterfly history tracks which [from][to] moves have caused beta cutoffs in
        // previous searches. A move with high history (e.g., +10000) has frequently been
        // good; a move with low history (e.g., −5000) has frequently failed low.
        //
        // The divisor 8192 is chosen so that typical history scores (±5000 to ±15000) map
        // to ±0.6 to ±1.8 plies of reduction adjustment. This makes history a significant
        // but not overwhelming term — it fine-tunes the reduction around the base rather
        // than dominating it.
        //
        // Good history (positive) → reduce LESS (subtract from reduction)
        // Bad history (negative) → reduce MORE (adds to reduction via the negative sign)
        //
        // This term fires on 100% of quiet moves (every move has a history score), but its
        // MAGNITUDE is continuous and typically small (±0.5 to ±1.5 plies). The net effect
        // across the tree is roughly neutral (good moves reduce less, bad moves reduce more),
        // which is the correct behavior for a fine-tuning term.
        // This code runs AFTER
        // pos.MakePublicMove(m), so pos.SideToMove is the OPPONENT, not the side that
        // played m. ButterflyHistory is indexed by the side that MADE the move (see the
        // write-side convention: UpdateHistory(pos.SideToMove, ...) is called only after
        // UnmakePublicMove restores the mover's turn, and MovePicker.ScoreQuiet reads
        // _pos.SideToMove pre-move, i.e. also the mover's side). Must use
        // `1 - pos.SideToMove` here, not `pos.SideToMove`, or this term reads the
        // opponent's history table instead of the mover's.
        // HIST1 (2026-09-10): continuous,
        // clamped, COMBINED history term replacing the old whole-ply
        // `butterfly/8192` (butterfly-only, unclamped — up to ±24 plies at the
        // old table cap). Combined quiet score = butterfly + cont/2 ×3 on the
        // new gravity-bounded ±8k scale (same formula as the v2 path);
        // max contribution 8033/3258 ≈ ±2.47 plies by construction.
        // Runs AFTER MakePublicMove, so
        // pos.SideToMove is the OPPONENT; butterfly is indexed by the MOVER's
        // side → `1 - pos.SideToMove`. The contHist slices were fetched
        // pre-make (mover's slices), so their references are already correct.
        // [ ] the noisy leg skips this term: butterfly + continuation
        // history is a QUIET-move signal (captures never write it).
        if (!lmrV1NoisyCapture)
        {
            int side = 1 - pos.SideToMove;
            int historyScore = _td.ButterflyHistory[SearchHeuristics.ButterflyIndex(side, m.From, m.To)];
            if (contHist != null) historyScore += contHist[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
            if (contHist2 != null) historyScore += contHist2[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
            if (contHist4 != null) historyScore += contHist4[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
            if (contHist6 != null) historyScore += contHist6[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
            // `UseLmrHistoryPrecision` switches
            // the term to multiply-before-divide (sub-ply precision); OFF keeps the
            // legacy divide-first truncation bit-identically.
            reduction1024 -= SearchHeuristics.LmrHistoryTerm1024(
                historyScore, quiet: true, precise: UseLmrHistoryPrecision);
        }

        // ───────────────────────────────────────────────────────────────────────────────
        // MODULATING TERM 4: Cut Node → Reduce MORE (+1 ply)
        // ───────────────────────────────────────────────────────────────────────────────
        // A "cut node" is a node where we predict a beta cutoff (fail high). At cut nodes,
        // we only need to find ONE move that refutes the position (beats beta); we don't
        // need to find the absolute best move. This makes late moves at cut nodes even
        // less critical than usual — if the first few moves didn't cut, the late ones are
        // unlikely to either.
        //
        // This fires ~30-40% of the time (the cutNode flag is propagated through the tree
        // via the PVS framework), which is appropriate for a "reduce MORE" term.
        //
        // Design note: Cut-node prediction is heuristic (based on the parent node's search
        // behavior), so it's not always correct. But statistically, nodes flagged as cut
        // nodes do fail high more often than random nodes, making this a useful signal.
        //
        // PHASE 3c: UseCutNode currently disabled during investigation, so this term won't fire
        if (UseCutNode && cutNode)
        {
            reduction1024 += 1 * LmrUnit; // +1.0 ply
        }

        // ───────────────────────────────────────────────────────────────────────────────
        // MODULATING TERM 5: PV Node → Reduce LESS (−1 ply)
        // ───────────────────────────────────────────────────────────────────────────────
        // A PV (Principal Variation) node is a node searched with a full [alpha, beta]
        // window (not a zero-window scout). These are rare — typically 1-5% of all nodes
        // in the tree. PV nodes represent the main line of play (the expected best
        // continuation from the current position), so they require higher search accuracy.
        //
        // This fires ~1-5% of the time (only at PV nodes), which is the RIGHT frequency
        // for a "reduce LESS" term. Compare to the failed "−1 for improving" term which
        // fired ~50% of the time and canceled the base reduction.
        //
        // Design note: We check isPvNode (beta > alpha + 1), not isRoot, because root
        // nodes are always PV but not all PV nodes are root. The PV extends several plies
        // deep into the tree.
        if (isPvNode)
        {
            reduction1024 -= 1 * LmrUnit; // −1.0 ply
        }

        // ───────────────────────────────────────────────────────────────────────────────
        // MODULATING TERM 6: Checking Move → Reduce LESS (−1 ply)
        // ───────────────────────────────────────────────────────────────────────────────
        // A move that gives check (the opponent's king is in check after the move) is
        // forcing — the opponent MUST respond to the check, which limits their options.
        // Forcing moves are more likely to be critical than quiet non-checking moves, even
        // if they appear late in the move order.
        //
        // This check is performed BEFORE the move (via Position.GivesCheck, a make-free
        // oracle verified against 210k positions). We guard the LMR block with !givesCheck
        // at the top, but this term is included here for completeness and documentation.
        //
        // In practice, this term never fires because givesCheck moves are excluded from
        // the LMR block entirely. It's listed here to document the design: IF we later
        // allow checking moves into LMR (with a separate depth-scaled reduction), this
        // term would ensure they're reduced less than non-checking moves.
        //
        // Frequency: ~5-10% of quiet moves give check, which is appropriate for a "reduce
        // LESS" term. However, the current implementation excludes these moves from LMR
        // entirely, so this term is dormant.
        // if (givesCheck) { reduction1024 -= 1 * LmrUnit; } // −1.0 ply (DORMANT: excluded)

        // ───────────────────────────────────────────────────────────────────────────────
        // MODULATING TERM 7: Killer or Counter Move → Reduce LESS (−1 ply)
        // ───────────────────────────────────────────────────────────────────────────────
        // Killer moves (moves that caused beta cutoffs at the same depth in sibling nodes)
        // and counter moves (the best response to the opponent's last move) are stored
        // heuristics that help move ordering. If a move matches a killer or counter, it's
        // more likely to be strong than a random late move, even if its history score is
        // not exceptional.
        //
        // This fires ~2-4 times per node (4 killer slots + 1 counter move), which is
        // appropriate for a "reduce LESS" term (total ~5-10% of quiet moves).
        //
        // Design note: We check against the pre-extracted killers and counterMove. This
        // is a simple equality check (Move.Equals), not a contains-scan, so the overhead
        // is negligible.
        bool isKillerOrCounter = false;
        if (ply < 256) // Killers are indexed by ply
        {
            var killers = _killers[ply];
            for (int i = 0; i < killers.Length; i++)
            {
                if (m.Equals(killers[i]))
                {
                    isKillerOrCounter = true;
                    break;
                }
            }
        }
        if (!isKillerOrCounter && !counterMove.IsNone && m.Equals(counterMove))
        {
            isKillerOrCounter = true;
        }

        if (isKillerOrCounter)
        {
            reduction1024 -= 1 * LmrUnit; // −1.0 ply
        }

        // ───────────────────────────────────────────────────────────────────────────────
        // FINAL REDUCTION: Convert from 1024ths back to whole plies and apply bounds
        // ───────────────────────────────────────────────────────────────────────────────
        // Divide the accumulated fixed-point reduction by LmrUnit to get whole plies.
        // Truncation toward zero matches standard integer division behavior.
        //
        // Bounds:
        // - reduction cannot exceed newDepth (can't reduce below depth 0)
        // - reduction cannot be negative (negative values are clamped to 0)
        //
        // Typical reductions at depth 20, move #16:
        // Base (ln×ln): 4.8 plies
        // + not improving: +1.0 → 5.8 plies
        // + opponent weak: +1.0 → 6.8 plies
        // + cut node: +1.0 → 7.8 plies
        // − good history (e.g., +8192): −1.0 → 6.8 plies
        // Net: 6-8 ply reduction for a late move at depth 20 in a won position.
        reduction = reduction1024 / LmrUnit;

        // Cap reduction to never exceed the remaining depth (floor at depth 0)
        if (reduction > newDepth) reduction = newDepth;

        // `UseLmrReductionFloor` keeps a reduced
        // v1 child at >= 2 plies (the design reference's `min(reduction, depth - 2)` table
        // floor): a move the reduction would otherwise hand to quiescence at ply 0
        // or 1 is searched deeper. DEFAULT OFF: the legacy clamp above is final.
        if (UseLmrReductionFloor)
        {
            int reductionFloor = newDepth - 2;
            if (reductionFloor < 0) reductionFloor = 0;
            if (reduction > reductionFloor) reduction = reductionFloor;
        }
         
        // Clamp negative reductions to 0 (no "negative reduction" = extension)
        if (reduction < 0) reduction = 0;
    
        return reduction;
    }
}
