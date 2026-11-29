// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · pure decision rules of the main search's pruning stack
// ═══════════════════════════════════════════════════════════════════════════════

namespace PawnForge.Core.Search;

/// <summary>What reverse futility pruning decides for one node.</summary>
internal enum RfpAction
{
    /// <summary>The node is not pruned; the search goes on.</summary>
    Continue,

    /// <summary>The node fails high at once with <see cref="RfpVerdict.Score"/>.</summary>
    Cutoff,

    /// <summary>
    /// The margin is cleared but the node is too deep to trust the static evaluation alone: a
    /// null-window quiescence search around beta confirms it, and only a result at or above
    /// beta prunes the node.
    /// </summary>
    Verify,
}

/// <summary>The verdict of <see cref="PruningRules.Rfp"/>: an action and, for a cutoff, its score.</summary>
internal readonly record struct RfpVerdict(RfpAction Action, int Score = 0);

/// <summary>
/// Decision rules of the main search's pruning stack, as pure functions of the node's state
/// and the tunable parameters. They read nothing from the searcher and change nothing, so
/// every rule can be tested on its own, and the node function in
/// <see cref="Search.Negamax"/> only orchestrates them: a rule returns a verdict, and acting
/// on it (returning a score, searching a verification) stays with the caller.
/// Constants that no tuning run has ever moved live here as named constants with their
/// meaning; the ones worth tuning are properties of <see cref="Search"/> and hidden levers.
/// </summary>
internal static class PruningRules
{
    /// <summary>Fixed part of the reverse-futility margin, in centipawns.</summary>
    public const int RfpBase = 11;

    /// <summary>
    /// Margin credit when the opponent's last move made its own static evaluation worse (the
    /// sum of the two evaluations, seen from the side to move, is positive): a position the
    /// opponent has just damaged is likelier to hold.
    /// </summary>
    public const int RfpWorseningBonus = 12;

    /// <summary>
    /// Extra plies of direct reverse-futility pruning when the side to move is improving: a
    /// rising evaluation is trusted one search level further.
    /// </summary>
    public const int RfpImprovingDepthBonus = 2;

    /// <summary>
    /// Share, in percent, of the overshoot <c>eval - beta</c> that a direct reverse-futility
    /// cutoff returns above beta. Returning only part of it keeps a fail-high from handing the
    /// parent an inflated score.
    /// </summary>
    public const int RfpReturnPercent = 38;

    /// <summary>
    /// A table entry this many plies shallower than the search no longer counts as guidance
    /// for move ordering: the node is reduced as if it had no table move.
    /// </summary>
    public const int IirShallowEntryPlies = 4;

    /// <summary>
    /// Decides reverse futility pruning: a node whose static evaluation clears beta by a
    /// depth-scaled margin is expected to fail high.
    /// <para>
    /// The margin is <c>RfpBase + scale * depth</c>, lowered by <paramref name="improvingBonus"/>
    /// when the side to move is improving and by <see cref="RfpWorseningBonus"/> when the
    /// opponent's last move worsened its own evaluation. Up to <paramref name="maxDepth"/> plies
    /// (two more when improving) a cleared margin prunes directly and returns a share of the
    /// overshoot above beta; for <paramref name="verifyBand"/> further plies it asks for a
    /// quiescence verification. The caller must exclude PV nodes, the root, nodes in check and
    /// singular-verification nodes.
    /// </para>
    /// </summary>
    public static RfpVerdict Rfp(
        int eval, int beta, int depth, bool improving, bool opponentWorsening,
        int maxDepth, int scale, int improvingBonus, int verifyBand)
    {
        int margin = RfpBase + scale * depth;
        if (improving) margin -= improvingBonus;
        if (opponentWorsening) margin -= RfpWorseningBonus;
        if (eval - margin < beta) return new RfpVerdict(RfpAction.Continue);

        int directDepth = maxDepth + (improving ? RfpImprovingDepthBonus : 0);
        if (depth <= directDepth)
        {
            return new RfpVerdict(RfpAction.Cutoff, beta + (eval - beta) * RfpReturnPercent / 100);
        }
        return depth <= directDepth + verifyBand
            ? new RfpVerdict(RfpAction.Verify)
            : new RfpVerdict(RfpAction.Continue);
    }

    /// <summary>
    /// Decides internal iterative reduction: whether a node is searched one ply shallower
    /// because it has no good move to try first.
    /// <para>
    /// <paramref name="expectsFullSearch"/> is true for PV nodes, the root and predicted cut
    /// nodes, the nodes whose cost depends on finding the best move early. Such a node is
    /// reduced when the table holds no move for it, or (with <paramref name="useMicroRiders"/>)
    /// when the table entry is more than <see cref="IirShallowEntryPlies"/> plies shallower than
    /// this search (<paramref name="ttDepth"/>; null when there is no entry). A reduced node
    /// leaves a move behind in the table for the full-depth visit. The caller must exclude nodes
    /// in check and singular-verification nodes.
    /// </para>
    /// </summary>
    public static bool IirApplies(
        bool enabled, int minDepth, int depth, bool expectsFullSearch,
        bool hasTtMove, int? ttDepth, bool useMicroRiders)
    {
        if (!enabled || depth < minDepth || !expectsFullSearch) return false;
        bool shallowEntry = useMicroRiders && ttDepth is int entryDepth && entryDepth < depth - IirShallowEntryPlies;
        return !hasTtMove || shallowEntry;
    }
}
