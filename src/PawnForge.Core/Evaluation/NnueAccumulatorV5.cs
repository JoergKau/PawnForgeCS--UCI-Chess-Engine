namespace PawnForge.Core.Evaluation;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// ============================================================================
// NnueAccumulatorV5.cs — scheme-2 accumulator pair (M5), INCREMENTAL
// ----------------------------------------------------------------------------
// Ported from the previous generation's accumulator (the same codebase
// lineage; its incremental design). Same seam contract as the classic NNUE
// accumulator (set position / make after the board's make / unmake before the
// board's unmake / null moves push too), and the SAME update strategy: fully
// incremental with a lazy own-king refresh.
//
// WHY INCREMENTAL IS POSSIBLE AT ALL (the frame-keying finding, carried by our
// NnueFeatureSet2 from day one and pinned by M2's bit-exactness check):
//
// * FrameFlip is stm-INDEPENDENT: 0 for the white POV, 56 for the black POV,
// never a function of pos.SideToMove.
// * The region and the mirror of a POV depend only on that POV's OWN king
// square — also stm-independent.
// * Therefore the feature index of a piece is stm-independent, and a make
// that does not move a POV's own king can be consumed incrementally: one
// add or subtract per dirty piece.
//
// THE COST THIS REMOVES (measured in the previous generation): an always-rebuild
// design re-adds 2 x up-to-32 feature rows x L1 vector ops at every
// evaluation, where the incremental path does 2-4 dirty pieces x L1 vector
// ops — a 16-32x reduction on the update path. A king move still pays the
// full refresh, but LAZILY (only the moved king's POV, only at the next
// evaluation), and only when the move crosses a region/mirror boundary — a king
// step inside the same frame changes no row index and stays incremental. A node
// that makes several moves before evaluating still rebuilds once, not once per
// move.
//
// THE FRAME CACHE (refresh by difference)
// ----------------------------------------------------------------------------
// A refresh is still needed when a king changes its frame (region or mirror),
// and a full rebuild adds 20-30 feature rows. But a king moves among a handful
// of frames over a search, and the piece set of two visits to the same frame
// differs by only a few pieces. Each accumulator therefore keeps, per POV and
// per frame, the accumulator it last built for that frame together with the
// piece bitboards it was built from. A refresh of a known frame applies only
// the rows of the pieces that appeared or vanished since, then stores the result
// back into the cache. Wrapping i16 addition is exact and order-free, so the
// result is bit-identical to a rebuild from the bias (NnueAccumulatorV5Tests
// compares both paths over random walks).
//
// PER-PLY STATE — WHY THERE IS NO PUSH/POP COPY
// ----------------------------------------------------------------------------
// The state lives in one accumulator pair per search ply (`_state[ply]`), not
// in "one live pair plus a saved copy". A make writes `_state[ply + 1]`
// directly from `_state[ply]`; an unmake is `ply--`. That removes the 2 KB
// copy on every push and on every pop, and it lets the make fuse the copy and
// the row updates into a single load-modify-store pass:
//
//     child = parent + sum(added rows) - sum(subtracted rows)
//
// i16 wrapping arithmetic is associative, so the fused result is
// bit-identical to copy-then-apply. The three shapes a make can produce are
// compile-time constants of the move type — quiet (1 add / 1 subtract),
// capture or promotion (1 add / 2 subtract), castling (2 add / 2 subtract) —
// and each has its own unrolled loop. A shape that is not one of those takes
// the generic loop.
//
// THE GATE: the identity that protects this class is INCREMENTAL == COLD-START
// — after an arbitrary random walk, the incrementally updated accumulator must
// equal a from-scratch one, bit for bit. NnueAccumulatorV5Tests pins that,
// including walks that cross king moves (region changes), captures,
// promotions, castling, en passant and null moves, at every legal L1 width.
// ============================================================================

/// <summary>Scheme-2 (the v5 net format) per-POV i16 accumulator pair with INCREMENTAL
/// updates, lazy own-king refresh and per-ply state instead of a saved-copy stack.</summary>
public sealed class NnueAccumulatorV5
{
    private const int StackCapacity = 2048; // matches the board history depth

    private readonly NnueNetV5 _net;

    /// <summary>One state per ply: [pov 0's L1 lanes | pov 1's L1 lanes]. The
    /// current ply is <see cref="_ply"/>; a make writes the next slot and an
    /// unmake steps back, so no state is ever copied on push/pop.</summary>
    private readonly short[][] _state = new short[StackCapacity][];

    /// <summary>Per-ply stale flags (flat, index ply * 2 + pov): a POV whose feature frame changed is rebuilt
    /// at the next read; until then its lanes hold the parent's (or an older
    /// branch's) values and must not be consumed.</summary>
    private readonly bool[] _stateStale = new bool[StackCapacity * 2];

    /// <summary>Per-ply feature frame (region + mirror) of each POV (flat, index ply * 2 + pov). A king move
    /// that stays inside the same frame does not change any row index, so it can
    /// be applied incrementally instead of forcing a rebuild.</summary>
    private readonly byte[] _stateFrame = new byte[StackCapacity * 2];

    /// <summary>Current search ply (0 = setup position).</summary>
    private int _ply;

    /// <summary>The frame cache of the file header: one lazily allocated entry per
    /// (POV, frame), indexed by <c>pov * FrameSlots + frame</c>. The frame value is
    /// <c>region &lt;&lt; 3 | mirror</c>, so a slot count of <c>regions * 8</c>
    /// covers every reachable value.</summary>
    private readonly FrameCacheEntry?[] _frameCache;

    /// <summary>How many refreshes were served from a cache entry by difference instead of
    /// a full build (test visibility: proves the cached path is exercised).</summary>
    internal int DifferenceRefreshes { get; private set; }

    /// <summary>Number of frame values per POV in <see cref="_frameCache"/>.</summary>
    private readonly int _frameSlots;

    /// <summary>The accumulator a POV last built for one frame, and the piece
    /// bitboards (white pawn..king, then black pawn..king) it was built from.</summary>
    private sealed class FrameCacheEntry
    {
        public readonly short[] Acc;
        public readonly ulong[] Boards = new ulong[12];

        public FrameCacheEntry(int l1) => Acc = new short[l1];
    }

    /// <summary>The net this accumulator was built over — exposed so the
    /// incremental==cold-start gate can construct an independent reference
    /// accumulator over the SAME weights instead of comparing against itself.</summary>
    public NnueNetV5 Net { get; }

    public NnueAccumulatorV5(NnueNetV5 net)
    {
        _net = net;
        Net = net;
        _frameSlots = net.Features.RegionCount * 8;
        _frameCache = new FrameCacheEntry?[2 * _frameSlots];
        for (int i = 0; i < StackCapacity; i++)
        {
            _state[i] = new short[net.L1 * 2];
        }
    }

    /// <summary>Full setup (FEN load / search start): rebuild both POVs at ply 0.
    /// Deeper plies are left untouched — they are invalid until a make writes
    /// them again, and every make writes its child slot completely.</summary>
    public void SetPosition(Position pos)
    {
        _ply = 0;
        RefreshPov(pos, 0, NnueFeatureSet2.WhitePov);
        RefreshPov(pos, 0, NnueFeatureSet2.BlackPov);
        _stateStale[(0 << 1) | 0] = false;
        _stateStale[(0 << 1) | 1] = false;
    }

    /// <summary>Consumes the board's make: writes the next ply's state from the
    /// current one and applies the board's dirty-piece record incrementally.
    /// Call AFTER the board's MakeMove (the dirty list and the post-make king
    /// squares are then valid — the same discipline the classic scheme uses,
    /// for the same reason: a non-king update must be indexed with the king
    /// square it will be CONSUMED under).</summary>
    public void MakeMove(Position pos)
    {
        int child = _ply + 1;
        if (child >= StackCapacity)
            throw new InvalidOperationException(
                $"NNUE accumulator ply OVERFLOW at {child} (capacity {StackCapacity}): " +
                "the search made a move without a matching unmake.");

        _ply = child;
        ApplyDirty(pos, child);
    }

    /// <summary>Null move: no piece changes and no POV's own king moves, so the
    /// child state is an exact copy of the parent's values and stale flags —
    /// only the ply advances.</summary>
    public void MakeNullMove()
    {
        int child = _ply + 1;
        if (child >= StackCapacity)
            throw new InvalidOperationException(
                $"NNUE accumulator ply OVERFLOW at {child} (capacity {StackCapacity}): " +
                "the search made a null move without a matching unmake.");

        Array.Copy(_state[_ply], _state[child], _state[child].Length);
        _stateStale[(child << 1) | 0] = _stateStale[(_ply << 1) | 0];
        _stateStale[(child << 1) | 1] = _stateStale[(_ply << 1) | 1];
        _stateFrame[(child << 1) | 0] = _stateFrame[(_ply << 1) | 0];
        _stateFrame[(child << 1) | 1] = _stateFrame[(_ply << 1) | 1];
        _ply = child;
    }

    /// <summary>Steps back one ply (call BEFORE board unmake). The parent state
    /// was never overwritten, so no restore copy is needed.</summary>
    public void UnmakeMove()
    {
        if (_ply <= 0)
            throw new InvalidOperationException(
                $"NNUE accumulator ply UNDERFLOW (depth {_ply}): the search called " +
                "UnmakeMove more often than MakeMove.");
        _ply--;
    }

    /// <summary>Alias for the null-move pop.</summary>
    public void UnmakeNullMove() => UnmakeMove();

    /// <summary>The POV's accumulator at the current ply, refreshed lazily when
    /// its own king has moved since it was last built.</summary>
    public ReadOnlySpan<short> GetAccumulator(Position pos, int pov)
    {
        if (_stateStale[(_ply << 1) | pov])
            RefreshPov(pos, _ply, pov);
        int l1 = _net.L1;
        return new ReadOnlySpan<short>(_state[_ply], pov * l1, l1);
    }

    /// <summary>Whether the POV needs a rebuild at the current ply (test visibility).</summary>
    public bool IsStale(int pov) => _stateStale[(_ply << 1) | pov];

    /// <summary>Stack depth (test visibility).</summary>
    public int StackPly => _ply;

    /// <summary>Forces a rebuild of one POV at the current ply (the
    /// incremental==full-refresh identity's reference path — the tests use it
    /// as the oracle).</summary>
    public void ForceRefresh(Position pos, int pov) => RefreshPov(pos, _ply, pov);

    // ---- internals ------------------------------------------------------------

    /// <summary>Rebuilds one POV at <paramref name="ply"/>. A frame seen before is
    /// refreshed by difference from its cache entry (see the file header); a first
    /// visit takes the fused full build and seeds the entry.</summary>
    private void RefreshPov(Position pos, int ply, int pov)
    {
        // The runtime region counter: a refresh of one POV happens exactly when
        // that POV's own king reselects its region/mirror frame (or on cold
        // start), so this is the one place that measures the REAL-GAME
        // king-region distribution. Opt-in: when disabled (every normal search
        // and every perf measurement) this is one predictable branch.
        NnueRegionCounters.Record(_net.Features.Region(pos, pov));

        int frame = _net.Features.Frame(pos, pov);
        int slot = pov * _frameSlots + frame;
        FrameCacheEntry? entry = _frameCache[slot];
        if (entry is null)
        {
            entry = new FrameCacheEntry(_net.L1);
            _frameCache[slot] = entry;
            FullBuild(pos, entry.Acc, 0, pov);
        }
        else
        {
            DifferenceRefreshes++;
            UpdateEntryByDifference(pos, pov, entry);
        }
        StoreBoards(pos, entry);

        // The caller's accumulator lanes get a copy of the entry.
        int l1 = _net.L1;
        entry.Acc.AsSpan().CopyTo(new Span<short>(_state[ply], pov * l1, l1));

        _stateStale[(ply << 1) | pov] = false;
        _stateFrame[(ply << 1) | pov] = (byte)frame;
    }

    /// <summary>Fused full build of one POV into <paramref name="dest"/> (bias plus every
    /// active feature row): one pass over the L1 lanes. Each vector chunk starts from the
    /// bias and adds every active feature row's chunk in a register, then stores once —
    /// instead of one full load-modify-store pass per active row. Wrapping i16 addition is
    /// exact and order-free, so the result is bit-identical to the row-at-a-time form.</summary>
    private void FullBuild(Position pos, short[] dest, int destOffset, int pov)
    {
        Span<int> features = stackalloc int[32]; // at most 32 pieces
        int count = _net.Features.GetActiveFeatures(pos, pov, features);

        int l1 = _net.L1;
        Span<short> acc = new Span<short>(dest, destOffset, l1);
        ReadOnlySpan<short> bias = _net.FeatureBiases;
        ReadOnlySpan<short> weights = _net.FeatureWeights;

        ref short a = ref MemoryMarshal.GetReference(acc);
        ref short b = ref MemoryMarshal.GetReference(bias);
        ref short w = ref MemoryMarshal.GetReference(weights);
        NnueVectorOps.Refresh(ref a, ref b, ref w, features, count, l1);
    }

    /// <summary>Brings a cache entry (built for the same POV and frame) up to the
    /// position by applying the rows of the pieces that appeared and vanished since
    /// the entry's piece bitboards were taken.</summary>
    private void UpdateEntryByDifference(Position pos, int pov, FrameCacheEntry entry)
    {
        // At most 32 pieces stand on the board, so at most 32 rows are added and 32
        // subtracted.
        Unsafe.SkipInit(out Int32Buffer addStore);
        Unsafe.SkipInit(out Int32Buffer subStore);
        Span<int> adds = addStore;
        Span<int> subs = subStore;
        int nAdd = 0, nSub = 0;

        NnueFeatureSet2 features = _net.Features;
        int baseIndex = features.Region(pos, pov) * NnueFeatureSet2.SlotsPerRegion;
        int mirror = NnueFeatureSet2.Mirror(pos, pov);
        for (int color = 0; color < 2; color++)
        {
            // Piece enum layout: WP..WK = 1..6 (white), BP..BK = 7..12 (black).
            Piece first = color == 0 ? Piece.WP : Piece.BP;
            for (int type = 0; type < 6; type++)
            {
                ulong now = pos.Pieces[color][type];
                ulong before = entry.Boards[color * 6 + type];
                if (now == before) continue;
                Piece piece = first + type;

                ulong appeared = now & ~before;
                while (appeared != 0)
                {
                    int square = Bitboard.LsbIndex(appeared);
                    appeared = Bitboard.ClearLsb(appeared);
                    adds[nAdd++] = baseIndex + (NnueFeatureSet2.MakeSlot(pos, pov, square, piece) ^ mirror);
                }
                ulong vanished = before & ~now;
                while (vanished != 0)
                {
                    int square = Bitboard.LsbIndex(vanished);
                    vanished = Bitboard.ClearLsb(vanished);
                    subs[nSub++] = baseIndex + (NnueFeatureSet2.MakeSlot(pos, pov, square, piece) ^ mirror);
                }
            }
        }

        if (nAdd == 0 && nSub == 0) return;
        ReadOnlySpan<short> weights = _net.FeatureWeights;
        ref short acc = ref MemoryMarshal.GetArrayDataReference(entry.Acc);
        ref short w = ref MemoryMarshal.GetReference(weights);
        // Parent and child are the same lanes: every chunk is loaded before it is stored.
        NnueVectorOps.FusedGeneric(ref acc, ref acc, ref w, adds[..nAdd], subs[..nSub], _net.L1);
    }

    /// <summary>Records the piece bitboards a cache entry now corresponds to.</summary>
    private static void StoreBoards(Position pos, FrameCacheEntry entry)
    {
        for (int color = 0; color < 2; color++)
            for (int type = 0; type < 6; type++)
                entry.Boards[color * 6 + type] = pos.Pieces[color][type];
    }

    /// <summary>Consumes the board's dirty-piece record into the child ply.
    /// A change of the POV's feature frame (region + mirror) marks it stale:
    /// every row index of that POV is selected by the frame, so no incremental
    /// update can survive a frame change. A king move that stays inside the
    /// frame changes no index and is applied as an ordinary add/subtract, and
    /// every other dirty piece (including the OPPONENT's king) is likewise one
    /// row add/subtract.</summary>
    private void ApplyDirty(Position pos, int childPly)
    {
        int l1 = _net.L1;
        Unsafe.SkipInit(out Int4 add0Store);
        Unsafe.SkipInit(out Int4 sub0Store);
        Unsafe.SkipInit(out Int4 add1Store);
        Unsafe.SkipInit(out Int4 sub1Store);
        Span<int> add0 = add0Store;
        Span<int> sub0 = sub0Store;
        Span<int> add1 = add1Store;
        Span<int> sub1 = sub1Store;
        int nAdd0 = 0, nSub0 = 0, nAdd1 = 0, nSub1 = 0;
        int parentPly = childPly - 1;

        // The frame is the region plus the mirror bit. It selects every row
        // index of a POV, so an unchanged frame survives ANY piece move —
        // including a king move inside the same region/mirror. Only a frame
        // change (or an already-stale parent) forces a rebuild.
        int frame0 = _net.Features.Frame(pos, NnueFeatureSet2.WhitePov);
        int frame1 = _net.Features.Frame(pos, NnueFeatureSet2.BlackPov);
        bool stale0 = _stateStale[(parentPly << 1) | 0] || frame0 != _stateFrame[(parentPly << 1) | 0];
        bool stale1 = _stateStale[(parentPly << 1) | 1] || frame1 != _stateFrame[(parentPly << 1) | 1];

        // The frame already holds the region (high bits) and the mirror bit (low bit) of
        // each POV, so the row index of a dirty piece needs no further look-up of the king:
        // index = region * 768 + (slot ^ mirror), the same value MakeIndex computes.
        int base0 = (frame0 >> 3) * NnueFeatureSet2.SlotsPerRegion;
        int base1 = (frame1 >> 3) * NnueFeatureSet2.SlotsPerRegion;
        int mirror0 = (frame0 & 1) != 0 ? 7 : 0;
        int mirror1 = (frame1 & 1) != 0 ? 7 : 0;

        foreach (DirtyPiece d in pos.DirtyPieces)
        {
            if (!stale0)
            {
                int index = base0 + (NnueFeatureSet2.MakeSlot(pos, NnueFeatureSet2.WhitePov, d.Square, d.Piece) ^ mirror0);
                if (d.Added) add0[nAdd0++] = index;
                else sub0[nSub0++] = index;
            }

            if (!stale1)
            {
                int index = base1 + (NnueFeatureSet2.MakeSlot(pos, NnueFeatureSet2.BlackPov, d.Square, d.Piece) ^ mirror1);
                if (d.Added) add1[nAdd1++] = index;
                else sub1[nSub1++] = index;
            }
        }

        _stateStale[(childPly << 1) | 0] = stale0;
        _stateStale[(childPly << 1) | 1] = stale1;
        _stateFrame[(childPly << 1) | 0] = (byte)frame0;
        _stateFrame[(childPly << 1) | 1] = (byte)frame1;

        if (!stale0)
            FusedApply(_state[childPly - 1], _state[childPly], 0, l1,
                add0[..nAdd0], sub0[..nSub0]);
        if (!stale1)
            FusedApply(_state[childPly - 1], _state[childPly], l1, l1,
                add1[..nAdd1], sub1[..nSub1]);
    }

    /// <summary>Fused copy + row updates for one POV. The row counts are the
    /// move shape (1/1 quiet, 1/2 capture or promotion, 2/2 castling); the three
    /// common shapes have unrolled loops because a runtime loop over a row list
    /// is not unrolled by the JIT and the unrolling is part of the gain. Any
    /// other shape (or a null move with no rows) takes the generic/copy path.
    /// <para>Wrapping i16 arithmetic is associative, so every path is
    /// bit-identical to copying the parent and applying the rows one at a
    /// time.</para></summary>
    private void FusedApply(short[] parent, short[] child, int povOffset, int l1,
        ReadOnlySpan<int> adds, ReadOnlySpan<int> subs)
    {
        ReadOnlySpan<short> weights = _net.FeatureWeights;
        ref short p = ref MemoryMarshal.GetArrayDataReference(parent);
        ref short c = ref MemoryMarshal.GetArrayDataReference(child);
        ref short w = ref MemoryMarshal.GetReference(weights);
        p = ref Unsafe.Add(ref p, povOffset);
        c = ref Unsafe.Add(ref c, povOffset);

        if (adds.Length == 1 && subs.Length == 1)
            NnueVectorOps.Fused1Add1Sub(ref p, ref c, ref w, adds[0] * l1, subs[0] * l1, l1);
        else if (adds.Length == 1 && subs.Length == 2)
            NnueVectorOps.Fused1Add2Sub(ref p, ref c, ref w,
                adds[0] * l1, subs[0] * l1, subs[1] * l1, l1);
        else if (adds.Length == 2 && subs.Length == 2)
            NnueVectorOps.Fused2Add2Sub(ref p, ref c, ref w,
                adds[0] * l1, adds[1] * l1, subs[0] * l1, subs[1] * l1, l1);
        else
            NnueVectorOps.FusedGeneric(ref p, ref c, ref w, adds, subs, l1);
    }
}

