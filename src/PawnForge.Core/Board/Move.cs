using System.Runtime.CompilerServices;

namespace PawnForge.Core.Board;

/// <summary>How a move alters the position beyond a simple piece displacement.</summary>
public enum MoveType
{
    Normal,
    Castle,
    EnPassant
}

/// <summary>
/// A chess move packed into one 32-bit word: from/to square indices plus flags.
///
/// LAYOUT: bits 0-5 From, bits 6-11 To, bits 12-15 Promoted, bit 16 IsEnPassant,
/// bit 17 IsCastle. The public surface is the one of the former positional record
/// (properties, value equality, the five-argument constructor with the same parameter
/// names, <see cref="Deconstruct"/>), so no caller changed. The word is four bytes
/// where the record needed sixteen: move lists, picker buffers and the history stack
/// shrink to a quarter of their size, a copy is one register move and an equality test
/// is one compare - the search touches moves on every node.
///
/// Promoted stores a COLOR-CODED Piece constant (WQ=5 / BQ=11); for black
/// promotions the white constant is stored and translated during make.
/// Equality is by value; Move.None (default) marks "no move".
/// </summary>
public readonly struct Move : IEquatable<Move>
{
    private const int ToShift = 6;
    private const int PromotedShift = 12;
    private const uint EnPassantBit = 1u << 16;
    private const uint CastleBit = 1u << 17;

    private readonly uint _data;

    /// <summary>Creates a move from its parts. Squares are masked to 6 bits, the promotion piece to 4.</summary>
    /// <param name="From">Source square index 0-63 (A1 = 0).</param>
    /// <param name="To">Target square index 0-63.</param>
    /// <param name="Promoted">Colored Piece constant for promotions, else 0.</param>
    /// <param name="IsEnPassant">True for en-passant captures (target differs from the captured pawn's square).</param>
    /// <param name="IsCastle">True for castling (king moves two files; the rook move is implicit).</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Move(int From, int To, int Promoted = 0, bool IsEnPassant = false, bool IsCastle = false)
    {
        _data = (uint)(From & 63)
              | ((uint)(To & 63) << ToShift)
              | ((uint)(Promoted & 15) << PromotedShift)
              | (IsEnPassant ? EnPassantBit : 0u)
              | (IsCastle ? CastleBit : 0u);
    }

    /// <summary>Source square index 0-63.</summary>
    public int From
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)(_data & 63u);
    }

    /// <summary>Target square index 0-63.</summary>
    public int To
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)((_data >> ToShift) & 63u);
    }

    /// <summary>Colored Piece constant for promotions, else 0.</summary>
    public int Promoted
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)((_data >> PromotedShift) & 15u);
    }

    /// <summary>True for en-passant captures.</summary>
    public bool IsEnPassant
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_data & EnPassantBit) != 0;
    }

    /// <summary>True for castling.</summary>
    public bool IsCastle
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_data & CastleBit) != 0;
    }

    /// <summary>The invalid "no move" sentinel (From == To).</summary>
    public static Move None => default;

    /// <summary>True when From == To (the sentinel and any other degenerate move).</summary>
    public bool IsNone
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ((_data ^ (_data >> ToShift)) & 63u) == 0;
    }

    /// <summary>The raw 18-bit payload (squares, promotion and the two flags); equal moves have equal values.</summary>
    internal uint Raw
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _data;
    }

    public MoveType MoveType => IsCastle ? MoveType.Castle : (IsEnPassant ? MoveType.EnPassant : MoveType.Normal);
    public Piece PromotionPiece => Promoted != 0 ? (Piece)Promoted : Piece.Empty;

    /// <summary>Splits the move back into the five constructor arguments.</summary>
    public void Deconstruct(out int From, out int To, out int Promoted, out bool IsEnPassant, out bool IsCastle)
    {
        From = this.From;
        To = this.To;
        Promoted = this.Promoted;
        IsEnPassant = this.IsEnPassant;
        IsCastle = this.IsCastle;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(Move other) => _data == other._data;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Move other && _data == other._data;

    /// <inheritdoc />
    public override int GetHashCode() => (int)_data;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(Move left, Move right) => left._data == right._data;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(Move left, Move right) => left._data != right._data;

    public override string ToString()
    {
        var s = $"{Square.ToString(From)}{Square.ToString(To)}";
        if (Promoted != 0)
        {
            // UCI promotion format: q(queen), r(rook), b(bishop), n(knight)
            // Promoted stores actual Piece enum values:
            // White: WN=2, WB=3, WR=4, WQ=5
            // Black: BN=8, BB=9, BR=10, BQ=11
            s += (Piece)Promoted switch
            {
                Piece.WQ or Piece.BQ => "q",
                Piece.WR or Piece.BR => "r",
                Piece.WB or Piece.BB => "b",
                Piece.WN or Piece.BN => "n",
                _ => "q"  // Fallback to queen (should not happen)
            };
        }
        return s;
    }
}
