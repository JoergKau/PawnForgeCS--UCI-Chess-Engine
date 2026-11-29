namespace PawnForge.Core.Board;

/// <summary>
/// The make/unmake entry points (the bodies are <see cref="Position.MakeMoveCore"/> and
/// <see cref="Position.UnmakeMoveCore"/> in Position.Make.cs, next to the fields they update).
/// The make/unmake state machine: applies a move to the position and restores
/// it exactly on unmake. Everything the search relies on is updated here in
/// one pass:
///
/// MAKE (MakeMoveInternal):
/// 1. save full state to the history stack (move, captured piece +
/// square, EP square, castling rights, clocks, Zobrist key)
/// 2. XOR out: old EP file, old castling flags, moving piece
/// 3. handle capture (XOR out captured piece, clear bitboard; for EP
/// the mailbox clear happens separately - the square differs)
/// 4. promotions: translate the color-coded piece, place on target
/// 5. castling: move the rook (bitboards + mailbox + hash)
/// 6. XOR in: placed piece, new castling flags
/// 7. update EP square (ALWAYS after double pushes), clocks, side
/// 8. refresh cached pin/checker bitboards
///
/// UNMAKE: pops the history entry and restores everything wholesale
/// (no reverse-XOR) - the exact inverse of the make steps.
///
/// INVARIANT: after Make+Unmake the position is BIT-IDENTICAL to before
/// (verified by perft and the Zobrist consistency tests). Any divergence
/// here poisons movegen, hash and evaluation simultaneously.
/// </summary>
public static class MoveExecution
{
    /// <summary>
    /// Executes a move on the position, updating all state including bitboards,
    /// zobrist key, castling rights, en passant, and clocks.
    /// </summary>
    /// <param name="pos">The position to modify</param>
    /// <param name="m">The move to make</param>
    public static void MakeMove(Position pos, Move m)
    {
        // The body lives next to the fields it updates (Position.Make.cs).
        pos.MakeMoveCore(m);
    }

    /// <summary>
    /// Unmakes a move, restoring the position to its previous state.
    /// </summary>
    /// <param name="pos">The position to modify</param>
    /// <param name="m">The move to unmake</param>
    /// <param name="captured">The captured piece (from MakeMove)</param>
    public static void UnmakeMove(Position pos, Move m, Piece captured)
    {
        // The body lives next to the fields it restores (Position.Make.cs).
        pos.UnmakeMoveCore(m);
    }
}
