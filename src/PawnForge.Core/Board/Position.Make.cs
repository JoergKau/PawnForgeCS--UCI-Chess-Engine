// ═══════════════════════════════════════════════════════════════════════════════
// BOARD · the make of a move, written against the position's own fields
// ═══════════════════════════════════════════════════════════════════════════════

using System.Runtime.CompilerServices;

namespace PawnForge.Core.Board;

public partial class Position
{
    /// <summary>Piece-type index (0 = pawn .. 5 = king) of each of the 13 piece values.</summary>
    private static readonly byte[] TypeOf = { 0, 0, 1, 2, 3, 4, 5, 0, 1, 2, 3, 4, 5 };

    /// <summary>Colour of each of the 13 piece values: 0 for WP..WK, 1 for BP..BK and for the empty square
    /// (the same rule as <see cref="IsWhite"/>, which treats a non-white piece as black).</summary>
    private static readonly byte[] ColorOf = { 1, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1 };

    /// <summary>
    /// Makes a move: board, bitboards, mailbox, Zobrist keys, castling rights, en-passant square,
    /// clocks, side to move, the dirty-piece record and the pin/check bitboards. This is the body of
    /// <see cref="MoveExecution.MakeMove"/>, moved next to the fields it updates: the former version
    /// went through a method per field update and recomputed castling and en-passant keys flag by flag.
    /// The result - every field, every key, the order of the dirty-piece record - is identical.
    /// </summary>
    internal void MakeMoveCore(Move m)
    {
        int from = m.From;
        int to = m.To;
        int origSide = SideToMove;
        Piece[] brd = board;
        ulong[] ps = Zobrist.PieceSquareFlat;

        Piece moving = brd[from];
        int capturedSquare = m.IsEnPassant ? (origSide == 0 ? to - 8 : to + 8) : to;
        Piece captured = brd[capturedSquare];

        DirtyPieceCount = 0;
        SaveHistory(m, captured, capturedSquare);

        ulong key = ZobristKey;
        ulong pawnKey = PawnKey;
        ulong nonPawnWhite = NonPawnKeyWhite;
        ulong nonPawnBlack = NonPawnKeyBlack;

        // Old en-passant file and old castling flags leave the key.
        int oldEp = EnPassantSquare;
        if (oldEp != -1) key ^= Zobrist.EnPassantFile[oldEp & 7];
        int oldRights = CastlingRights;
        key ^= CastlingKeyOf(oldRights);

        // Moving piece leaves its square.
        int movingColor = ColorOf[(int)moving];
        int movingIndex = TypeOf[(int)moving];
        ulong fromKey = ps[(int)moving * 64 + from];
        key ^= fromKey;
        if (movingIndex == 0) pawnKey ^= fromKey;
        else if (movingColor == 0) nonPawnWhite ^= fromKey;
        else nonPawnBlack ^= fromKey;
        ClearPiece(movingColor, movingIndex, from);
        RecordDirtyPiece(from, moving, added: false);

        // Captured piece (en passant: the pawn behind the target square) leaves the board.
        if (captured != Piece.Empty)
        {
            ulong capKey = ps[(int)captured * 64 + capturedSquare];
            key ^= capKey;
            int capColor = ColorOf[(int)captured];
            int capIndex = TypeOf[(int)captured];
            if (capIndex == 0) pawnKey ^= capKey;
            else if (capColor == 0) nonPawnWhite ^= capKey;
            else nonPawnBlack ^= capKey;
            ClearPiece(capColor, capIndex, capturedSquare);
            RecordDirtyPiece(capturedSquare, captured, added: false);
        }

        // The mailbox move; a promotion replaces the piece (the white constant is translated for black).
        brd[to] = moving;
        brd[from] = Piece.Empty;
        Piece placed = moving;
        if (m.Promoted != 0)
        {
            placed = (Piece)m.Promoted;
            if (origSide == 1)
            {
                if (placed == Piece.WQ) placed = Piece.BQ;
                else if (placed == Piece.WR) placed = Piece.BR;
                else if (placed == Piece.WB) placed = Piece.BB;
                else if (placed == Piece.WN) placed = Piece.BN;
            }
            brd[to] = placed;
        }

        // En passant: only the mailbox of the captured pawn's square is cleared here (bitboards and keys
        // were handled by the capture block above, whose square is the pawn's real square).
        if (m.IsEnPassant) brd[capturedSquare] = Piece.Empty;

        int placedColor = ColorOf[(int)placed];
        int placedIndex = TypeOf[(int)placed];
        SetPiece(placedColor, placedIndex, to);
        RecordDirtyPiece(to, placed, added: true);

        if (m.IsCastle) MakeCastlingRook(m, ref key, ref nonPawnWhite, ref nonPawnBlack);

        // The placed piece enters the key.
        ulong toKey = ps[(int)placed * 64 + to];
        key ^= toKey;
        if (placedIndex == 0) pawnKey ^= toKey;
        else if (placedColor == 0) nonPawnWhite ^= toKey;
        else nonPawnBlack ^= toKey;

        // Castling rights (king moves, rook moves and rook captures) and their keys.
        int rights = oldRights;
        if (moving == Piece.WK) rights &= ~(1 | 2);
        if (moving == Piece.BK) rights &= ~(4 | 8);
        if (from == 7 || capturedSquare == 7) rights &= ~1;
        if (from == 0 || capturedSquare == 0) rights &= ~2;
        if (from == 63 || capturedSquare == 63) rights &= ~4;
        if (from == 56 || capturedSquare == 56) rights &= ~8;
        SetCastlingRights(rights);
        key ^= CastlingKeyOf(rights);

        // The en-passant square is set after EVERY double push, even without an adjacent enemy pawn.
        ClearEnPassant();
        if (moving == Piece.WP && to - from == 16)
        {
            int epSquare = from + 8;
            SetEnPassant(epSquare);
            key ^= Zobrist.EnPassantFile[epSquare & 7];
        }
        else if (moving == Piece.BP && from - to == 16)
        {
            int epSquare = from - 8;
            SetEnPassant(epSquare);
            key ^= Zobrist.EnPassantFile[epSquare & 7];
        }

        if (movingIndex == 0 || captured != Piece.Empty) SetHalfmoveClock(0);
        else IncrementHalfmoveClock();
        if (origSide == 1) IncrementFullmoveNumber();

        ToggleSide();
        key ^= Zobrist.Side;

        ZobristKey = key;
        PawnKey = pawnKey;
        NonPawnKeyWhite = nonPawnWhite;
        NonPawnKeyBlack = nonPawnBlack;

        UpdateKingThreats();
    }

    /// <summary>Moves the rook of a castling move (mailbox, bitboards, keys, dirty record).</summary>
    private void MakeCastlingRook(Move m, ref ulong key, ref ulong nonPawnWhite, ref ulong nonPawnBlack)
    {
        int rookFrom, rookTo, color;
        Piece rook;
        if (m.From == 4 && m.To == 6) { rookFrom = 7; rookTo = 5; color = 0; rook = Piece.WR; }
        else if (m.From == 4 && m.To == 2) { rookFrom = 0; rookTo = 3; color = 0; rook = Piece.WR; }
        else if (m.From == 60 && m.To == 62) { rookFrom = 63; rookTo = 61; color = 1; rook = Piece.BR; }
        else if (m.From == 60 && m.To == 58) { rookFrom = 56; rookTo = 59; color = 1; rook = Piece.BR; }
        else return;

        ulong[] ps = Zobrist.PieceSquareFlat;
        board[rookFrom] = Piece.Empty;
        board[rookTo] = rook;
        ulong delta = ps[(int)rook * 64 + rookFrom] ^ ps[(int)rook * 64 + rookTo];
        key ^= delta;
        if (color == 0) nonPawnWhite ^= delta; else nonPawnBlack ^= delta;
        ClearPiece(color, 3, rookFrom);
        RecordDirtyPiece(rookFrom, rook, false);
        SetPiece(color, 3, rookTo);
        RecordDirtyPiece(rookTo, rook, true);
    }

    /// <summary>
    /// Unmakes a move: the exact inverse of <see cref="MakeMoveCore"/>. Keys, castling rights, en-passant
    /// square, clocks and the pin/check bitboards come back from the history record that the make saved
    /// (read in place, not copied); only the pieces are moved back.
    /// </summary>
    internal void UnmakeMoveCore(Move m)
    {
        int idx = --historyPly;
        ref History h = ref historyStack[idx];
        DirtyPieceCount = 0;

        ToggleSide();

        ZobristKey = h.ZobristKey;
        PawnKey = h.PawnKey;
        NonPawnKeyWhite = h.NonPawnKeyWhite;
        NonPawnKeyBlack = h.NonPawnKeyBlack;

        int from = m.From;
        int to = m.To;
        Piece[] brd = board;
        Piece movedPiece = brd[to];
        int color = ColorOf[(int)movedPiece];

        ClearPiece(color, TypeOf[(int)movedPiece], to);

        Piece pieceToRestore = m.Promoted != 0 ? (SideToMove == 0 ? Piece.WP : Piece.BP) : movedPiece;
        brd[from] = pieceToRestore;
        brd[to] = Piece.Empty;
        SetPiece(color, TypeOf[(int)pieceToRestore], from);

        Piece captured = h.Captured;
        if (captured != Piece.Empty)
        {
            int capSq = h.CapturedSquare;
            brd[capSq] = captured;
            SetPiece(ColorOf[(int)captured], TypeOf[(int)captured], capSq);
        }

        EnPassantSquare = h.EnPassantSquare;
        CastlingRights = h.CastlingRights;
        HalfmoveClock = h.HalfmoveClock;
        FullmoveNumber = h.FullmoveNumber;

        if (m.IsCastle) UnmakeCastlingRook(m);

        pinned[0] = h.Pinned0;
        pinned[1] = h.Pinned1;
        checkers[0] = h.Checkers0;
        checkers[1] = h.Checkers1;
    }

    /// <summary>Puts the rook of a castling move back (mailbox and bitboards).</summary>
    private void UnmakeCastlingRook(Move m)
    {
        int rookFrom, rookTo, color;
        Piece rook;
        if (m.From == 4 && m.To == 6) { rookFrom = 7; rookTo = 5; color = 0; rook = Piece.WR; }
        else if (m.From == 4 && m.To == 2) { rookFrom = 0; rookTo = 3; color = 0; rook = Piece.WR; }
        else if (m.From == 60 && m.To == 62) { rookFrom = 63; rookTo = 61; color = 1; rook = Piece.BR; }
        else if (m.From == 60 && m.To == 58) { rookFrom = 56; rookTo = 59; color = 1; rook = Piece.BR; }
        else return;

        board[rookFrom] = rook;
        board[rookTo] = Piece.Empty;
        ClearPiece(color, 3, rookTo);
        SetPiece(color, 3, rookFrom);
    }
    /// <summary>The combined Zobrist key of a castling-rights mask, by table lookup.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong CastlingKeyOf(int rights) => CastlingKeyTable[rights & 15];

    /// <summary>The XOR of the Zobrist keys of the rights set in each of the 16 masks. Built from
    /// <see cref="Zobrist.Castling"/> when the position class is first used; the keys are fixed
    /// for the life of the process unless a test re-seeds them, which the tests do before any position exists.</summary>
    private static readonly ulong[] CastlingKeyTable = BuildCastlingKeyTable();

    private static ulong[] BuildCastlingKeyTable()
    {
        var table = new ulong[16];
        for (int mask = 0; mask < 16; mask++)
        {
            ulong k = 0UL;
            for (int bit = 0; bit < 4; bit++)
                if ((mask & (1 << bit)) != 0) k ^= Zobrist.Castling[bit];
            table[mask] = k;
        }
        return table;
    }
}
