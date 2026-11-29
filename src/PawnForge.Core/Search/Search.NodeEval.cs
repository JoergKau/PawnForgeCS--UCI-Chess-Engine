// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · the node's evaluation stage: raw and corrected static evaluation, table
// score, hindsight depth adjustment, quiet-order pre-bonus and the improving flag
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using PawnForge.Core.Board;
using PawnForge.Core.TranspositionTable;
using TTable = PawnForge.Core.TranspositionTable.TTable;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// Evaluates the node and prepares everything the pruning decisions read: the raw static
    /// evaluation (reused from the table entry when it carries one), the corrected evaluation
    /// (correction history, then a consistent stored score), the hindsight depth adjustment, the
    /// dynamic pre-bonus of the previous quiet move, and the improving flag.
    /// </summary>
    /// <param name="depth">Remaining depth; may change by the hindsight adjustment.</param>
    /// <param name="verificationSearch">True inside a ProbCut verification (no previous-move context).</param>
    /// <param name="probe">The table entry of the position (meaningful when <paramref name="hadProbe"/>).</param>
    /// <param name="rawStaticEval">The network's evaluation without any correction (cached in the table).</param>
    /// <param name="staticEval">The evaluation the pruning decisions use.</param>
    /// <param name="prevMove">The move that produced the node (none in a verification search).</param>
    /// <param name="prevPieceIndex">The piece type that made <paramref name="prevMove"/>, or -1.</param>
    /// <param name="evalComplexity">Sum of the squared correction terms (the LMR complexity input).</param>
    /// <param name="improving">Whether the evaluation rose compared with two plies earlier.</param>
    private void EvaluateNode(Position pos, ref int depth, int ply, bool isRoot, bool isPvNode, bool inCheck,
        bool verificationSearch, bool hadProbe, in TTEntry probe, bool allowTTCutoff, out int rawStaticEval,
        out int staticEval, out Move prevMove, out int prevPieceIndex, out int evalComplexity, out bool improving)
    {
        // ─── Static Evaluation (Phase 5a: reuse the TT-cached eval; reorder) ───────────
        // The TT has now already been probed and any cutoff taken ABOVE this point, so the
        // expensive static evaluation runs ONLY on nodes that actually keep searching — never on a
        // node that just cut off. (That was: the eval used to be computed before the probe
        // and was thrown away on every TT-cutoff node.) On a TT hit whose entry carries a cached
        // eval we reuse it verbatim (Phase 5a — the reference's design): the raw static eval is
        // deterministic per position, so the reused value is bit-identical to a fresh Evaluate,
        // making this a pure speed win, not a behavioural change. On a miss we compute it once here;
        // it is written back into this node's TT entry at the Store below, so future visits (this
        // search or a transposition) can reuse it.
        //
        // NOTE (in-check nodes): the eval is STILL computed when in check (it feeds the
        // `improving` flag below, which is not !inCheck-gated), so `rawStaticEval` is a real value
        // here either way. It is only the STORE that suppresses caching on in-check nodes
        // (`inCheck ? TTable.NoStaticEval : rawStaticEval` below), because the raw eval of an
        // in-check position would be reused incorrectly if a later visit probes from a quieter
        // context.
        rawStaticEval = (hadProbe && probe.StaticEval != TTable.NoStaticEval)
            ? probe.StaticEval
            : EvaluateCached(pos);
        staticEval = rawStaticEval;

        // Previous move + its mover, needed by the correction history's countermove (piece-to)
        // term below and by move ordering further down. Hoisted here from the move-ordering
        // block (it has no dependency on anything in between). Pure reads of the node's own
        // state — recursion-safe.
        prevMove = verificationSearch ? Move.None : pos.LastMove;
        prevPieceIndex = -1;
        if (!prevMove.IsNone)
        {
            // The piece that MADE the previous move, the reference's `sse.piece`: the PRE-move
            // moving piece. In the current node's board it now sits on prevMove.To — except
            // after a promotion, where the mover was a pawn (the reference stores the pre-promotion
            // piece, so must we).
            prevPieceIndex = prevMove.Promoted != 0
                ? 0 // pawn
                : pos.PieceToIndex(pos.GetPieceAt(prevMove.To));
        }

        // LMR v2 complexity accumulator (term (h)); populated by the correction-history
        // block just below, consumed by the LMR block in the move loop. Local on purpose — see
        // the note there (recursion safety).
        evalComplexity = 0;

        // Correction History: apply learned correction to the static evaluation before pruning decisions.
        // Adjusts staticEval based on past search diffs stored for this pawn structure hash key (PawnKey & 16383).
        // Using PawnKey allows learned corrections to generalize across positions with identical pawn structures.
        // NOTE: only the *corrected* copy (staticEval) is used by the heuristics below; the RAW value
        // (rawStaticEval) is what gets cached in the TT, matching the reference's rawStaticEval semantics so
        // cached evals stay correction-free and reusable across positions that share a key.
        if (UseCorrectionHistory && depth > 0 && !inCheck)
        {
            if (UseRefCorrectionHistory)
            {
                // ── reference-style 4-term correction history
                // (a faithful port) ─────────────────────────────────
                // correction = (pawn·99 + nonPawnW·100 + nonPawnB·100 + counter·96) / 64
                // the reference gates the correction on ttMove == null — a TT hit means a cached
                // score for this exact position exists, so the statistical correction is
                // unnecessary noise. PF's ttMove is extracted further below, so the same
                // condition is computed here from the probe data (hadProbe && BestMove set).
                bool hasTtMove = hadProbe && !probe.BestMove.IsNone;
                evalComplexity = 0;
                if (!hasTtMove)
                {
                    int side = pos.SideToMove;
                    // the reference applies per-term WEIGHTS as percentages (config.corrPawnWeight
                    // = 99, corrNonPawnWeight = 100, corrCounterWeight = 96 — i.e. ×99/100,
                    // ×100/100, ×96/100), THEN divides the sum by SCALE (64). Each table
                    // value is clamped to ±2048, so the total correction is bounded by
                    // 2048·(99+100+100+96)/100/64 ≈ ±127 cp.
                    int pawn = _td.CorrectionPawn[side][(int)(pos.PawnKey & 16383)] * 99 / 100;
                    int white = _td.CorrectionNonPawn[0][side][(int)(pos.NonPawnKeyWhite & 16383)] * 100 / 100;
                    int black = _td.CorrectionNonPawn[1][side][(int)(pos.NonPawnKeyBlack & 16383)] * 100 / 100;
                    // Countermove (piece-to) term: the reference reads the PREVIOUS move's
                    // (piece, to-square) for the side to move.
                    // prevMove is the move made one ply earlier (side-flipped mover), so the
                    // mover's side is 1 - pos.SideToMove.
                    int counter = 0;
                    if (ply > 0 && !prevMove.IsNone)
                    {
                        counter = _td.CorrectionCont[side][prevPieceIndex][prevMove.To] * 96 / 100;
                    }
                    evalComplexity = pawn * pawn + white * white + black * black + counter * counter;
                    int corr = (pawn + white + black + counter) / 64;
                    staticEval += corr;
                    staticEval = Math.Clamp(staticEval, -29999, 29999);
                }
            }
            else
            {
            const int W = 512; // 16384 / W = 32 cp max correction (<= 50 cp cap)
            int idx = (int)(pos.PawnKey & 16383);
            int corr = _td.CorrectionHistory[pos.SideToMove][idx];
            staticEval += corr / W;
            staticEval = Math.Clamp(staticEval, -29999, 29999);

            // LMR v2 complexity term (term (h)). The reference's complexity is the sum of
            // its FOUR weighted squared correction terms; PawnForge
            // carries pawn-only correction history, so the complexity proxy is the squared
            // raw pawn correction. A large correction magnitude means the static eval has been
            // systematically wrong for this pawn structure — the position is dynamically
            // complex — and late moves there deserve LESS reduction. The raw value (±16384)
            // is squared and divided by LmrV2ComplexityDivisor in the LMR block; it must be a
            // LOCAL (not a field) because Negamax is recursive and children would clobber it.
            // DEVIATION from the reference documented in Search.Options.UseLmrTermComplexity.
            evalComplexity = corr * corr;
            }
        }

        // ── TT-score-as-eval (`canUseTTScore`) ────────────
        // The reference engine's TT-score helper — the same
        // rule the strongest mainstream engines apply. When the probed entry's score is
        // CONSISTENT with this position's raw static eval (EXACT, or a LOWER bound at
        // least as high as the raw eval, or an UPPER bound at most as low), it is a
        // strictly more informed value than raw + correction, so it REPLACES `staticEval`
        // — the input of every pruner below (RFP, razoring, futility, the LMR-futile
        // margin, NMP's `staticEval >= beta` gate, improving/hindsight). The correction
        // history is kept only when the entry has no usable score (the reference's shape:
        // compute the correction, then overwrite). Both references skip this replacement
        // while in check (the reference's static-eval block is `!inCheck`; leading mainstream engines keeps the
        // parent's eval) — mirrored here. `allowTTCutoff` additionally keeps PF's
        // repetition-hunting protection: a node whose position already repeated must not
        // have its pruning anchored to a cached score from a different game context.
        // `rawStaticEval` is untouched — the TT must keep caching correction-free raw
        // evals (a reused value must stay bit-identical to a fresh Evaluate).
        if (UseTtScoreEval && !inCheck && allowTTCutoff && hadProbe
            && CanUseTtScore(probe, rawStaticEval))
        {
            staticEval = probe.Value;
        }

        // Hindsight depth adjustment (default OFF, tuned default; UseTrioHindsight is the switch):
        // adjust depth by the previous ply's reduction and the combined evaluation of the two
        // plies. Two shapes when it is on:
        // * UseExtensionTrio on: the reference-shaped extension only - a child of a heavily
        // reduced parent (prior reduction >= 3, HindsightMinReduction) whose combined eval fell
        // below 0 gets the ply back. There is no reduce half.
        // * UseExtensionTrio off: the legacy pair - extend at prior reduction >= 2 and combined
        // eval < 0, reduce at prior reduction >= 1 and combined eval > 62.
        // The trio shape REPLACES the legacy pair rather than adding to it: both react to the
        // same signal, so stacking them would double-count the extension.
        if (UseTrioHindsight && ply > 0 && depth >= 2 && !inCheck && !isPvNode)
        {
            int prevReduction = _td.ReductionStack[ply - 1];
            int prevEval = _td.EvalStack[ply - 1];

            if (UseExtensionTrio)
            {
                if (prevReduction >= HindsightMinReduction && staticEval + prevEval < 0)
                {
                    depth++;
                }
            }
            else
            {
                if (prevReduction >= 2 && staticEval + prevEval < 0)
                {
                    depth++;
                }
                if (prevReduction >= 1 && staticEval + prevEval > 62)
                {
                    depth--;
                }
            }
        }

        // ── Quiet-order dynamic pre-bonus ────────────────
        // the reference: the just-played QUIET move earns a history bonus from
        // the eval swing between the parent and this node — `clamp(mult·−(staticEval +
        // prevStaticEval), min, max)` — written BEFORE any fail-high result exists, which is
        // exactly the feedback the quiet ordering otherwise lacks. Only a quiet previous move
        // qualifies (no capture, no promotion, no en passant); the mover's side is
        // `1 - pos.SideToMove` because the board is already at the child position. The write
        // goes through the same gravity bound as every other butterfly-history update.
        // DEFAULT OFF: nothing is written and ordering is bit-identical.
        if (UseEvalSwingBonus && !inCheck && !isRoot && ply > 0 && !prevMove.IsNone
            && prevMove.Promoted == 0 && pos.LastMoveCaptured == Piece.Empty)
        {
            int swing = staticEval + _td.EvalStack[ply - 1];
            int bonus = Math.Clamp(EvalSwingBonusMult * -swing, EvalSwingBonusMin, EvalSwingBonusMax);
            int moverSide = 1 - pos.SideToMove;
            ref short h = ref _td.ButterflyHistory[SearchHeuristics.ButterflyIndex(moverSide, prevMove.From, prevMove.To)];
            h = (short)SearchHeuristics.Gravity(h, bonus, SearchHeuristics.ButterflyMax);
        }

        // Improving flag: computed once per node from data already tracked in the per-thread
        // eval-stack (the same array the hindsight block above reads). Pure comparison -
        // negligible cost. The UseImprovingFlag toggle gates APPLICATION at each consuming
        // site below, not this computation.
        // improving: is our own position trending up vs. 2 plies ago
        // (same side to move both times)?
        improving = !isRoot && ply >= 2 && staticEval > _td.EvalStack[ply - 2];
    }
}
