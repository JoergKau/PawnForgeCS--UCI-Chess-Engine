// ═══════════════════════════════════════════════════════════════════════════════
// SEARCH · the state the move-loop rules read: one record per node, one per move
// ═══════════════════════════════════════════════════════════════════════════════

using PawnForge.Core.Board;

namespace PawnForge.Core.Search;

public partial class Search
{
    /// <summary>
    /// What stays fixed for the whole move loop of one node (everything the per-move rules read
    /// about the node itself). Built once per node, before the loop. The values that change inside
    /// the loop (alpha, the depth after an alpha-raise reduction, the move counters) are passed
    /// separately.
    /// </summary>
    private readonly struct NodeContext
    {
        public readonly int Ply, StaticEval, EvalComplexity, Beta;
        public readonly bool IsRoot, IsPvNode, InCheck, CutNode, TtPv, Improving, LmrV2Handled;
        public readonly Move PrevMove, CounterMove;
        public readonly short[]? ContHist, ContHist2, ContHist4, ContHist6;

        public NodeContext(int ply, int staticEval, int evalComplexity, int beta, bool isRoot, bool isPvNode,
            bool inCheck, bool cutNode, bool ttPv, bool improving, bool lmrV2Handled, Move prevMove, Move counterMove,
            short[]? contHist, short[]? contHist2, short[]? contHist4, short[]? contHist6)
        {
            Ply = ply; StaticEval = staticEval; EvalComplexity = evalComplexity; Beta = beta;
            IsRoot = isRoot; IsPvNode = isPvNode; InCheck = inCheck; CutNode = cutNode; TtPv = ttPv;
            Improving = improving; LmrV2Handled = lmrV2Handled; PrevMove = prevMove; CounterMove = counterMove;
            ContHist = contHist; ContHist2 = contHist2; ContHist4 = contHist4; ContHist6 = contHist6;
        }
    }

    /// <summary>What the rules read about the move being tried, once it is made.</summary>
    private readonly struct MoveInfo
    {
        public readonly Move Move;
        public readonly bool IsCapture, IsPromotion, GivesCheck, CaptureLosesSee;
        public readonly Piece MovingPiece;
        public readonly int HistoryScore;

        public MoveInfo(Move move, bool isCapture, bool isPromotion, bool givesCheck, bool captureLosesSee,
            Piece movingPiece, int historyScore)
        {
            Move = move; IsCapture = isCapture; IsPromotion = isPromotion; GivesCheck = givesCheck;
            CaptureLosesSee = captureLosesSee; MovingPiece = movingPiece; HistoryScore = historyScore;
        }
    }
}
