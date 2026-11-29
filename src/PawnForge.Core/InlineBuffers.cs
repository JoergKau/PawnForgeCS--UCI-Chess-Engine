using System.Runtime.CompilerServices;

namespace PawnForge.Core;

// ═══════════════════════════════════════════════════════════════════════════════
// Fixed-size scratch buffers that live in the caller's stack frame.
//
// WHY NOT stackalloc: the JIT cannot run a method that contains a stackalloc
// through its instrumented tier (tier-0 is "switched to full opts"), so such a method never
// receives profile data - no guarded devirtualisation of interface calls, no hot/cold block
// layout, no profile-driven inlining. The hottest methods of the engine (the node function,
// the quiescence search, the accumulator update, the SEE) all had one stackalloc, and all of
// them ran without profile data. An inline-array struct is an ordinary local: same storage,
// same Span view, no localloc, and the method is profiled like any other.
//
// Usage:  Int4 store = default;  Span<int> rows = store;
// ═══════════════════════════════════════════════════════════════════════════════

/// <summary>Four <see cref="int"/> cells.</summary>
[InlineArray(4)]
internal struct Int4
{
    private int _element0;
}

/// <summary>Thirty-two <see cref="int"/> cells (at most 32 pieces stand on a board).</summary>
[InlineArray(32)]
internal struct Int32Buffer
{
    private int _element0;
}
