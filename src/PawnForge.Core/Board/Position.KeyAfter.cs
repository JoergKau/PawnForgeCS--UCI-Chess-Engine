// ═══════════════════════════════════════════════════════════════════════════════
// BOARD · the Zobrist key a move will produce, computed without making the move
// ═══════════════════════════════════════════════════════════════════════════════

using System.Runtime.CompilerServices;

namespace PawnForge.Core.Board;

public partial class Position
{
    /// <summary>
    /// The Zobrist key the position will have after <paramref name="m"/> is made, computed from the
    /// current key and the move alone (no board change). It mirrors the key updates of
    /// <see cref="MoveExecution.MakeMove"/> exactly - moving piece, capture (also en passant), promotion,
    /// the castling rook, the castling-rights change, the old and the new en-passant file and the side
    /// to move - so it equals <see cref="ZobristKey"/> after the make for every legal move.
    /// <para>PURPOSE: the search issues the transposition-table prefetch for the child BEFORE it makes
    /// the move, so the memory request runs while the board update and the network update are
    /// executed. A table probe that follows a prefetch issued only after those updates still waits
    /// for memory: about a sixth of all search time was spent in exactly that wait.</para>
    /// The move must be pseudo-legal for this position (a stale or foreign move yields an arbitrary
    /// key, which is harmless for a prefetch).
    /// </summary>
    /// <param name="m">The move to be made by the side to move.</param>
    /// <returns>The key after the move.</returns>
    public ulong KeyAfter(Move m)
    {
        ulong[,] pieceSquare = Zobrist.PieceSquare;
        int from = m.From;
        int to = m.To;
        bool white = SideToMove == 0;

        Piece moving = board[from];
        int capturedSquare = m.IsEnPassant ? (white ? to - 8 : to + 8) : to;
        Piece captured = board[capturedSquare];

        ulong key = ZobristKey ^ Zobrist.Side;
        if (EnPassantSquare != -1) key ^= Zobrist.EnPassantFile[EnPassantSquare & 7];

        key ^= pieceSquare[(int)moving, from];
        if (captured != Piece.Empty) key ^= pieceSquare[(int)captured, capturedSquare];

        Piece placed = moving;
        if (m.Promoted != 0)
        {
            placed = (Piece)m.Promoted;
            if (!white)
            {
                // Black promotions carry the white constant; the make translates it.
                if (placed == Piece.WQ) placed = Piece.BQ;
                else if (placed == Piece.WR) placed = Piece.BR;
                else if (placed == Piece.WB) placed = Piece.BB;
                else if (placed == Piece.WN) placed = Piece.BN;
            }
        }
        key ^= pieceSquare[(int)placed, to];

        if (m.IsCastle)
        {
            // The rook hops over the king; the squares are the ones HandleCastlingRookMove uses.
            if (from == 4 && to == 6) key ^= pieceSquare[(int)Piece.WR, 7] ^ pieceSquare[(int)Piece.WR, 5];
            else if (from == 4 && to == 2) key ^= pieceSquare[(int)Piece.WR, 0] ^ pieceSquare[(int)Piece.WR, 3];
            else if (from == 60 && to == 62) key ^= pieceSquare[(int)Piece.BR, 63] ^ pieceSquare[(int)Piece.BR, 61];
            else if (from == 60 && to == 58) key ^= pieceSquare[(int)Piece.BR, 56] ^ pieceSquare[(int)Piece.BR, 59];
        }

        // Castling rights: the same rules as MoveExecution.UpdateCastlingRights.
        int oldRights = CastlingRights;
        int rights = oldRights;
        if (moving == Piece.WK) rights &= ~(1 | 2);
        if (moving == Piece.BK) rights &= ~(4 | 8);
        if (from == 7 || capturedSquare == 7) rights &= ~1;
        if (from == 0 || capturedSquare == 0) rights &= ~2;
        if (from == 63 || capturedSquare == 63) rights &= ~4;
        if (from == 56 || capturedSquare == 56) rights &= ~8;
        if (rights != oldRights) key ^= CastlingKey(oldRights) ^ CastlingKey(rights);

        // A double push always sets the en-passant file (even without an adjacent enemy pawn).
        if (moving == Piece.WP && to - from == 16) key ^= Zobrist.EnPassantFile[(from + 8) & 7];
        else if (moving == Piece.BP && from - to == 16) key ^= Zobrist.EnPassantFile[(from - 8) & 7];

        return key;
    }

    /// <summary>The combined Zobrist key of a castling-rights mask (the XOR of the key of every right that is set).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong CastlingKey(int rights)
    {
        ulong k = 0UL;
        if ((rights & 1) != 0) k ^= Zobrist.Castling[0];
        if ((rights & 2) != 0) k ^= Zobrist.Castling[1];
        if ((rights & 4) != 0) k ^= Zobrist.Castling[2];
        if ((rights & 8) != 0) k ^= Zobrist.Castling[3];
        return k;
    }
}
