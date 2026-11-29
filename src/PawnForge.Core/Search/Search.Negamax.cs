// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · the recursive alpha-beta (Negamax) node pipeline
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using PawnForge.Core.Board;
using PawnForge.Core.Evaluation;
using PawnForge.Core.Tb;
using TTable = PawnForge.Core.TranspositionTable.TTable;

namespace PawnForge.Core.Search;

public partial class Search
{
    // Core negamax skeleton
    /// <summary>
    /// The negamax alpha-beta search: one node of the PVS tree. Handles the
    /// full node pipeline (draw detection, mate-distance pruning, check
    /// extension, TT probe, null-move pruning, ProbCut, IIR, singular
    /// extension, the staged move loop with all prunings, LMR and PVS
    /// re-searches) and the terminal mate/stalemate detection.
    /// <para>This method only orchestrates; each stage lives in its own small file of the same
    /// partial class: <c>Search.TtProbe</c> (table probe and cutoffs), <c>Search.NodeEval</c>
    /// (static evaluation and its adjustments), <c>Search.EvalPrune</c> (reverse futility,
    /// razoring), <c>Search.NullMove</c>, <c>Search.Singular</c>, <c>Search.ProbCut</c>,
    /// <c>Search.MoveRules</c> (the per-move prunings and the negative extension),
    /// <c>Search.LmrReduction</c> (both reduction schedules), <c>Search.CutoffUpdate</c> (what a beta
    /// cutoff teaches the ordering tables) and <c>Search.NodeStore</c> (the table store at the node's
    /// exit). The pure rules of the newest pruning live in <c>PruningRules</c> with unit tests.
    /// <c>Search.MoveContext</c> holds the per-node and per-move records the move-loop rules read.</para>
    /// </summary>
    /// <param name="pos">The position at this node (the side to move is set).</param>
    /// <param name="depth">Remaining search depth (0 drops to quiescence search).</param>
    /// <param name="alpha">Lower search bound.</param>
    /// <param name="beta">Upper search bound.</param>
    /// <param name="pvMove">Receives the best move of this node (PV extraction).</param>
    /// <param name="ply">Distance from the root (0 = root).</param>
    /// <param name="cutNode">True when this node is predicted to fail high (feeds cut-node-aware LMR).</param>
    /// <param name="excludedMove">Move excluded from the search (singular-extension verification).</param>
    /// <param name="verificationSearch">True inside a ProbCut verification (disables history updates).</param>
    /// <param name="pathExtensions">
    /// Total extension plies (the check extension) already accumulated along THIS search path
    /// since the root. Threaded through every recursive call (like <paramref name="cutNode"/>);
    /// each move-loop recursion passes its own accumulated total, so the count is per-PATH, not
    /// per-subtree - two children of the same node do not share or double-count each other's
    /// extensions. See <see cref="UsePerPathExtensionCap"/>.
    /// </param>
    /// <returns>The node score in centipawns (side-to-move relative).</returns>
    public int Negamax(Position pos, int depth, int alpha, int beta, ref Move pvMove, int ply, bool cutNode = false, Move excludedMove = default, bool verificationSearch = false, int pathExtensions = 0)
    {
        // Periodic check for stop signal and time limit.
        // Poll cadence: the stable-TM model polls the
        // hard limit every 4096 nodes (the reference), the micro-riders batch every 1024, and the
        // legacy default stays at 2048. All three check the same conditions; only the
        // frequency differs, so a fixed-depth search is unaffected.
        long pollMask = UseMicroRiders ? 1023L : (UseStableTimeManagement ? 4095L : 2047L);
        if ((_td.Nodes & pollMask) == 0)
        {
            if (_signal.ShouldStop) return 0;
            
            // Check time limit (main thread only)
            if (_td.ThreadId == 0)
            {
                if (!_timeManager.IsInfinite)
                {
                    long currentTime = TimeManager.NowMs(); // monotonic
                    // Stop at the effective SOFT limit too, not only the hard
                    // limit: otherwise a long iteration overshoots the planned
                    // spend and burns the clock (see TimeManager.ShouldStop).
                    if (_timeManager.ShouldStop(currentTime))
                    {
                        _signal.Stop();
                        return 0;
                    }
                }

                // Node limit (`go nodes`): aggregate across all threads
                if (NodeLimit > 0)
                {
                    long totalNodes = _getTotalNodes != null ? _getTotalNodes() : _td.Nodes;
                    if (totalNodes >= NodeLimit)
                    {
                        _signal.Stop();
                        return 0;
                    }
                }
            }
        }
        
        if (ply >= 100) return EvaluateCached(pos); // Safety guard

        
        _td.IncrementNodes();
        // seldepth tracking is now in QuiescenceSearch

        // A: initialize this node's row of the explicit triangular PV table.
        // Must run on EVERY node visit at this ply — including TT-cutoff, null-move,
        // ProbCut-verification and singular-extension nodes — so a previous visitor of
        // the same ply can never leave a stale line that a later MergeMove would adopt.
        // Pure bookkeeping: it writes only the per-ply PV length and never changes any
        // search decision, so scores/node counts are identical whether UsePvTable is on
        // or off.
        _pvTable.InitPly(ply);

        bool isRoot = (ply == 0);
        // IMPORTANT: compute WITHOUT subtraction! With a full window
        // (alpha = int.MinValue+1, beta = int.MaxValue-1) the expression
        // `beta - alpha` overflows int32 and turns NEGATIVE, making every
        // full-window node look like a zero-window node. That disabled ALL
        // PV-node protections (LMP/SEE/history pruning fired in PV nodes)
        // and hid short forced mates. the reference avoids this by using small
        // window bounds (Score.MIN/MAX = +/-32767); we keep the int extremes
        // and use an overflow-safe comparison instead.
        // isPvNode <=> "non-zero window" <=> beta >= alpha + 2.
        bool isPvNode = beta > alpha + 1;

        // LMR v2 per-ply stack maintenance (the reference engine:
        //
        // pvDistance — "plies since the last full-window node" (`curr.pvDistance = pvNode ? 0 :
        // prev.pvDistance + 1`). Set on EVERY node visit before any recursion, so children read
        // the correct distance from the PV. The LMR v2 PV-distance term reduces late moves
        // harder the further the current node sits from the principal variation.
        //
        // failHighCount reset — the reference zeroes the stack slot TWO plies ahead at node entry
        // (`ss.get(ply + 2).failHighCount = 0`). The slot then accumulates the beta cutoffs of
        // every node that occupies it (cutoffs break the move loop, so the counter survives
        // across sibling subtrees and iterative-deepening re-visits) until the next grandparent
        // visit resets it. The LMR v2 fail-high-count term reads this accumulated counter at
        // the PARENT slot (ply - 1).
        _td.PvDistanceStack[ply] = isPvNode ? 0 : (ply > 0 ? _td.PvDistanceStack[ply - 1] + 1 : 0);
        if (ply + 2 < 128)
        {
            _td.FailHighCountStack[ply + 2] = 0;
        }

        // Draw Detection (except at root - let root handle it for proper move reporting).
        // Repetition threshold follows UseTwofoldRepetitionDraw: when on, the SECOND
        // occurrence of a position in the (game + search) history already scores as a draw —
        // the reference Score.isDoubleRepetition parity, the
        // When off, the legacy threefold-only behavior is reproduced exactly.
        if (!isRoot && pos.IsDrawForSearch(UseTwofoldRepetitionDraw))
        {
            // Contempt: `Contempt·(2·stm−1)` instead of
            // flat 0 (leading mainstream engines-9 DrawValue convention). Contempt = 0 (default) is exactly 0.
            return DrawScore(pos.SideToMove);
        }

        // Mate Distance Pruning
        if (!isRoot)
        {
            int mateValue = 31000 - ply;
            if (alpha < -mateValue) alpha = -mateValue;
            if (beta > mateValue - 1) beta = mateValue - 1;
            if (alpha >= beta) return alpha;
        }

        // Check Extensions (v2.0 Consolidated Audit): extend when in check.
        //
        // PER-PATH EXTENSION CAP (replaces the old flat "ply < 15" wall - see
        // UsePerPathExtensionCap doc comment for the full rationale and the
        // cross-engine comparison). `pathExtensions` is the count of extension plies already
        // accumulated along THIS path since the root; it is only consulted/incremented here,
        // not reset per node, so it behaves like a "decreasing extensions" counter passed down
        // through the recursion. A path that has not extended much can keep extending arbitrarily
        // deep (matching the reference's unconditional check extension and the design reference's depth-relative
        // gate); a path that has already accumulated MaxPathExtensions plies of extension stops
        // extending further (the safety valve neither reference needed because the reference relies on
        // the global MAX_DEPTH ceiling and the design reference's gate self-limits via iteration depth - this
        // explicit cap is PawnForge's equivalent safety net for the same unbounded-reach change).
        bool inCheck = pos.IsKingAttacked(pos.SideToMove);
        int extensionsUsed = pathExtensions;
        if (inCheck)
        {
            bool canExtend = !UsePerPathExtensionCap || extensionsUsed < MaxPathExtensions;
            // Legacy fallback (UsePerPathExtensionCap = false): reproduce the exact pre-v2.0
            // "ply < 15" wall byte-for-byte for A/B comparison against the new counter.
            if (!UsePerPathExtensionCap)
            {
                canExtend = ply < 15;
            }
            if (canExtend)
            {
                depth++;
                extensionsUsed++;
            }
        }

        // Syzygy tablebase probe (WDL) — UNCONDITIONAL on depth (SF main-search semantics,
        //): when the position is inside the tables, the probed
        // value is EXACT, so it must never be masked by heuristic scores. The old
        // `depth <= SyzygyProbeDepth` gate was too shallow for this engine's pruning stack
        // (RFP <= 8, futility <= 7, LMP, razoring <= 4 all fire BEFORE the old probe zone
        // at remaining depth <= 4): their material-ish returns (~+900 cp) masked the true
        // +29900 TB value from depth 12 up — empirically confirmed on a KBvKPP win
        // (score collapsed 29900 -> 467 between depth 11 and 12; with the depth gate
        // removed the same search returns 29900 at ~1/8 the nodes).
        // !isRoot: the root always completes its move loop (Bug-8 lesson) — the root
        // benefit comes through the children.
        if (!isRoot && Syzygy.ProbingEnabled && Syzygy.IsInitialized && Syzygy.MaxPieces > 0
            && BitOperations.PopCount(pos.GetAllOccupancy()) <= Syzygy.MaxPieces)
        {
            int tbWdl = Syzygy.ProbeWdl(pos);
            // A PV node must NOT hard-return the tablebase value.
            // Returning here unconditionally is what killed mate announcement: the probe
            // fired at every non-root node including PV nodes, so the very first TB node
            // below the root returned +29900 at depth 1 and the search never descended
            // (measured: seldepth 0, 630 nodes, `score cp 29900`). The mainstream engines do not do
            // this — they cut off on the TB value only at NON-PV nodes, so on the principal
            // variation the search keeps going, walks into the real checkmate, and that
            // mate score outranks the TB value (TbWinScore is deliberately below
            // MateScoreBound, so a genuine mate always beats it) and gets announced.
            //
            // We do NOT synthesise a mate score from the DTZ instead. Measured on the very
            // FEN in the baseline (8/5K2/8/8/8/8/5Q2/1k6 w, 3 pieces): true DTM is 12 plies
            // (mate 6, confirmed to depth 24 with the mainstream engines) while DTZ is 9. DTZ < DTM, so a
            // DTZ-derived score would announce `mate 5` for a mate-6 position — an
            // under-claim of our own distance, the one thing a mate score must never do.
            // Letting the search find the mate is both sound and what the reference engine
            // does. The DTZ is kept for its original job: ordering tablebase wins by speed.
            //
            // Two paths, deliberately different:
            // non-PV -> exact flat WdlToScore(wdl), hard return, NO dtz probe. This is
            // the no-masking invariant (exact TB values must never be masked by
            // heuristic returns) and it is what every cutoff below relies on;
            // grading it would also cost a second table probe per node.
            // PV -> grade by |DTZ| so a faster win outranks a slower one (otherwise
            // every TB win ties at TbWinScore and the DTZ-optimal move can only
            // be picked by move ORDER, never by score). When the DTZ is within
            // the remaining depth we do NOT return at all: the mate may be
            // reachable this iteration, so we descend and let the search find
            // the real mate score, which then wins outright. This is why the
            // mate appears as depth grows rather than never or always.
            if (tbWdl != int.MinValue)
            {
                if (isPvNode && !AllowSyzygyCutoffOnPvNodes)
                {
                    int dtz = Syzygy.ProbeDtz(pos);
                    int dtzAbs = dtz == int.MinValue ? 0 : Math.Abs(dtz);
                    if (dtzAbs <= 0 || dtzAbs > depth)
                        return Syzygy.WdlToScore(tbWdl, dtzAbs);
                    // else: fall through and search for the mate itself.
                }
                else
                {
                    return Syzygy.WdlToScore(tbWdl);
                }
            }
        }

        if (depth <= 0) return QuiescenceCounted(pos, alpha, beta, ply); // already counted at entry (Bug 152)

        var originalAlpha = alpha;

        // Probe the transposition table (the stage lives in Search.TtProbe.cs): a usable entry may
        // end the node, narrow the window or move the depth.
        if (ProbeTranspositionTable(pos, ref depth, ref alpha, ref beta, ref pvMove, ply, isRoot, isPvNode, inCheck,
                                    cutNode, out TTEntry probe, out bool hadProbe, out bool ttPv,
                                    out bool allowTTCutoff, out int ttResult))
        {
            return ttResult;
        }

        // Static evaluation, correction history, table score and hindsight adjustment (the stage
        // lives in Search.NodeEval.cs).
        EvaluateNode(pos, ref depth, ply, isRoot, isPvNode, inCheck, verificationSearch, hadProbe, in probe,
                     allowTTCutoff, out int rawStaticEval, out int staticEval, out Move prevMove,
                     out int prevPieceIndex, out int evalComplexity, out bool improving);

        // Reverse futility pruning and razoring (the stage lives in Search.EvalPrune.cs).
        if (TryEvalPrune(pos, depth, alpha, beta, ply, isRoot, isPvNode, inCheck, excludedMove, staticEval,
                         improving, out int pruneResult))
        {
            return pruneResult;
        }

        // Null-move pruning (the stage lives in Search.NullMove.cs).
        if (TryNullMove(pos, depth, beta, ply, isRoot, inCheck, cutNode, excludedMove, staticEval, hadProbe, in probe,
                        extensionsUsed, out int nullResult))
        {
            return nullResult;
        }

        // Determine TT move if probe provided it
        Move ttMove = default;
        if (hadProbe && !probe.BestMove.IsNone)
        {
            // Optimization: Don't call IsMoveLegal here ($O(N)$ slowdown).
            // MovePicker will validate pseudo-legality (piece existence, etc) efficiently.
            // Full legality (check) is validated when the move is played.
            ttMove = probe.BestMove;
        }

        // Syzygy DTZ root ranking (2026-09-20): when the root is inside the
        // tablebases, IterativeDeepening (thread 0) computed the 50-move-aware DTZ-optimal
        // root move. The WDL-only leaf probe scores every win-preserving move the same flat
        // ±29900, so without this the root keeps whichever move the TT/history happens to
        // order first — the TB-win shuffle. Trying the DTZ-optimal move FIRST lets the
        // existing strict `score > bestValue` selection keep it whenever the search also
        // returns the flat TB score. The MovePicker validates pseudo-legality; a move
        // forbidden by `searchmoves` is filtered by the root loop's restriction check; a
        // repeating move evaluates to a child draw (0) and is replaced by the next winning
        // move. The TT itself is untouched (ordering hint only). Root-only by construction
        // (_rootTablebaseMove is Move.None at every other ply).
        if (isRoot && UseSyzygyDtzRootRanking && !_rootTablebaseMove.IsNone)
        {
            ttMove = _rootTablebaseMove;
        }

        // Internal Iterative Reduction (IIR; the rule lives in PruningRules.IirApplies): a node that
        // expects a full search (PV, root or predicted cut node) and has no usable table move
        // is searched one ply shallower, so the search finds a move to order by first and
        // leaves it in the table for the full-depth visit. A table entry more than four plies
        // shallower than this search counts as "no usable move" too (UseMicroRiders).
        if (!inCheck && excludedMove.IsNone
            && PruningRules.IirApplies(
                UseInternalIterativeReduction, 4, depth, isPvNode || isRoot || cutNode,
                !ttMove.IsNone, hadProbe ? probe.Depth : null, UseMicroRiders))
        {
            depth--;
        }

        // Singular extension of the table move (the stage lives in Search.Singular.cs).
        int singularExtension = SingularExtensionFor(pos, depth, ply, isRoot, isPvNode, cutNode, excludedMove, hadProbe, in probe,
                                                     ttMove, extensionsUsed);

        // Move ordering via MovePicker
        Move prevPrevMove = verificationSearch ? Move.None : pos.GetMoveFromHistory(2);
        Move prev4PlyMove = verificationSearch ? Move.None : pos.GetMoveFromHistory(4);
        Move prev6PlyMove = verificationSearch ? Move.None : pos.GetMoveFromHistory(6);
        Move counterMove = default;
        short[]? contHist = null;
        short[]? contHist2 = null;
        short[]? contHist4 = null;
        short[]? contHist6 = null;

        if (!prevMove.IsNone)
        {
             contHist = _td.ContinuationHistory1Ply[SearchHeuristics.SliceIndex(pos.SideToMove, prevMove.To)];
             counterMove = _td.CounterMoves[prevMove.From, prevMove.To];
        }
        if (!prevPrevMove.IsNone)
        {
             contHist2 = _td.ContinuationHistory2Ply[SearchHeuristics.SliceIndex(pos.SideToMove, prevPrevMove.To)];
        }
        if (!prev4PlyMove.IsNone)
        {
             contHist4 = _td.ContinuationHistory4Ply[SearchHeuristics.SliceIndex(pos.SideToMove, prev4PlyMove.To)];
        }
        if (!prev6PlyMove.IsNone)
        {
             contHist6 = _td.ContinuationHistory6Ply[SearchHeuristics.SliceIndex(pos.SideToMove, prev6PlyMove.To)];
        }

        // ProbCut (the stage lives in Search.ProbCut.cs).
        if (TryProbCut(pos, depth, beta, ply, isPvNode, inCheck, cutNode, staticEval, rawStaticEval, hadProbe, in probe,
                       ttMove, extensionsUsed, out int probCutResult))
        {
            return probCutResult;
        }

        // Buffer allocation on stack
        // Use ThreadData buffers (Pre-allocated)
        Span<Move> genBuf = _td.MoveBuffers[ply][0];
        Span<ScoredMove> capsBuf = _td.ScoredMoveBuffers[ply][0];
        Span<ScoredMove> quietsBuf = _td.ScoredMoveBuffers[ply][1]; 
        Span<Move> badBuf = _td.MoveBuffers[ply][1];

        var picker = new MovePicker(pos, ttMove, (ply < 256 ? _killers[ply] : null), _td.ButterflyHistory, counterMove, contHist, contHist2, contHist4, contHist6, _td.CaptureHistory, false, UseCapturesOnlyMovegen, UseLazySee, genBuf, capsBuf, quietsBuf, badBuf);
        
        bool lmrV2Handled = UseLateMoveReductions && UseLmrV2;
        var ctx = new NodeContext(ply, staticEval, evalComplexity, beta, isRoot, isPvNode, inCheck, cutNode, ttPv,
                                  improving, lmrV2Handled, prevMove, counterMove, contHist, contHist2, contHist4, contHist6);

        Move bestMove = default;
        int bestValue = int.MinValue + 1;
        int legalMoves = 0; // Track LEGAL moves only (not pseudo-legal)
        int quietMoveCount = 0; // Track quiet moves only for LMP
        
        // Track quiet moves that fail low for the history penalty
        Span<Move> quietsSearched = _td.MoveBuffers[ply][2].AsSpan(0, 64);
        int quietsSearchedCount = 0;

        Move m;

        while ((m = picker.Next()) != Move.None)
        {
            if (m.Equals(excludedMove)) continue;
            // SEE-based early pruning for captures at shallow depths
            // We can delegate this to MovePicker but here we have alpha context
            var occThem = pos.GetOccupancy(1 - pos.SideToMove);
            bool isCapture = m.IsEnPassant || Bitboard.IsSet(occThem, m.To);
            bool isPromotion = m.Promoted != 0;

            // The move's combined history score, read before the move is made (0 when nothing uses it).
            int lmrHistoryScore = ComputeMoveHistoryScore(pos, in ctx, m, isCapture);

            // ═══════════════════════════════════════════════════════════════════════════════════
            // Move-number accounting order.
            // ═══════════════════════════════════════════════════════════════════════════════════
            // Both reference engines checked for this fix (the design reference's search,
            // the reference search) increment their move-number counter IMMEDIATELY
            // after make-move + legality validation succeeds, and BEFORE any move-loop pruning
            // (futility, LMP, history/SEE-based skip) runs. Pruned moves still occupy a slot in
            // that count, because move-number is meant to represent "how far into the move
            // picker's ordering are we", which is exactly what Late Move Reductions indexes by
            // (the design reference: `LMR[depth, expandedNodes - 1]`; the reference: `lmrReductions[...][moveCount]`).
            //
            // PawnForge previously incremented `legalMoves`/`quietMoveCount` AFTER the four
            // move-loop pruning blocks (SEE, LMP, history, futility) had already had a chance to
            // `continue` past a move. Every move skipped by one of those blocks meant every
            // SUBSEQUENT move at that node was credited with a move-number lower than its real
            // position in the list, so LMR reduced it LESS than intended — a deflated move-number
            // means less reduction, i.e. a deeper (not shallower) search of that subtree. This
            // could make a pruning feature that skips moves still increase total node count, and
            // it silently biased every Phase 2/3 EBF/depth measurement taken while it was present.
            //
            // FIX: only SEE-based pruning stays here, before make-move, because PawnForge's
            // Position.See computes off the PRE-move board (it reads `board[mv.From]` and the
            // pre-move `allOccupancy` and simulates the exchange internally) — unlike the design reference's
            // See1, which is explicitly documented to operate on "the last move" (i.e. AFTER
            // make-move). Rewriting See to be post-move would be a much larger, riskier change
            // touching move ordering and quiescence search as well, and it is UNNECESSARY here:
            // SEE-based pruning only fires at depth <= 2, while Late Move Reductions only fire at
            // depth >= 3 (see the LMR gate below: `depth >= 3`). These ranges never overlap, so
            // SEE's residual pre-move move-counting quirk has ZERO effect on the LMR bug being
            // fixed. LMP, History Pruning, and Futility Pruning all use only pre-move-independent
            // data (isCapture/isPromotion, staticEval, history tables, piece type at m.From) and
            // are moved below, AFTER make-move + legality-check + counter increment, exactly
            // mirroring where the design reference and the reference run their equivalent checks.
            //
            // ADDITIONAL ALIGNMENT: the design reference explicitly exempts the first successfully
            // made move at a node from ALL move-loop pruning via `interesting = ... ||
            // expandedNodes == 1`. We mirror that here: LMP/History/Futility below are gated with
            // `legalMoves > 1` (skip pruning on the first accepted legal move), and the SEE check
            // just below is gated with `legalMoves > 0` (skip pruning while no legal move has been
            // confirmed yet at this node — SEE runs pre-legality-check, so this is the closest
            // equivalent given its earlier position in the loop). This guarantees every node
            // always fully searches at least one candidate move rather than risking an all-pruned
            // fail-low with no real recursive search behind it.
            // ═══════════════════════════════════════════════════════════════════════════════════
            // ═══════════════════════════════════════════════════════════════════════════════
            // SEE-based move-loop pruning (the reference
            // ═══════════════════════════════════════════════════════════════════════════════
            // the reference's thresholds SCALE WITH DEPTH: quiets −43·depth, noisies −26·depth²,
            // relaxed by history/128 (a historically good move gets a narrower pruning
            // window). The tightening thresholds are what make the reference's deep ceiling
            // (ceiling 10) safe — the Phase-6 lesson: never widen a ceiling without
            // porting the threshold formula. With the flat legacy thresholds the effective
            // ceiling is capped at 4 (the Phase-6-validated configuration).
            //
            // UseSeeReach is the reach upgrade the audit
            // ordered: the FULL reference shape — ceiling SeeReachMaxDepth (10),
            // quiets −44·depth, noisies −17·depth², history refund −hist/133 folded into
            // the threshold (the reference. It takes precedence over
            // UseRefSeeThresholds when both are set (the reach values ARE a
            // reference-shaped threshold, with the corrected constants and the refund made
            // live on the v1 schedule). The negative margins are passed straight to
            // Position.SeeGe as a LOSS tolerance — `SeeGe(m, t)` is "SEE(m) >= t", so
            // `t = −44·depth` prunes only moves that lose more than 44·depth; no sign
            // flip at the caller (the reference- sign note).
            // SEE-based move-loop pruning before the move is made (Search.MoveRules.cs).
            if (SeePrunesMove(pos, in ctx, m, isCapture, isPromotion, depth, legalMoves, lmrHistoryScore)) continue;

            // Get moving piece BEFORE MakePublicMove (board will be modified)
            Piece movingPiece = pos.GetMovingPiece(m);

            // PRE-MAKE LATE-MOVE PRUNING. With the v1 reduction schedule the late-move, history and
            // futility rules decide from the parent's data alone (the reduction is 0, so the reduced
            // depth is the depth, and the rules never read the child), so a move they reject does not
            // have to be made, evaluated incrementally and unmade first. Making the move first cost a
            // board update, a network accumulator update and the pin/check refresh for every pruned
            // move - a large share of all moves tried at the shallow depths where these rules fire.
            //
            // The rules count the move as a legal move (legalMoves / quietMoveCount are incremented
            // before they run), so the counters are passed with the increment and are advanced here
            // when the move is pruned. That is only equal to the old order when the move is certainly
            // legal: a generated quiet move is (the generator filters pins, check evasions and king
            // danger), but the table move is only pseudo-legal-validated and an en-passant capture can
            // expose the king along the rank, so those two keep the make-first order below.
            if (legalMoves >= 1 && !lmrV2Handled && !inCheck && !isPvNode && !isCapture && !isPromotion
                && !m.IsEnPassant && !m.Equals(ttMove))
            {
                var preMi = new MoveInfo(m, false, false, false, false, movingPiece, lmrHistoryScore);
                if (PrunesLateMove(pos, in ctx, in preMi, ref picker, depth, depth, legalMoves + 1, quietMoveCount + 1,
                                   alpha, pos.SideToMove))
                {
                    legalMoves++;
                    quietMoveCount++;
                    _td.MoveCountStack[ply] = legalMoves;
                    continue;
                }
            }

            // Prefetch the child's transposition-table bucket into the CPU cache. The child node probes
            // the table as its first action; the key is computed from the move alone, so the memory
            // request is in flight while the board and the network are updated below (issued after
            // the make, the request had almost no time to complete and the probe stalled).
            _tt.Prefetch(pos.KeyAfter(m));

            // Capture the SEE verdict for THIS
            // capture BEFORE make-move, for later use by the Negative Extensions block below.
            // Position.See/SeeGe internally reads `board[mv.From]` (the moving piece) and uses
            // `SideToMove` to determine "side to move after our capture" — both assumptions are
            // only valid PRE-move. Every other SeeGe call site in the codebase (QuiescenceSearch,
            // MovePicker, ProbCut, the depth<=2 move-loop pruning above) already calls it
            // pre-move; Negative Extensions was the sole exception, calling it AFTER
            // pos.MakePublicMove(m) had already run — at that point mv.From is empty (silently
            // read as a pawn via PieceToIndex's default case) and SideToMove is already flipped,
            // so the whole exchange simulation ran with the wrong piece value and swapped sides.
            // Fix: evaluate it here, at the only point in the loop where Position's state is
            // guaranteed pre-move, and reuse the cached result after the move is made.
            // The verdict is only read by bad-noisy pruning, the negative extension and the v1 noisy-capture
            // reduction; when none of them is switched on, the exchange evaluation is not run at all.
            bool captureLosesSee = isCapture && (UseBadNoisyPruning || UseNegativeExtensions || UseLmrNoisyMoves)
                                   && !pos.SeeGe(m, 0);

            var captured = pos.MakePublicMove(m);
            _evaluator.MakeMove(pos, m, movingPiece, captured);
            
            // CRITICAL FIX: Validate move legality
            // After MakePublicMove, SideToMove has ALREADY FLIPPED
            // So pos.SideToMove now refers to the OPPONENT
            // We need to check if the MOVING SIDE (1 - pos.SideToMove) left king in check
            if (pos.IsKingAttacked(1 - pos.SideToMove))
            {
                _evaluator.UnmakeMove();
                pos.UnmakePublicMove(m, captured);
                continue; // Illegal move - moving side's king is in check
            }
            
            // `go searchmoves`: at the root, skip moves outside the restriction.
            // Placed AFTER the legality check so only legal moves are counted;
            // IterativeDeepening disables the restriction when no legal move
            // matches, so this can never filter out ALL moves.
            if (isRoot && RootMoveRestriction is { Count: > 0 }
                && !RootMoveRestriction.Contains(m.From * 64L + m.To))
            {
                _evaluator.UnmakeMove();
                pos.UnmakePublicMove(m, captured);
                continue;
            }

            // (The child's transposition-table bucket was prefetched before the move was made - see
            // the KeyAfter prefetch above.)
            // The child's eval-cache line, which its static-eval
            // site probes right after the TT. No-op when the cache toggle is off/unallocated.
            if (UseEvalCache) _td.EvalCache?.Prefetch(pos.ZobristKey);

            // Root repetitions: the move leads to a known position
            if (isRoot && pos.GetRepetitionCount() > 0)
            {
                // This move leads to a position we've seen before!
                // Note: We still search it (might be forced), but warn for debugging
                // In production, you might log this to stderr or a debug file
            }

            // CRITICAL: Count only LEGAL moves (after validation).
            // This increment now happens BEFORE the LMP/History/Futility pruning
            // blocks below (previously it ran after all move-loop pruning had already run), so
            // pruned moves still occupy a slot in legalMoves/quietMoveCount — matching the design reference's
            // expandedNodes++ and the reference's moveCount++, both of which run immediately after their
            // make-move + legality check and before their equivalent pruning blocks.
            legalMoves++;

            // Count quiet moves for LMP tracking
            if (!isCapture && !isPromotion)
            {
                quietMoveCount++;
            }

            // Update per-ply stacks for the hindsight reductions
            _td.MoveCountStack[ply] = legalMoves;

            // `info currmove` reporting (main thread, time-throttled).
            // legalMoves is already incremented above, so currmovenumber uses it
            // directly instead of the pre-increment `legalMoves + 1` used previously.
            if (isRoot && _td.ThreadId == 0 && CurrMoveReportIntervalMs >= 0)
            {
                long nowMs = TimeManager.NowMs(); // monotonic (see TimeManager.NowMs)
                if (nowMs - _lastCurrMoveReportMs >= CurrMoveReportIntervalMs)
                {
                    _lastCurrMoveReportMs = nowMs;
                    _onInfo?.Invoke($"info currmove {m} currmovenumber {legalMoves} " +
                                    $"nodes {(_getTotalNodes != null ? _getTotalNodes() : _td.Nodes)}");
                }
            }

            // Does this move give check? (post-make-make: pos.SideToMove is the OPPONENT, so
            // "the opponent's king is attacked" == the mover delivered check.) Computed ONCE
            // here and reused by the LMR gate and the Negative Extensions block below (the
            // pre-restructure code computed it later in the loop; same expression, same board state —
            // zero behavior change, one fewer recomputation).
            bool givesCheck = pos.IsKingAttacked(pos.SideToMove);

            // LMR v2 early computation (Search.LmrReduction.cs): known before the pruning rules run,
            // because they gate on the reduced depth. The legacy schedule computes its reduction later.
            var mi = new MoveInfo(m, isCapture, isPromotion, givesCheck, captureLosesSee, movingPiece, lmrHistoryScore);
            int reduction = lmrV2Handled ? LmrV2Reduction(in ctx, in mi, depth, legalMoves, alpha) : 0;

            // REDUCED depth: the effective depth this move will actually be searched at,
            // BEFORE extensions. the reference's move-loop pruning blocks gate on exactly this
            // quantity: `int reducedDepth = depth - reduction;`).
            int reducedDepth = depth - reduction;
            if (reducedDepth < 0) reducedDepth = 0;

            // Late-move, history and futility pruning after the move is made and counted (the rules
            // live in Search.MoveRules.cs). The first move of a node is never pruned.
            if (!inCheck && !isPvNode && !isCapture && !isPromotion && legalMoves > 1
                && PrunesLateMove(pos, in ctx, in mi, ref picker, depth, reducedDepth, legalMoves, quietMoveCount, alpha, 1 - pos.SideToMove))
            {
                _evaluator.UnmakeMove();
                pos.UnmakePublicMove(m, captured);
                continue;
            }

            // ═══════════════════════════════════════════════════════════════════════════════
            // Bad Noisy Pruning (the reference
            // ═══════════════════════════════════════════════════════════════════════════════
            // When the static eval plus margin says even a WINNING capture cannot lift the
            // score to alpha, the FIRST bad-noisy move (SEE < 0) breaks out of the move loop
            // entirely — killing all remaining captures at once instead of trying each one.
            // Fail-soft bookkeeping: the margin becomes the node's score floor so the TT
            // still stores a meaningful UpperBound value. In PawnForge's staged picker the
            // bad captures are served last, so the first bad noisy encountered IS the start
            // of the bad-capture stage — the break semantics match the reference's exactly.
            // `captureLosesSee` is the pre-move SEE verdict cached for every capture (
            // fix infrastructure), so this costs nothing extra.
            if (UseBadNoisyPruning && BadNoisyStopsLoop(in ctx, in mi, depth, alpha, legalMoves, ref bestValue))
            {
                _evaluator.UnmakeMove();
                pos.UnmakePublicMove(m, captured);
                break; // break, not continue — no remaining move can save this node
            }

            Move childPv = default;
            int score;
            
            // Calculate extension for this move
            int extension = 0;
            if (m.Equals(ttMove)) extension = singularExtension;

            // (givesCheck was computed once EARLY in the loop — see the LMR v2 early block.)

            // Negative extension (the rule lives in Search.MoveRules.cs): a suspicious move is
            // searched one ply shallower.
            if (UseNegativeExtensions)
            {
                extension += NegativeExtensionOf(pos, in ctx, in mi, depth);
            }

            // Recapture Extension: capturing on the square the opponent JUST
            // captured on (or just moved to) resolves the full exchange before
            // the horizon truncates it. Math.Max keeps the +1 alive even when
            // a negative extension fired for the same move.
            if (UseRecaptureExtension && isCapture && !prevMove.IsNone && m.To == prevMove.To)
            {
                extension = Math.Max(extension, 1);
            }

            int newDepth = depth - 1 + extension;

            // LMR v2 upper clamp : the early computation clamps the reduction only
            // at 0 because newDepth (which includes the singular/negative extensions) is not
            // known yet at that point. Now that newDepth is final, never reduce below depth 0.
            if (lmrV2Handled && reduction > newDepth)
            {
                reduction = newDepth;
            }

            // ═══════════════════════════════════════════════════════════════════════════════════
            // LMR (Late Move Reductions) — Phase 3: Aggressive Reduction with Correctly-Signed Terms
            // ═══════════════════════════════════════════════════════════════════════════════════
            // Late Move Reductions are the primary mechanism for controlling effective branching
            // factor (EBF). By searching late moves (those ordered after the most promising captures,
            // killers, and high-history quiets) at reduced depth, we can explore a wider tree without
            // proportionally increasing the node count. If a reduced move unexpectedly raises alpha,
            // we re-search it at full depth to verify the result.
            //
            // CHESS PRINCIPLE: Move ordering heuristics (TT move, MVV-LVA, killers, history) place
            // the most likely best move first. By the time we reach move #10, #15, #20 in a quiet
            // position, the probability that one of these late moves is actually best drops sharply.
            // Rather than search every late move at full depth (which explodes the tree), we reduce
            // them by R plies, effectively saying "if this move is good enough to raise alpha, we'll
            // notice even at reduced depth and re-search; if it's not, we save R plies worth of nodes."
            //
            // THE CORRECTLY-SIGNED TERMS PRINCIPLE:
            // The base reduction (ln(depth) × ln(moveNumber)) is aggressive. We then ADD or SUBTRACT
            // based on signals that predict whether this move is likely to be better or worse than
            // the current alpha:
            // - REDUCE MORE (+reduction) when: position is NOT improving, opponent is weak,
            // we're at a predicted cut node (only need one refutation), history is bad
            // - REDUCE LESS (−reduction) when: move gives check (forcing), move is a killer or
            // counter (historically good), we're at a PV node (need full accuracy), history is good
            //
            // The key insight from the Phase 2 analysis: we must reduce MORE much more often than
            // we reduce LESS. If "reduce less" terms fire 40-50% of the time (e.g., all improving
            // positions), they cancel the base reduction and raise EBF. The correct pattern is:
            // - "Reduce MORE" terms fire 30-50% of the time (not improving, low opponent material)
            // - "Reduce LESS" terms fire 5-15% of the time (checks, PV nodes, killers)
            //
            // FORMULA: reduction = base + modulating_terms, where:
            // base = ln(depth) × ln(moveNumber) / 1.75 (the aggressive ln×ln table)
            // modulating_terms = sum of ±adjustments based on position characteristics
            //
            // FIXED-POINT ARITHMETIC (1024-unit accumulator):
            // All reductions are computed in 1024ths of a ply to enable sub-ply precision. A term
            // like "reduce 0.3 ply less at PV nodes" would round to 0 in integer math, but is
            // exactly 307/1024 in fixed-point. This allows fine-grained tuning of reduction strength.
            //
            // RE-SEARCH LADDER:
            // When a reduced move raises alpha (score > alpha), we perform up to two re-searches:
            // 1. Zero-window re-search at full depth (or slightly shaved depth for large reductions)
            // 2. If still above alpha and below beta, full-window PV re-search
            // This ensures we never miss a critical move due to the reduction, while still saving
            // nodes on the ~90%+ of late moves that don't raise alpha.
            // ═══════════════════════════════════════════════════════════════════════════════════
            // LMR v1 was computed EARLY (the reference ordering — see the early block above),
            // because the move-loop pruning blocks gate on reducedDepth. Only the LEGACY
            // (v1) schedule computes its reduction here, exactly as before.
            // Gate floors are Track 2 SPSA levers (defaults = legacy literals).
            //
            // BAD-CAPTURE DECOUPLING: `UseLmrNoisyMoves`
            // used to live only inside the v2 early block, so with the shipped
            // `UseLmrV2=false` it was dead code (the Bug-116 coupling class). It is now
            // also honoured on the LIVE v1 schedule: captures with `SeeGe(m, 0) == false`
            // (bad noisies — neither reference excludes them from LMR) become reducible,
            // at non-ttPv nodes only (the reference's `!isGoodNoisy || !ttPv`, taking the
            // conservative bad-noisy-only half rather than treating every capture as
            // good-noisy). Their base reduction comes from the NOISY table
            // (`LmrV2BaseReduction(noisy: true, ...)`, already in 1024ths — the reference's
            // two-table design); the v1 quiet base stays the ln×ln table. Promotions
            // remain excluded. The v1 history term is skipped for the noisy leg: it is a
            // QUIET-history term (butterfly + continuation), meaningless for captures.
            bool lmrV1NoisyCapture = UseLmrNoisyMoves && isCapture && captureLosesSee && !ttPv;
            if (!lmrV2Handled && UseLateMoveReductions && depth >= LmrMinDepth && legalMoves > LmrMinMoves
                && (!isCapture || lmrV1NoisyCapture) && !isPromotion && !inCheck && !givesCheck)
            {
                reduction = LmrV1Reduction(pos, in ctx, in mi, depth, legalMoves, newDepth, lmrV1NoisyCapture);
            }
            // ═══════════════════════════════════════════════════════════════════════════════════
            // End of LMR block
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            // Update stacks for hindsight
            _td.ReductionStack[ply] = reduction;
            _td.EvalStack[ply] = staticEval;

            // Root node accounting for the stable-TM node
            // fraction: attribute this move's whole subtree (including re-searches) to its
            // [from,to] slot (the reference's td.addNodes). Root only — that is the tree the time
            // manager reads.
            long nodesBeforeMove = isRoot ? _td.Nodes : 0;

            // PVS (Principal Variation Search)
            if (legalMoves == 1) // First LEGAL move
            {
                // First move: a PV child at PV nodes, otherwise the opposite node type.
                score = -Negamax(pos, newDepth, -beta, -alpha, ref childPv, ply + 1, cutNode: isPvNode ? false : !cutNode, pathExtensions: extensionsUsed);
            }
            else
            {
                // Research with reduction?
                // Try Zero Window with reduction
                // Reduced scout of a late move: treated as an expected cut node.
                score = -Negamax(pos, newDepth - reduction, -alpha - 1, -alpha, ref childPv, ply + 1, cutNode: true, pathExtensions: extensionsUsed);

                // If fail high (better than alpha) but we reduced, re-search. The re-search
                // depth is either STATIC (shaved by ComputeReSearchDepth for large reductions,
                // the pre-restructure behavior) or ADAPTIVE (the reference: ±1 ply
                // depending on how the reduced score compares to the best-so-far score.
                if (score > alpha && reduction > 0)
                {
                     int reSearchDepth;
                     if (UseAdaptiveReSearch)
                     {
                         // ── : score-adaptive depth adjustment.
                         // doDeeper: the reduced search rocketed above everything seen so far
                         // (score > bestValue + 37 + 5·newDepth) — the move deserves an extra
                         // ply of verification. doShallower: the fail-high is unimpressive
                         // (score < bestValue + newDepth) — save a ply. Floor: the re-search is
                         // never shallower than the reduced search it improves on.
                         bool doDeeperSearch = score > bestValue + LmrV2DeeperBase + LmrV2DeeperScale * newDepth;
                         bool doShallowerSearch = score < bestValue + newDepth;
                         reSearchDepth = newDepth + (doDeeperSearch ? 1 : 0) - (doShallowerSearch ? 1 : 0);
                         int minDepth = newDepth - reduction;
                         if (reSearchDepth < minDepth) reSearchDepth = minDepth;
                     }
                     else
                     {
                         reSearchDepth = ComputeReSearchDepth(newDepth, reduction, UseAspirationReSearchReduction);
                     }
                     score = -Negamax(pos, reSearchDepth, -alpha - 1, -alpha, ref childPv, ply + 1, cutNode: !cutNode, pathExtensions: extensionsUsed);
                }

                // Re-search if failed high and we missed PV (and not just a beta cutoff)
                if (score > alpha && score < beta)
                {
                     // Full-window re-search establishes the PV: a PV child (never a cut node).
                     score = -Negamax(pos, newDepth, -beta, -alpha, ref childPv, ply + 1, cutNode: false, pathExtensions: extensionsUsed);
                }
            }

            _evaluator.UnmakeMove();
            pos.UnmakePublicMove(m, captured);

            if (isRoot)
            {
                _td.NodesPerMove[m.From, m.To] += _td.Nodes - nodesBeforeMove;
            }

            if (TraceEnabled && ply == 0)
            {
                Console.Error.WriteLine(
                    $"[trace] move {m.From}->{m.To} score={score} alpha={alpha} beta={beta} " +
                    $"bestValue={bestValue} legalMoves={legalMoves} newDepth={newDepth} reduction={reduction}");
            }

            if (_signal.ShouldStop) return 0;

            if (score > bestValue)
            {
                bestValue = score;
                bestMove = m;
                pvMove = m;
            }

            if (score > alpha)
            {
                alpha = score;
                if (alpha >= beta)
                {
                    OnBetaCutoff(pos, m, isCapture, depth, ply, legalMoves, quietsSearched.Slice(0, quietsSearchedCount),
                                 prevMove, prevPrevMove, contHist, contHist2, contHist4, contHist6);
                    break; 
                }

                // A: an EXACT PV improvement (score > alpha, score < beta).
                // Record the move in the triangular PV table, concatenating it with the
                // child's already-computed line (the full-window child search at ply+1
                // populated its own row before returning). Mirrors the design reference
                // (PV merge after the beta-cutoff break). This is the ONLY write
                // that builds the root PV line; it never affects a search decision.
                if (UsePvTable)
                {
                    _pvTable.MergeMove(ply, m);
                }

                // ── Alpha-raise reduction (the reference).
                // A move has just raised alpha WITHOUT a beta cutoff. It is unlikely that
                // multiple moves at the same node raise alpha in turn (the PVS ladder already
                // re-searched this one fully), so the REMAINING moves of this node are searched
                // one ply shallower — the local `depth` drives every subsequent LMR base and
                // pruning gate in this loop. Mate scores are exempt (a confirmed mating line
                // must not degrade the verification of follow-up moves). the reference tunes the
                // window 2 ≤ depth < 12; outside it the tree is either too shallow to matter
                // or too deep to trust the shortcut.
                // The trio master can enable this code as
                // part of the extension bundle; the standalone UseAlphaRaiseReduction lever
                // still works independently.
                bool alphaRaiseEnabled = UseAlphaRaiseReduction || (UseExtensionTrio && UseTrioAlphaRaise);
                if (alphaRaiseEnabled && depth > AlphaRaiseMinDepth
                    && depth < AlphaRaiseMaxDepth && Math.Abs(score) < 30000)
                {
                    depth--;
                }
            }
            else
            {
                // Move failed low (score <= alpha)
                if (!isCapture && !isPromotion && quietsSearchedCount < 64)
                    quietsSearched[quietsSearchedCount++] = m;
            }
        }

        // CRITICAL: Check for mate/stalemate based on LEGAL moves only
        if (legalMoves == 0)
        {
            if (inCheck)
                return -31000 + ply; // Checkmate
            // Stalemate is a draw: contempt-adjusted like every draw.
            return DrawScore(pos.SideToMove);
        }

        StoreNodeResult(pos, bestValue, originalAlpha, beta, bestMove, ttMove, depth, ply, inCheck,
                        excludedMove, rawStaticEval, staticEval, ttPv, prevMove, prevPieceIndex);

        return bestValue;
    }
}
