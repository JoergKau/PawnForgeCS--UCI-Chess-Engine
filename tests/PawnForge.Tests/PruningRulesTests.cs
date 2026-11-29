using PawnForge.Core.Search;
using Xunit;

namespace PawnForge.Tests;

/// <summary>
/// Unit tests of the pure pruning rules in <c>PruningRules</c>: reverse futility and internal
/// iterative reduction. They need no search and no evaluator, so every boundary of a rule is
/// pinned exactly; the search-level behaviour is covered by the wiring tests.
/// </summary>
public class PruningRulesTests
{
    // The shipped defaults: direct up to depth 8 (10 when improving), margin 11 + 62 * depth,
    // improving credit 56, verified band of 8 further plies.
    private static RfpVerdict Rfp(int eval, int beta, int depth, bool improving = false, bool worsening = false,
        int maxDepth = 8, int scale = 62, int improvingBonus = 56, int verifyBand = 8)
        => PruningRules.Rfp(eval, beta, depth, improving, worsening, maxDepth, scale, improvingBonus, verifyBand);

    [Fact]
    public void ANodeBelowTheMarginIsNotPruned()
    {
        // Depth 1, not improving: margin 11 + 62 = 73.
        Assert.Equal(RfpAction.Continue, Rfp(172, 100, 1).Action);
        Assert.Equal(RfpAction.Cutoff, Rfp(173, 100, 1).Action);
    }

    [Fact]
    public void ImprovingAndWorseningLowerTheMargin()
    {
        // Depth 2: margin 11 + 124 = 135, minus 56 improving, minus 12 worsening.
        bool Cut(int eval, bool improving, bool worsening) => Rfp(eval, 0, 2, improving, worsening).Action == RfpAction.Cutoff;
        Assert.False(Cut(134, false, false));
        Assert.True(Cut(135, false, false));
        Assert.False(Cut(78, true, false));
        Assert.True(Cut(79, true, false));
        Assert.False(Cut(122, false, true));
        Assert.True(Cut(123, false, true));
        Assert.False(Cut(66, true, true));
        Assert.True(Cut(67, true, true));
    }

    [Fact]
    public void ADirectCutoffReturnsAShareOfTheOvershoot()
    {
        // Overshoot 1000 above beta 50: 38 percent of it is returned above beta.
        RfpVerdict verdict = Rfp(1050, 50, 1);
        Assert.Equal(RfpAction.Cutoff, verdict.Action);
        Assert.Equal(50 + 380, verdict.Score);
        // Negative window: the share is taken of the overshoot, truncated toward zero.
        Assert.Equal(-100 + 50 * 38 / 100, Rfp(-100 + 50, -100, 1, verifyBand: 0, scale: 1).Score);
    }

    [Fact]
    public void DepthDecidesBetweenCutoffVerificationAndNothing()
    {
        const int far = 100_000; // clears every margin
        RfpAction At(int depth, bool improving) => Rfp(far, 0, depth, improving).Action;

        // Not improving: direct up to depth 8, verified up to 16.
        Assert.Equal(RfpAction.Cutoff, At(8, false));
        Assert.Equal(RfpAction.Verify, At(9, false));
        Assert.Equal(RfpAction.Verify, At(16, false));
        Assert.Equal(RfpAction.Continue, At(17, false));
        // Improving: two plies further on both edges.
        Assert.Equal(RfpAction.Cutoff, At(10, true));
        Assert.Equal(RfpAction.Verify, At(11, true));
        Assert.Equal(RfpAction.Verify, At(18, true));
        Assert.Equal(RfpAction.Continue, At(19, true));
    }

    [Fact]
    public void ABandOfZeroTurnsTheVerifiedRangeOff()
    {
        Assert.Equal(RfpAction.Cutoff, Rfp(100_000, 0, 8, verifyBand: 0).Action);
        Assert.Equal(RfpAction.Continue, Rfp(100_000, 0, 9, verifyBand: 0).Action);
    }

    // IIR: enabled, minimum depth 4, micro-riders on (the shipped defaults).
    private static bool Iir(int depth, bool expectsFull, bool hasTtMove, int? ttDepth,
        bool enabled = true, bool microRiders = true)
        => PruningRules.IirApplies(enabled, 4, depth, expectsFull, hasTtMove, ttDepth, microRiders);

    [Fact]
    public void ANodeWithoutATableMoveIsReducedWhenItExpectsAFullSearch()
    {
        Assert.True(Iir(6, expectsFull: true, hasTtMove: false, ttDepth: null));
        // Cut nodes count as full-search nodes: the majority of the tree.
        Assert.False(Iir(6, expectsFull: false, hasTtMove: false, ttDepth: null));
    }

    [Fact]
    public void ANodeWithAFreshTableMoveIsNotReduced()
    {
        Assert.False(Iir(10, expectsFull: true, hasTtMove: true, ttDepth: 10));
        // Exactly four plies shallower is still guidance; five is not.
        Assert.False(Iir(10, expectsFull: true, hasTtMove: true, ttDepth: 6));
        Assert.True(Iir(10, expectsFull: true, hasTtMove: true, ttDepth: 5));
        // Without micro-riders the shallow-entry rule is off.
        Assert.False(Iir(10, expectsFull: true, hasTtMove: true, ttDepth: 5, microRiders: false));
    }

    [Fact]
    public void IirRespectsItsSwitchAndMinimumDepth()
    {
        Assert.False(Iir(6, true, false, null, enabled: false));
        Assert.False(Iir(3, true, false, null));
        Assert.True(Iir(4, true, false, null));
    }

    // ---- history aging (SearchHeuristics.AgeRow) ----

    /// <summary>
    /// The vectorised aging of a history row must equal the scalar expression
    /// <c>(x * 7) / 8</c> (truncation toward zero) for every cell: negative values, values
    /// that are multiples of eight, the extremes of the history range, and row lengths that
    /// are not a multiple of the vector width.
    /// </summary>
    [Theory]
    [InlineData(64)]
    [InlineData(6)]
    [InlineData(37)]
    [InlineData(1)]
    public void AgingARow_EqualsTheScalarExpression(int length)
    {
        var random = new System.Random(length);
        var row = new short[length];
        var expected = new short[length];
        short[] edge = { 0, 1, -1, 7, -7, 8, -8, 9, -9, 8033, -8033, 8488, -8488, 16384, -16384, 32760, -32760 };
        for (int round = 0; round < 50; round++)
        {
            for (int i = 0; i < length; i++)
                row[i] = round == 0 ? edge[i % edge.Length] : (short)random.Next(-32760, 32761);
            for (int i = 0; i < length; i++)
                expected[i] = (short)((row[i] * 7) / 8);

            SearchHeuristics.AgeRow(row);
            Assert.Equal(expected, row);
        }
    }
}
