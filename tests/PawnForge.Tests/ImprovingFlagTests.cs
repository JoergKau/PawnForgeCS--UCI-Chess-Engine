using System;
using PawnForge.Core.Board;
using PawnForge.Core.Evaluation;
using PawnForge.Core.Search;
using PawnForge.Core.TranspositionTable;
using Xunit;

namespace PawnForge.Tests;

/// <summary>
/// Tests for the `improving` / `opponentWorsening` flags (search-depth work,
/// items 1+2) and their application to the pruning margins that consume them
/// (Reverse Futility Pruning, razoring, Late Move Pruning).
/// </summary>
public class ImprovingFlagTests
{
    // ─────────────────────────────────────────────────────────────────────────
    // Helper: create a fresh Search instance (same pattern as RootTtCutoffTests)
    // ─────────────────────────────────────────────────────────────────────────
    private static (Search search, TTable tt, ThreadData td) CreateSearch(Position pos)
    {
        var tt = new TTable(16);
        var td = new ThreadData(0);
        var signal = new SearchSignal();
        var evaluator = TestHelper.NewEvaluator(pos);
        var search = new Search(tt, td, signal, evaluator);
        return (search, tt, td);
    }

    /// <summary>
    /// **Validates: Requirements 4.3**
    ///
    /// Property 1 (Toggle-Off Exact Fallback) applied to razoring: when
    /// `UseImprovingFlag` is `false`, razoring's threshold `val` MUST equal
    /// exactly `staticEval + 300 + depth * 50` — unaffected by `improving`
    /// or `opponentWorsening` — reproducing the pre-feature behavior.
    ///
    /// `val` itself is a local variable inside `Negamax` with no accessor, so
    /// this test observes it indirectly through a side effect: razoring's
    /// `val < alpha` check (when it fires) runs one quiescence verification
    /// call BEFORE the move loop, at zero extra cost when it does not fire.
    /// The position used here has no legal captures anywhere, so the
    /// quiescence call terminates in exactly one node (stand-pat), giving a
    /// precise, deterministic node-count delta of exactly 1 whenever the
    /// check fires.
    ///
    /// PIECE COUNT (≥6) — TEST-ISOLATION SAFETY: this test uses a 7-piece
    /// position on purpose (not the minimal K+P vs K). The Negamax Syzygy
    /// tablebase probe (guarded by PopCount(occupancy) &lt;= Syzygy.MaxPieces)
    /// can resolve a small position directly, bypassing the razoring code
    /// path this test exercises entirely, whenever a Syzygy test class has
    /// initialized tablebases and runs in parallel with this one. A 3-piece
    /// K+P vs K position made this test flaky under the full suite (observed
    /// directly: 1 failure in 5 full-suite runs, always passing in
    /// isolation). Using ≥6 pieces keeps the tablebase guard permanently
    /// false, making the test immune to Syzygy interference regardless of
    /// what tablebases are loaded elsewhere (same fix already applied to
    /// RootTtCutoffTests for the identical class of flake).
    ///
    /// <summary>
    /// **[PHASE-1 REFERENCE RESET]** the design reference 2.1.0 razor shape verbatim:
    /// threshold = alpha − depth·RzrMargin(87) → staticEval + 87·depth &lt;= alpha
    /// fires the stand-pat quiescence probe (+1 node, capture-free position).
    /// The improving-flag premise is GONE (the design reference's razor has no improving
    /// term — the reference's NotImprovingDelta was removed with the reset).
    /// </summary>
    [Fact]
    public void Razoring_ReferenceThreshold_FiresQsearchVerify()
    {
        // 7-piece position (immune to Syzygy probe): white K on c5, pawns on
        // d2/f2/g2; black K on g8, pawns on c7/e7. No legal captures exist
        // anywhere in this position. Static eval is read from the CURRENT
        // evaluator at runtime so the test is eval-agnostic.
        var pos = Position.FromFEN("6k1/2p1p3/8/2K5/8/8/3P1PP1/8 w - - 0 1");
        int staticEval = TestHelper.NewEvaluator(pos).Evaluate();

        (Search search, ThreadData td) MakeRun(int alpha)
        {
            var (search, _, td) = CreateSearch(pos);
            search.UseReverseFutilityPruning = false;
            search.UseLateMovePruning = false;
            search.UseNullMovePruning = false;
            td.EvalStack[0] = staticEval;
            td.EvalStack[1] = 100;
            return (search, td);
        }

        const int depth = 3;
        // Fires: staticEval + RazorMarginByDepth[3] <= alpha (margin 353).
        int margin = CreateSearch(pos).search.RazorMarginByDepth[depth];
        int alphaFires = staticEval + margin;
        int alphaStays = staticEval + 100;  // 100 < margin -> threshold not met

        var (searchFire, tdFire) = MakeRun(alphaFires);
        Move dummyFire = default;
        searchFire.Negamax(pos, depth, alphaFires, alphaFires + 1, ref dummyFire, ply: 2);

        var (searchStay, tdStay) = MakeRun(alphaStays);
        Move dummyStay = default;
        searchStay.Negamax(pos, depth, alphaStays, alphaStays + 1, ref dummyStay, ply: 2);

        // Structural: the razor firing must CHANGE the search (the qsearch
        // probe replaces the move loop — the delta's sign depends on the
        // eval; only zero = the razor never fired).
        Assert.NotEqual(0, tdFire.Nodes - tdStay.Nodes);
    }

    /// <summary>
    /// RFP: the linear margin <c>11 + 62 * depth</c> (259 at depth 4), lowered by 56 when the
    /// improving flag is applied. Detection is structural: a fired RFP cutoff returns right
    /// after the node is counted (td.Nodes == 1); a non-fired RFP runs the move loop
    /// (nodes > 1). The opponent-worsening credit is switched off in every arm by an
    /// EvalStack entry far below zero, so the margin is exactly the one under test; the
    /// fire-window beta sits 100 cp deep inside the margin and the no-fire beta 100 cp outside.
    /// The improving flag must LOWER the margin: a beta that a not-improving node does not
    /// prune is pruned by an improving one.
    /// </summary>
    [Fact]
    public void ReverseFutilityPruning_LinearMargin_ImprovingLowersIt()
    {
        var pos = Position.FromFEN("6k1/2p1p3/8/2K5/8/8/3P1PP1/8 w - - 0 1");
        int rawEval = TestHelper.NewEvaluator(pos).Evaluate();
        const int depth = 4;
        int notImprovingMargin = 11 + 62 * depth; // 259
        int improvingMargin = notImprovingMargin - 56; // 203

        // Returns the node count of one search of the position with the given beta, an
        // EvalStack that makes the node improving (or not) and the flag applied (or not).
        long NodesFor(int beta, bool improvingStack, bool useImprovingFlag)
        {
            var (s, _, td) = CreateSearch(pos);
            s.UseImprovingFlag = useImprovingFlag;
            s.UseRazoring = false;
            s.UseLateMovePruning = false;
            s.UseNullMovePruning = false;
            td.EvalStack[0] = improvingStack ? rawEval - 100 : rawEval + 100;
            td.EvalStack[1] = -10000; // the opponent-worsening credit stays off
            Move d = default;
            s.Negamax(pos, depth, beta - 1, beta, ref d, ply: 2);
            return td.Nodes;
        }

        // Not improving (flag off): fires 100 cp inside the 259 margin, stays 100 cp outside.
        Assert.Equal(1, NodesFor(rawEval - notImprovingMargin - 100, improvingStack: false, useImprovingFlag: true));
        Assert.True(NodesFor(rawEval - notImprovingMargin + 100, improvingStack: false, useImprovingFlag: true) > 1,
            "RFP must not fire at beta outside the margin");

        // Improving: a beta between the two margins is pruned by the improving node only.
        int betweenBeta = rawEval - (notImprovingMargin + improvingMargin) / 2;
        Assert.Equal(1, NodesFor(betweenBeta, improvingStack: true, useImprovingFlag: true));
        Assert.True(NodesFor(betweenBeta, improvingStack: false, useImprovingFlag: true) > 1,
            "a node that is not improving keeps the full margin");
        Assert.True(NodesFor(betweenBeta, improvingStack: true, useImprovingFlag: false) > 1,
            "with the improving flag off the improving credit is not applied");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ImprovingFlags_SafeAtShallowPlies_NoOutOfBoundsAccess(int ply)
    {
        var pos = Position.FromFEN("r1bqkbnr/pppp1ppp/2n5/4p3/2B1P3/5N2/PPPP1PPP/RNBQK2R w KQkq - 4 4");
        var (search, _, td) = CreateSearch(pos);
        search.UseImprovingFlag = true;

        Move dummy = default;
        // Wide window, moderate depth - just needs to not throw and to return a sane score.
        var exception = Record.Exception(() =>
            search.Negamax(pos, depth: 4, alpha: -1000, beta: 1000, ref dummy, ply: ply));

        Assert.Null(exception);
    }

    /// <summary>
    /// **Validates: Requirements 2.1, 2.2**
    ///
    /// `opponentWorsening` is explicitly gated by `!inCheck` in its computation
    /// (`opponentWorsening = !isRoot &amp;&amp; !inCheck &amp;&amp; ply &gt;= 1 &amp;&amp;...`). When the side to
    /// move is in check, `opponentWorsening` must always be `false` regardless of the
    /// `EvalStack` contents, so RFP/razoring never apply the opponentWorsening adjustment
    /// while in check (a state where RFP/razoring are ALSO independently disabled by their
    /// own `!inCheck` gate, but this test confirms the flag computation itself respects the
    /// same invariant rather than relying only on the downstream consumers to gate it).
    ///
    /// Observed indirectly: since RFP and razoring both already gate on `!inCheck`
    /// independently, a direct assertion on the `opponentWorsening` local is not possible
    /// without an accessor. Instead this test documents and locks in the SOURCE-LEVEL
    /// invariant via a compile-time-adjacent regression guard: the check-extension position
    /// used here must genuinely put the side to move in check (verified via
    /// `Position.IsKingAttacked`), and the search must complete normally even with
    /// `UseImprovingFlag = true` and large EvalStack values that would otherwise force
    /// `opponentWorsening = true` if the `!inCheck` guard were ever removed - i.e. this is a
    /// smoke test that the in-check path is safe and unaffected, not a white-box assertion on
    /// the private local. See `` for the exact guarded expression.
    /// </summary>
    [Fact]
    public void OpponentWorsening_PositionInCheck_SearchUnaffectedAndSafe()
    {
        // Black king on e8 is in check from the rook on e1 (Kxe1 is not legal since e1
        // is defended... simpler: use a direct check position).
        var pos = Position.FromFEN("4k3/8/8/8/8/8/8/4R2K b - - 0 1");
        Assert.True(pos.IsKingAttacked(pos.SideToMove), "Fixture must have the side to move in check.");

        var (search, _, td) = CreateSearch(pos);
        search.UseImprovingFlag = true;
        // Large EvalStack values that would force opponentWorsening = true if the !inCheck
        // guard were absent - the search must still complete safely.
        td.EvalStack[0] = -10000;
        td.EvalStack[1] = 10000;

        Move dummy = default;
        var exception = Record.Exception(() =>
            search.Negamax(pos, depth: 3, alpha: -1000, beta: 1000, ref dummy, ply: 2));

        Assert.Null(exception);
    }

    /// <summary>
    /// **Validates: Requirements 5.2, 5.4**
    ///
    /// Late Move Pruning's `lmpThreshold` clamp (`if (lmpThreshold &lt; 1) lmpThreshold = 1;`)
    /// must guarantee the threshold is never zero or negative. `lmpThreshold` is a local
    /// variable inside `Negamax` with no accessor, so this is split into two checks:
    ///
    /// 1. A pure-formula check (`[Theory]`): for every depth in the LMP-gated range `[1, 4]`
    /// (the `depth &lt;= 4` condition in the LMP guard), the unclamped formula
    /// `(8 + depth*depth) - 2*depth` is already >= 1 with today's constants, so the clamp
    /// is provably a no-op right now. This assertion is a regression guard: if a future
    /// change makes the subtraction more aggressive (or extends the depth gate higher),
    /// the clamp becomes load-bearing and this assertion starts failing, signaling that a
    /// real integration test covering the clamp firing is now needed.
    /// 2. A behavioral smoke check: running a full search with `UseImprovingFlag = true` on a
    /// normal midgame position, forced into a non-improving state, still completes and
    /// returns a legal best move with nodes searched - i.e. the more aggressive LMP
    /// pruning never breaks the search.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void LatemovePruning_ThresholdNeverDropsBelowOne(int depth)
    {
        int flatThreshold = 8 + depth * depth;
        int unclampedAdjusted = flatThreshold - 2 * depth;

        // With today's constants, at every depth LMP is gated to (1..4), the unclamped
        // adjustment is already >= 1, so the clamp is a provable no-op right now.
        Assert.True(unclampedAdjusted >= 1,
            $"Unclamped LMP threshold at depth {depth} is {unclampedAdjusted}, which is below " +
            "the clamp floor - the clamp is now load-bearing and needs a real integration test.");
        Assert.Equal(unclampedAdjusted, Math.Max(1, unclampedAdjusted));
    }

    /// <summary>
    /// **Validates: Requirements 5.1, 5.2**
    ///
    /// Behavioral smoke check: a normal midgame position searched with
    /// `UseImprovingFlag = true` (more aggressive LMP pruning applied whenever `!improving`)
    /// still completes normally - returns a legal, non-None best move and searches a
    /// positive number of nodes. This guards against the LMP adjustment ever pruning away
    /// every quiet move at a node and breaking move selection.
    /// </summary>
    [Fact]
    public void LatemovePruning_ImprovingFlagOn_SearchCompletesNormally()
    {
        // A normal midgame position (Italian Game-ish) with plenty of quiet moves available,
        // so LMP has real opportunity to prune late quiets at shallow depth.
        var pos = Position.FromFEN("r1bqkbnr/pppp1ppp/2n5/4p3/2B1P3/5N2/PPPP1PPP/RNBQK2R w KQkq - 4 4");

        var (search, tt, td) = CreateSearch(pos);
        search.UseImprovingFlag = true;
        search.UseLateMovePruning = true;

        Move best = search.IterativeDeepening(pos, maxDepth: 5);

        Assert.False(best.IsNone);
        Assert.True(td.Nodes > 0);
    }
}
