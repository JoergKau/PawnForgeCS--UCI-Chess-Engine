using PawnForge.Core.Board;
using PawnForge.Core.Search;
using PawnForge.Core.TranspositionTable;
using Xunit;

namespace PawnForge.Tests;

/// <summary>
/// Bug 152: every node must be counted exactly once. The main search counts a node when it
/// enters it; a leaf that then drops into quiescence (remaining depth zero, the razoring
/// drop) used to be counted a second time there, which inflated every reported node total
/// and NPS by about 1.4 without changing the tree. These tests pin the counting rule on
/// positions small enough to count by hand.
/// </summary>
public class NodeCountingTests
{
    private const string StartPos = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";

    private static Search NewSearch(Position pos, ThreadData td)
        => new(new TTable(4), td, new SearchSignal(), TestHelper.NewEvaluator(pos),
               getTotalNodes: null, onInfo: null);

    /// <summary>
    /// A depth-1 search of the start position visits the root and its twenty children. With
    /// the material-only evaluator every child scores the same, so no move raises alpha after
    /// the first and nothing is re-searched; every child is a leaf with nothing to capture, so
    /// the count is exactly 1 + 20 = 21. Twenty is the legal move count of the start position
    /// (checked against the external oracle when one is installed). Before the fix the count
    /// was 41.
    /// </summary>
    [Fact]
    public void DepthOneSearch_CountsRootPlusEveryChildOnce()
    {
        Stockfish.VerifyFen(StartPos);
        if (Stockfish.IsAvailable) Assert.Equal(20, Stockfish.Perft(StartPos, 1));

        var pos = Position.FromFEN(StartPos);
        var evaluator = new MaterialEvaluator();
        evaluator.SetPosition(pos);
        var td = new ThreadData(0);
        new Search(new TTable(4), td, new SearchSignal(), evaluator, getTotalNodes: null, onInfo: null)
            .IterativeDeepening(pos, 1);

        Assert.Equal(21, td.Nodes);
    }

    /// <summary>
    /// The entry for a node the caller has already counted adds nothing for the position
    /// itself; the plain entry adds exactly one. The two entries search the same tree, so the
    /// counts differ by that one node.
    /// </summary>
    [Fact]
    public void QuiescenceCounted_DoesNotCountTheHandedOverNodeAgain()
    {
        // A position with a capture on the board, so quiescence searches children too.
        const string fen = "r1bq1rk1/pp2bppp/2n1pn2/3p4/2PP4/2N1PN2/PP2BPPP/R1BQ1RK1 w - - 0 9";
        Stockfish.VerifyFen(fen);

        var posA = Position.FromFEN(fen);
        var tdA = new ThreadData(0);
        NewSearch(posA, tdA).Quiescence(posA, -1000, 1000, 1);

        var posB = Position.FromFEN(fen);
        var tdB = new ThreadData(0);
        NewSearch(posB, tdB).QuiescenceCounted(posB, -1000, 1000, 1);

        Assert.True(tdB.Nodes >= 0);
        Assert.Equal(tdA.Nodes - 1, tdB.Nodes);
    }
}
