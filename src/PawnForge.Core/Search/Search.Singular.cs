// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · singular extension of the table move
// ═══════════════════════════════════════════════════════════════════════════════

using System;
using PawnForge.Core.Board;
using PawnForge.Core.TranspositionTable;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// Decides how many plies the table move is extended by. A verification search of the node
    /// without the table move, below a window lowered from the stored score, shows whether the
    /// move is clearly the only good one; with double extensions a wider margin earns a second
    /// or third ply. (The mechanism is inert in this engine: the verification takes a table
    /// cutoff on the very entry that triggered it, see the feature list.)
    /// </summary>
    /// <param name="probe">The table entry of the position (meaningful when <paramref name="hadProbe"/>).</param>
    /// <param name="ttMove">The table move to be verified.</param>
    /// <param name="extensionsUsed">Extension plies accumulated along the path (threaded to the child).</param>
    /// <returns>The extension in plies (0 when the move is not singular or the gate is closed).</returns>
    private int SingularExtensionFor(Position pos, int depth, int ply, bool isRoot, bool isPvNode, bool cutNode, Move excludedMove,
        bool hadProbe, in TTEntry probe, Move ttMove, int extensionsUsed)
    {
        // Singular Extensions (SE). Gate floor and beta slope are Track 2
        // SPSA levers (defaults = legacy literals).
        //
        // SELECTIVE ENTRY POLICY (`UseSelectiveSingular`,
        // default OFF): pay the exclusion search only where it can matter — depth ≥
        // SelectiveSingularMinDepth (10), a TT entry of at least `depth - 1` (stricter than
        // the legacy `depth - 3`), PV/cut nodes only (`isPvNode || cutNode`, the design reference's
        // `!allNode`), the same bounded non-mate score demand, and a SINGLE output tier (+1,
        // never the double/triple margins). The per-path extension counter is untouched.
        // DEFAULT OFF: the legacy gate and the double/triple tiers run exactly as before.
        int singularGateDepth = UseSelectiveSingular ? SelectiveSingularMinDepth : SingularMinDepth;
        bool singularTtQuality = !UseSelectiveSingular
            || ((isPvNode || cutNode) && probe.Depth >= depth - 1);
        int singularExtension = 0;
        if (UseSingularExtensions && !isRoot && depth >= singularGateDepth && hadProbe && !ttMove.IsNone && excludedMove.IsNone && 
            (probe.Flag == NodeType.Exact || probe.Flag == NodeType.LowerBound) && 
            Math.Abs(probe.Value) < 30000
            && singularTtQuality
            && (UseSelectiveSingular || probe.Depth >= depth - 3)) 
        {
             int singularBeta = probe.Value - (SingularBetaSlope * depth); 
             Move dummy = default;
             int score = Negamax(pos, depth / 2, singularBeta - 1, singularBeta, ref dummy, ply, cutNode: cutNode, excludedMove: ttMove, pathExtensions: extensionsUsed);
             // Extend by 1 when singular, or by 2/3 when singular by a growing margin (double /
             // triple extension). Gated by UseSingularDoubleExtensions. The selective policy
             // deliberately keeps only the single (+1) tier.
             singularExtension = UseSelectiveSingular
                 ? (score < singularBeta ? 1 : 0)
                 : ComputeSingularExtension(
                     score, singularBeta, UseSingularDoubleExtensions,
                     SingularDoubleMargin, SingularTripleMargin);
        }

        return singularExtension;
    }
}
