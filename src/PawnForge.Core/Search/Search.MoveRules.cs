// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · move-loop rules: history score, SEE pruning, late/history/futility pruning,
// bad-noisy pruning and the negative extension
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using System.Numerics;
using PawnForge.Core.Board;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// The combined, clamped history score of a move before it is made: butterfly plus half of
    /// each continuation slice for a quiet move, the capture history for a capture. It feeds the
    /// SEE-pruning history refund, the LMR-v2 history and futile terms and the futility and
    /// history-pruning formulas, so it is computed whenever one of those consumers is live and
    /// is 0 otherwise.
    /// </summary>
    private int ComputeMoveHistoryScore(Position pos, in NodeContext c, Move m, bool isCapture)
    {
        bool lmrV2Handled = c.LmrV2Handled;
        short[]? contHist = c.ContHist;
        short[]? contHist2 = c.ContHist2;
        short[]? contHist4 = c.ContHist4;
        short[]? contHist6 = c.ContHist6;

        // LMR v2 state for THIS move. The combined history score is computed
        // PRE-move (pos.SideToMove is still the mover here — the same side the history
        // tables are indexed by, so no 1-SideToMove flip is needed at this point). It is
        // consumed by the SEE thresholds (below), the LMR v2 history/futile terms, and
        // the / the reference futility/history-pruning formulas. Clamped to the reference's quiet
        // history range (±8033): PawnForge's tables run to ±200000 and every consumer of
        // this value expects the reference's magnitude scale.
        int lmrHistoryScore = 0;
        // The combined clamped history score is also
        // the input of the SEE-pruning history refund (the reference's seeThreshold subtracts
        // hist/divisor), so it must be computed whenever ANY of its consumers is live.
        // Pre-change only the LMR-v2 path computed it, which made the history refund
        // silently dead without UseLmrV2 — the reach arm needs it on the live v1
        // schedule. The computation itself is a set of pure reads; nothing consumes it
        // unless a consumer is enabled.
        // `UseLinearFutilityMargin` consumes it too
        // (the reference's `+ hist/98` term in the linear futility margin).
        if (lmrV2Handled || UseRefSeeThresholds || UseSeeReach || UseLinearFutilityMargin)
        {
            if (!isCapture)
            {
                lmrHistoryScore = _td.ButterflyHistory[SearchHeuristics.ButterflyIndex(pos.SideToMove, m.From, m.To)];
                if (contHist != null) lmrHistoryScore += contHist[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
                if (contHist2 != null) lmrHistoryScore += contHist2[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
                if (contHist4 != null) lmrHistoryScore += contHist4[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
                if (contHist6 != null) lmrHistoryScore += contHist6[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
            }
            else
            {
                // Pre-move victim determination: a normal capture takes whatever stands on
                // the target square; en passant always removes a pawn.
                int attackerIdx = PieceToIndex(pos.GetMovingPiece(m));
                int victimIdx = m.IsEnPassant ? 0 : pos.GetPieceAt(m.To).ToIndex();
                if (attackerIdx >= 0 && attackerIdx < 6)
                {
                    lmrHistoryScore = _td.CaptureHistory[SearchHeuristics.CaptureIndex(attackerIdx, m.To, victimIdx)];
                }
            }
            lmrHistoryScore = Math.Clamp(lmrHistoryScore, -LmrV2HistoryClamp, LmrV2HistoryClamp);
        }
        return lmrHistoryScore;
    }

    /// <summary>
    /// SEE-based move-loop pruning, decided before the move is made: a losing capture or a
    /// hanging quiet move is skipped at shallow depth. The thresholds scale with depth and are
    /// relaxed by the move's history. Never prunes the first move of a node, a PV node, a node in
    /// check, a promotion or a king move.
    /// </summary>
    /// <returns>True when the move is to be skipped.</returns>
    private bool SeePrunesMove(Position pos, in NodeContext c, Move m, bool isCapture, bool isPromotion, int depth,
        int legalMoves, int lmrHistoryScore)
    {
        bool isPvNode = c.IsPvNode;
        bool inCheck = c.InCheck;

        int seeCeiling = UseRefSeeThresholds ? SeePruningMaxDepth : Math.Min(SeePruningMaxDepth, 4);
        if (UseSeeReach && SeeReachMaxDepth > seeCeiling) seeCeiling = SeeReachMaxDepth;
        if (depth <= seeCeiling && !inCheck && !isPvNode && legalMoves > 0)
        {
            if (isCapture)
            {
                int seeThreshold = UseSeeReach
                    ? SeeReachNoisyMargin * depth * depth - lmrHistoryScore / SeeReachHistoryDivisor
                    : (UseRefSeeThresholds
                        ? SeeNoisyMargin * depth * depth - lmrHistoryScore / SeeHistoryDivisor
                        : -50);
                if (!pos.SeeGe(m, seeThreshold)) return true;
            }
            else if (!isPromotion)
            {
                // CRITICAL FIX: Do not prune King moves with SEE
                // SEE might be inaccurate for King safety or we might miss evasions
                Piece p = pos.Mailbox[m.From];
                if (p != Piece.WK && p != Piece.BK)
                {
                    int seeThreshold = UseSeeReach
                        ? SeeReachQuietMargin * depth - lmrHistoryScore / SeeReachHistoryDivisor
                        : (UseRefSeeThresholds
                            ? SeeQuietMargin * depth - lmrHistoryScore / SeeHistoryDivisor
                            : -100);
                    if (!pos.SeeGe(m, seeThreshold)) return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// The three move-loop prunings that run after the move is made and counted: late-move
    /// pruning (too many quiet moves tried), history pruning (a quiet move with very poor
    /// history) and futility pruning (a quiet non-pawn move when the evaluation is far below
    /// alpha). Each can also tell the picker to stop serving quiet moves. Never reached for the
    /// first move, a PV node, a node in check, a capture or a promotion.
    /// </summary>
    /// <param name="reducedDepth">Depth minus the move's LMR reduction (the gate of the deeper rules).</param>
    /// <param name="moverSide">The side that plays the move (0 = white): the history tables are indexed by it.
    /// The rule runs either before the move is made (<c>pos.SideToMove</c>) or after it (<c>1 - pos.SideToMove</c>).</param>
    /// <returns>True when the move is to be skipped.</returns>
    private bool PrunesLateMove(Position pos, in NodeContext c, in MoveInfo mi, ref MovePicker picker, int depth,
        int reducedDepth, int legalMoves, int quietMoveCount, int alpha, int moverSide)
    {
        int ply = c.Ply;
        bool isPvNode = c.IsPvNode;
        bool inCheck = c.InCheck;
        bool improving = c.Improving;
        int staticEval = c.StaticEval;
        int beta = c.Beta;
        bool lmrV2Handled = c.LmrV2Handled;
        short[]? contHist = c.ContHist;
        short[]? contHist2 = c.ContHist2;
        short[]? contHist4 = c.ContHist4;
        short[]? contHist6 = c.ContHist6;
        Move m = mi.Move;
        bool isCapture = mi.IsCapture;
        bool isPromotion = mi.IsPromotion;
        bool givesCheck = mi.GivesCheck;
        Piece movingPiece = mi.MovingPiece;
        int lmrHistoryScore = mi.HistoryScore;

        // Late Move Pruning (History Pruning)
        // If quiet move, and we searched enough QUIET moves, and depth is low -> skip
        // Runs AFTER make-move + counter increment (was before), and is
        // additionally gated by `legalMoves > 1` so the first legal move at this node is
        // never pruned (mirrors the design reference's `expandedNodes == 1` exemption).
        if (UseLateMovePruning && !inCheck && !isCapture && !isPromotion && !isPvNode
            && legalMoves > 1)
        {
            if (UseRefLmp || UseFormulaLmp)
            {
                // ── the reference's LMP (lmp*, ──────────
                // Linear thresholds against the TOTAL legal-move count (the reference compares his
                // moveCount, which includes captures): (3 + 38·d)/10 normally,
                // (1 + 83·d)/10 when "optimistic" (improving or eval ≥ beta — we can afford
                // to look at more candidate moves when the position trends our way). At
                // depth ≤ 8 — vs the legacy ceiling of 4.
                // `UseFormulaLmp` carries exactly this formula (verified constants 38/83); it shares
                // the path with the legacy toggle `UseRefLmp`, so the two
                // are behaviourally identical — run ONE as the arm, never both.
                if (depth <= RefLmpDepth)
                {
                    bool optimistic = (UseImprovingFlag && improving) || staticEval >= beta;
                    int lmpThreshold = optimistic
                        ? (RefLmpImpBase + RefLmpImpScale * depth) / 10
                        : (RefLmpBase + RefLmpScale * depth) / 10;
                    if (legalMoves >= lmpThreshold)
                    {
                        picker.SkipQuiets();
                        return true;
                    }
                }
            }
            else
            {
             // LMP limits 3/6/12/24 (depth 1..4)
             int lmpThreshold = LmpLimitByDepth[Math.Min(depth, LmpLimitByDepth.Length - 1)];
             // Not improving -> halve (texel's badPrevMove variant 2/4/7/15):
             // the position is trending down, so spending nodes on many late
             // quiet tries is less likely to pay off.
             if (UseImprovingFlag && !improving)
             {
                 lmpThreshold = Math.Max(1, lmpThreshold / 2);
                 if (lmpThreshold < 1) lmpThreshold = 1;
             }
             // Follow-up: quietMoveCount is now incremented BEFORE this check
             // (inclusive of the current move), matching the design reference's post-increment
             // `expandedNodes > LMP[depth]` convention. Using `>=` here (as before the
             // restructuring, when quietMoveCount was still pre-increment) would prune one
             // quiet move too early — an off-by-one that was caught by MateInFourTests
             // failing to find a mate that depends on a quiet move at exactly the threshold
             // boundary. `>` restores the original "keep quiet moves 1..threshold" behavior.
              if (depth <= LmpMaxDepth && quietMoveCount > lmpThreshold) // Count only quiet moves, not captures
              {
                  picker.SkipQuiets(); // LMP: stop trying remaining quiets for this node
                  return true;
              }
            }
        }

        // History Pruning: prune quiet moves with very poor history
        if (UseRefHistoryPruning && lmrV2Handled && !isPvNode && !isCapture && !isPromotion
            && !inCheck && legalMoves > 1)
        {
            // ── the reference's history pruning (hp*, ────
            // Threshold scales with the NOMINAL depth (hpMargin·depth + hpOffset =
            // −2366·depth − 1007) but the GATE is REDUCED depth ≤ hpMaxDepth (5): a late
            // quiet move already reduced to reducedDepth ≤ 5 at nominal depth 10 is still
            // history-pruned. The trigger aborts all remaining quiets (the reference's
            // skipQuiets). History score is the combined, clamped v2 score computed above.
            if (reducedDepth <= RefHpMaxDepth
                && lmrHistoryScore < RefHpMargin * depth + RefHpOffset)
            {
                picker.SkipQuiets();
                return true;
            }
        }
        else if (depth <= HistPruneMaxDepth && !isPvNode && !isCapture && !isPromotion && !inCheck && legalMoves > 1)
        {
            // This block now runs AFTER MakePublicMove(m), so pos.SideToMove is
            // the OPPONENT (side-to-move flips on every make-move). ButterflyHistory is
            // indexed by the side that MADE the move (see the convention established by
            // UpdateHistory(pos.SideToMove, ...), which is called only after UnmakePublicMove
            // has restored the mover's turn) — so this must read `1 - pos.SideToMove`, not
            // `pos.SideToMove`, to stay consistent with every other ButterflyHistory access.
            int side = moverSide;
            int historyScore = _td.ButterflyHistory[SearchHeuristics.ButterflyIndex(side, m.From, m.To)];

            // Continuation history bonuses (1-ply, 2-ply, 4-ply, 6-ply - Req 2)
            if (contHist != null)
            {
                historyScore += contHist[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
            }
            if (contHist2 != null)
            {
                historyScore += contHist2[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
            }
            if (contHist4 != null)
            {
                historyScore += contHist4[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
            }
            if (contHist6 != null)
            {
                historyScore += contHist6[SearchHeuristics.CellIndex(m.From, m.To)] / 2;
            }

            // Threshold margin: HistPruneMargin (Track 2 lever, default 2000)
            // keeps depth-3 threshold at -6000 (<= 7500 cap per Req 2.2)
            int historyThreshold = -HistPruneMargin * depth;
            
            if (historyScore < historyThreshold)
            {
                // ── Skip-fans (the reference ──
                // When UseSkipFans is ON, the tripped threshold aborts ALL remaining quiet
                // moves of this node — the already-computed "these quiets are historically
                // bad" signal is reused for the whole stage instead of being thrown away
                // and re-derived one move at a time. `picker.SkipQuiets` skips the
                // remaining QUIET stages only (killers/countermove have already been
                // emitted; the TT move is stage 0; bad noisies continue through the
                // SEE-prune path), matching the reference's `movePicker.skipQuiets(true)`.
                // The default (OFF) keeps the pre-change skip-one behaviour bit-identically.
                if (UseSkipFans) picker.SkipQuiets();
                // PRUNE this historically very bad move
                return true;
            }
        }

        // ═══════════════════════════════════════════════════════════════════════════════════
        // Move-Loop Futility Pruning
        // ═══════════════════════════════════════════════════════════════════════════════════
        // Skip quiet non-pawn moves at shallow depths when the static evaluation is significantly
        // below alpha. This pruning addresses positions where the evaluation deficit is so large
        // that ordinary quiet moves (those that don't immediately change material or create forcing
        // threats) cannot realistically close the gap within the remaining search depth.
        //
        // CHESS PRINCIPLE: Quiet moves that preserve the current material balance and pawn
        // structure typically improve the evaluation gradually (10-50 cp per move). When the
        // current position is evaluated at, say, -400 cp and we need to reach 0 cp (alpha) to
        // improve our best line, a quiet knight reposition or king shuffle is almost never the
        // solution—we need a tactical blow (capture, promotion, or critical pawn push). Rather
        // than waste search nodes on moves that won't bridge the gap, we skip them and focus
        // computational effort on more promising branches of the tree.
        //
        // FORMULA: A move is pruned when staticEval + depth × FutilityMargin < alpha
        // - staticEval: Current position's evaluation from our perspective
        // - depth: Remaining search depth (plies to horizon)
        // - FutilityMargin: Centipawn allowance per ply (default 120 cp)
        // - alpha: Lower bound on the score we need to improve our position
        //
        // EXAMPLE: At depth 5, alpha = 0, staticEval = -500, margin = 120:
        // Test: -500 + (5 × 120) = -500 + 600 = +100
        // Since +100 > 0 (alpha), this move would NOT be pruned (within striking distance).
        // But if staticEval were -700: -700 + 600 = -100 < 0 → PRUNE (too far behind).
        //
        // WHY NON-PAWN MOVES ONLY:
        // Pawn moves are excluded from this pruning because they irreversibly alter the position:
        // • Pawns cannot move backward, making every pawn push a permanent commitment
        // • A single pawn move can create a passed pawn, open a critical file, or unlock a piece
        // • Pawn breaks (e.g., e5 in the French Defense) can transform a losing position into
        // a winning attack, even when the static evaluation is deeply negative
        // • Defensive pawn pushes (e.g., h6 preventing back-rank mate threats) may be the only
        // move that holds the position, regardless of the evaluation gap
        //
        // In contrast, piece moves (knight, bishop, rook, queen, king) to non-capturing squares
        // are more often reversible in their strategic impact: a knight that retreats to d2 can
        // later return to f3; a king that shuffles on g1-h1 does not fundamentally change the
        // position's assessment. These are the moves we can safely skip when far below alpha.
        //
        // SAFETY GUARDS (all checked before entering this block):
        // • !inCheck: When in check, every legal move is potentially the only escape; we cannot
        // afford to skip any move without risking missing the sole defensive resource.
        // • !isPvNode: Principal variation nodes (full alpha-beta window) require exhaustive
        // search for accuracy; pruning at PV nodes would risk cutting the best line.
        // • !isCapture: Captures immediately change material and can swing the evaluation by
        // hundreds of centipawns in a single move; they must always be searched.
        // • !isPromotion: Promoting a pawn to a queen (or underpromotion to knight for tactics)
        // is a game-changing event that bypasses normal evaluation logic entirely.
        // • depth <= FutilityMaxDepth: Beyond depth 7-9, the evaluation becomes less reliable
        // (we're further from the horizon where tactics resolve),
        // and the margin formula becomes less accurate.
        // • legalMoves > 1: never prune the first legal move at a node (mirrors
        // the design reference's `expandedNodes == 1` exemption). Guarantees every node
        // fully searches at least one real candidate.
        //
        // DESIGN NOTE: This pruning fires AFTER the make-move operation (moved here as part of
        // so the legal-move counter can increment before this check runs — see
        // the large comment block above the SEE-pruning check), using the static evaluation
        // computed before the move and the piece type captured into `movingPiece` BEFORE
        // MakePublicMove ran (pos.Mailbox[m.From] would now read the square the piece just
        // vacated, which is stale/empty post-move — movingPiece is the correct pre-move value
        // and must be reused here rather than re-reading the mailbox). We do NOT check whether
        // the move gives check (givesCheck) because checking moves are rare enough and
        // high-value enough that the small risk of pruning one is outweighed by the node
        // savings from pruning hundreds of quiet non-checking moves.
        //
        // INTERACTION WITH OTHER PRUNING:
        // • Complements Reverse Futility Pruning (RFP): RFP prunes the entire node when eval
        // is far ABOVE beta (we're already too good). Futility pruning addresses the mirror
        // case: eval is far BELOW alpha (we're too far behind).
        // • Works alongside Late Move Pruning (LMP): LMP prunes based on move count (skip late
        // quiets after we've tried the most promising ones). Futility pruning prunes based on
        // evaluation deficit (skip any quiet that can't close the gap), so a "promising" move
        // by LMP's ordering heuristics can still be futile if the eval gap is insurmountable.
        // • History Pruning (above) prunes historically bad moves at any eval. Futility pruning
        // prunes ALL quiet non-pawn moves when eval is critically low, regardless of history.
        //
        // REFERENCES: This pruning technique is a standard component of modern alpha-beta engines,
        // documented in the Chess Programming Wiki under "Futility Pruning" (move-loop variant)
        // and used across reference engines of all strengths. The principle
        // was formalized in computer chess literature in the early 2000s as part of the family of
        // "forward pruning" techniques that reduce the search tree by skipping moves unlikely to
        // affect the final result.
        // ═══════════════════════════════════════════════════════════════════════════════════
        if (UseFutilityPruning && !inCheck && !isPvNode && !isCapture && !isPromotion
            && legalMoves > 1)
        {
            // Identify pawn moves: pawns are the only piece type we must NOT prune, even when
            // the evaluation is deeply negative, because of their strategic irreversibility.
            // Uses movingPiece (captured pre-move above), NOT pos.Mailbox[m.From] (which is
            // now stale/empty post-move — see the DESIGN NOTE above).
            bool isPawn = (movingPiece == Piece.WP || movingPiece == Piece.BP);

            // : the reference's formula gates on REDUCED depth (depth − LMR
            // reduction) — a late move the reduction already sent near the horizon is
            // futility-pruned even at nominal depth 10. The margin also scales with
            // reducedDepth (82/ply), shrinks as more moves are searched (−4/move), and
            // widens with the move's history (+hist/98). Legacy path: the flat
            // 96 + 68·depth + 4·moves formula at NOMINAL depth ≤ FutilityMaxDepth.
            bool useRefFutility = UseRefFutilityFormula && lmrV2Handled;
            bool futilityGate = useRefFutility
                ? (UseFutilityReducedDepthGate
                      ? reducedDepth <= RefFpDepth                       // deep gate
                      : depth <= RefFpDepth)                             // nominal-depth gate (tactical-safe)
                : depth <= FutilityMaxDepth;
            if (futilityGate)
            {
                // Apply the futility condition: if this is NOT a pawn move, and the static
                // evaluation plus the scaled margin is still below alpha, skip this move
                // entirely (the reference formula: 108 + 82·reducedDepth + hist/98 − 4·moves,
                //.
                // `UseLinearFutilityMargin` (default OFF)
                // replaces the texel step cells with the SAME linear shape on the LIVE
                // path, but on NOMINAL depth and with the legacy `< alpha` comparator:
                // 108 + 82·depth + hist/98 − 4·legalMoves (the reference's
                // fpMargin/fpScale/fpHistDivisor/fpMoveMultiplier values). The linear
                // form extends reach inside the shipped `depth ≤ FutilityMaxDepth(7)` gate
                // (≈682 cp at d7 vs the texel 334 cap) and lets a good quiet widen the
                // tolerance. This is a MARGIN-SHAPE arm, not the reducedDepth-gated 
                // behaviour (UseRefFutilityFormula).
                int futilityMargin = useRefFutility
                    ? FutilityMargin + FutilityScale * reducedDepth
                      + lmrHistoryScore / FutilityHistDiv - legalMoves * FutilityMoveMult
                    : UseLinearFutilityMargin
                        ? FutilityMargin + FutilityScale * depth
                          + lmrHistoryScore / FutilityHistDiv - legalMoves * FutilityMoveMult
                        : FutMarginByDepth[Math.Min(depth, FutMarginByDepth.Length - 1)]; // per-depth margins (61/144/268/334)
                bool futilityTriggers = useRefFutility
                    ? staticEval + futilityMargin <= alpha   // fail-high gate
                    : staticEval + futilityMargin < alpha;   // legacy: <
                if (!isPawn && futilityTriggers)
                {
                    picker.SkipQuiets(); // LMP: stop trying remaining quiets for this node
                    // Skip this move: too far below alpha to matter
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Bad-noisy pruning: when the static evaluation plus a margin says that even a winning capture
    /// cannot lift the score to alpha, the first losing capture ends the move loop (all later
    /// captures are worse). The margin becomes the node's score floor.
    /// </summary>
    /// <returns>True when the move loop is to stop.</returns>
    private bool BadNoisyStopsLoop(in NodeContext c, in MoveInfo mi, int depth, int alpha, int legalMoves, ref int bestValue)
    {
        bool inCheck = c.InCheck;
        int staticEval = c.StaticEval;
        bool isCapture = mi.IsCapture;
        bool captureLosesSee = mi.CaptureLosesSee;

        if (UseBadNoisyPruning && !inCheck && depth < BnpDepth
            && isCapture && captureLosesSee)
        {
            int bnpMargin = staticEval + BnpScale * depth + BnpOffset * legalMoves / BnpDivisor;
            if (bnpMargin <= alpha)
            {
                if (Math.Abs(bestValue) < 30000 && bestValue <= bnpMargin)
                {
                    bestValue = bnpMargin; // fail-soft floor (the reference sets bestScore = margin)
                }
                return true; // break, not continue — no remaining move can save this node
            }
        }
        return false;
    }

    /// <summary>
    /// Negative extension: a suspicious move (a losing capture, or a quiet move with very poor
    /// history) is searched one ply shallower. Called after the move is made.
    /// </summary>
    /// <returns>0 or -1 plies.</returns>
    private int NegativeExtensionOf(Position pos, in NodeContext c, in MoveInfo mi, int depth)
    {
        int extension = 0;
        bool isPvNode = c.IsPvNode;
        bool inCheck = c.InCheck;
        Move m = mi.Move;
        bool isCapture = mi.IsCapture;
        bool isPromotion = mi.IsPromotion;
        bool givesCheck = mi.GivesCheck;
        bool captureLosesSee = mi.CaptureLosesSee;

        // Negative Extensions: reduce depth for suspicious moves
        // Reduce depth for moves that look suspicious (bad SEE or bad history)
        // de-stacking: gated behind UseNegativeExtensions (default ON = current behavior;
        // SPRT arm turns it OFF to recover the depth/NPS spent on this PF-only layer).
        if (UseNegativeExtensions && depth >= 3 && !isPvNode && !inCheck)
        {
            if (!givesCheck)
            {
                if (isCapture)
                {
                    // Reduce depth for bad captures (SEE < 0).
                    // Uses the pre-move-computed `captureLosesSee` (cached above,
                    // before pos.MakePublicMove(m) ran) instead of re-calling pos.SeeGe(m, 0)
                    // here, which would evaluate SEE on a POST-move board — see the FIX note
                    // at the `captureLosesSee` declaration for why that was wrong.
                    if (captureLosesSee)
                    {
                        extension -= 1;
                    }
                }
                else if (!isPromotion)
                {
                    // For quiet moves, check history
                    // This code runs AFTER
                    // pos.MakePublicMove(m), so pos.SideToMove is the OPPONENT, not the side
                    // that played m. Must use `1 - pos.SideToMove` (the mover's side) to read
                    // the correct ButterflyHistory table — same defect as LMR Term 3 above.
                    int side = 1 - pos.SideToMove;
                    // HIST1 (2026-09-10): threshold recalibrated for the gravity-bounded
                    // ±8033 scale (was −5000 on the ±200,000 scale = 2.5 % of cap; −3000
                    // ≈ 37 % of the new cap — a genuinely bad quiet under the linear
                    // 200·d malus).
                    if (_td.ButterflyHistory[SearchHeuristics.ButterflyIndex(side, m.From, m.To)] < -3000)
                    {
                        extension -= 1; // Reduce depth for historically bad move
                    }
                }
            }
        }
        
        return extension;
    }
}
