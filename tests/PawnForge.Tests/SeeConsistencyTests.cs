using PawnForge.Core.Board;
using Xunit;

namespace PawnForge.Tests;

/// <summary>
/// The two exchange evaluations of <see cref="Position"/> are different algorithms (a threshold test
/// and the full value). The move picker uses the threshold test to split good from bad captures and
/// the value to order the good ones; the quiescence search relies on the monotonicity of the
/// threshold test (a capture that passes SEE >= 0 also passes SEE >= -50). This test pins both
/// relations over long random walks, so a change to either function cannot silently break the
/// ordering or the pruning built on top of them.
/// </summary>
public class SeeConsistencyTests
{
    private static readonly string[] Fens =
    {
        "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1",
        "r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1",
        "8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - - 0 1",
        "r3k2r/Pppp1ppp/1b3nbN/nP6/BBP1P3/q4N2/Pp1P2PP/R2Q1RK1 w kq - 0 1",
        "rnbq1k1r/pp1Pbppp/2p5/8/2B5/8/PPP1NnPP/RNBQK2R w KQ - 1 8",
        "r4rk1/1pp1qppp/p1np1n2/2b1p1B1/2B1P1b1/P1NP1N2/1PP1QPPP/R4RK1 w - - 0 10",
    };

    [Fact]
    public void ThresholdTest_IsMonotone_AndAgreesWithTheValueAtZero()
    {
        var random = new Random(4242);
        int captures = 0;
        foreach (string fen in Fens)
        {
            Stockfish.VerifyFen(fen);
            Position pos = Position.FromFEN(fen);
            Span<Move> buffer = new Move[256];
            for (int step = 0; step < 600; step++)
            {
                int count = pos.GenerateMoves(buffer);
                if (count == 0) break;
                for (int i = 0; i < count; i++)
                {
                    Move m = buffer[i];
                    bool capture = m.IsEnPassant || pos.GetPieceAt(m.To) != Piece.Empty;
                    if (!capture) continue;
                    captures++;

                    bool ge0 = pos.SeeGe(m, 0);
                    bool geMinus50 = pos.SeeGe(m, -50);
                    Assert.True(!ge0 || geMinus50, $"SEE >= 0 but not SEE >= -50: {m} in {pos.ToFEN()}");
                    Assert.Equal(pos.SeeValue(m) >= 0, ge0);
                }
                pos.MakePublicMove(buffer[random.Next(count)]);
                if (pos.IsDraw()) break;
            }
        }
        Assert.True(captures > 2000, $"only {captures} captures were checked");
    }
}
