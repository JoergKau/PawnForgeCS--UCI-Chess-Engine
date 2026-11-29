using PawnForge.Core.Board;
using Xunit;

namespace PawnForge.Tests;

/// <summary>
/// <see cref="Position.KeyAfter"/> must equal the Zobrist key a real make produces, for every kind
/// of move: quiet moves, captures, double pushes, en passant, promotions (white and black, with
/// and without capture), castling and every move that changes the castling rights. The search uses
/// it to prefetch the child's table bucket before the move is made; a wrong key would only cost
/// the prefetch, but the test pins it so a regression is visible instead of silently slow.
/// </summary>
public class KeyAfterTests
{
    // Standard perft positions (castling, en passant, promotions, pins) plus two promotion-heavy
    // and one en-passant position. Every FEN is verified against the oracle at test time.
    private static readonly string[] Fens =
    {
        "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1",
        "r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1",
        "8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - - 0 1",
        "r3k2r/Pppp1ppp/1b3nbN/nP6/BBP1P3/q4N2/Pp1P2PP/R2Q1RK1 w kq - 0 1",
        "rnbq1k1r/pp1Pbppp/2p5/8/2B5/8/PPP1NnPP/RNBQK2R w KQ - 1 8",
        "r4rk1/1pp1qppp/p1np1n2/2b1p1B1/2B1P1b1/P1NP1N2/1PP1QPPP/R4RK1 w - - 0 10",
        "rnbqkbnr/ppp1p1pp/8/3pPp2/8/8/PPPP1PPP/RNBQKBNR w KQkq f6 0 3",
    };

    [Fact]
    public void KeyAfter_EqualsTheKeyOfTheMadeMove_OverRandomWalks()
    {
        var random = new Random(12345);
        int checkedMoves = 0;
        foreach (string fen in Fens)
        {
            Stockfish.VerifyFen(fen);
            Position pos = Position.FromFEN(fen);
            Span<Move> buffer = new Move[256];
            for (int step = 0; step < 400; step++)
            {
                int count = pos.GenerateMoves(buffer);
                if (count == 0) break;

                // Every legal move of this node: the predicted key must match the made one.
                for (int i = 0; i < count; i++)
                {
                    Move m = buffer[i];
                    ulong predicted = pos.KeyAfter(m);
                    Piece captured = pos.MakePublicMove(m);
                    Assert.Equal(pos.ZobristKey, predicted);
                    Assert.Equal(pos.ComputeZobristKey(), predicted);
                    pos.UnmakePublicMove(m, captured);
                    checkedMoves++;
                }

                // Continue the walk with a random legal move.
                Move next = buffer[random.Next(count)];
                pos.MakePublicMove(next);
                if (pos.IsDraw()) break;
            }
        }
        Assert.True(checkedMoves > 5000, $"only {checkedMoves} moves were checked");
    }

    [Fact]
    public void KeyAfter_CoversCastlingEnPassantAndPromotion()
    {
        // Hand-picked nodes in which each special move kind exists, so the random walk is not the only
        // evidence that those branches were exercised.
        (string Fen, Func<Move, bool> Kind)[] cases =
        {
            ("r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1", m => m.IsCastle),
            ("rnbqkbnr/ppp1p1pp/8/3pPp2/8/8/PPPP1PPP/RNBQKBNR w KQkq f6 0 3", m => m.IsEnPassant),
            ("rnbq1k1r/pp1Pbppp/2p5/8/2B5/8/PPP1NnPP/RNBQK2R w KQ - 1 8", m => m.Promoted != 0),
            ("8/P6k/8/8/8/8/p6K/8 b - - 0 1", m => m.Promoted != 0),
        };
        foreach (var (fen, kind) in cases)
        {
            Stockfish.VerifyFen(fen);
            Position pos = Position.FromFEN(fen);
            Span<Move> buffer = new Move[256];
            int count = pos.GenerateMoves(buffer);
            int seen = 0;
            for (int i = 0; i < count; i++)
            {
                Move m = buffer[i];
                if (!kind(m)) continue;
                seen++;
                ulong predicted = pos.KeyAfter(m);
                Piece captured = pos.MakePublicMove(m);
                Assert.Equal(pos.ZobristKey, predicted);
                pos.UnmakePublicMove(m, captured);
            }
            Assert.True(seen > 0, $"no special move found in {fen}");
        }
    }
}
