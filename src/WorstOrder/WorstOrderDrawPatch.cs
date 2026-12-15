using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver.WorstOrder;

/// <summary>
/// 抽牌时的"粗筛"选择（模仿 GoodLuck）：把 CardPileCmd.DrawInternal 的 async MoveNext 里的
/// Enumerable.FirstOrDefault 换成 <see cref="WorstOrderDrawSelector.SelectCard"/>。
/// 初始手牌 / 刚洗牌后的抽牌：抽牌堆没有求解器排好的顺序（且初始洗牌时敌人还没进场、拿不到意图），
/// 所以在抽牌这一刻按 GoodLuck 的意图→牌型规则选牌；如果抽牌堆已被求解器排成最坏顺序，则正常抽顶。
/// </summary>
internal static class WorstOrderDrawPatch
{
    // 方法组转换会缓存"构造好的泛型方法" Enumerable.FirstOrDefault<CardModel>，供 transpiler 精确匹配。
    private static readonly Func<IEnumerable<CardModel>, CardModel?> FirstCard = Enumerable.FirstOrDefault;

    public static MethodInfo? FindTarget()
    {
        MethodInfo? draw = AccessTools.Method(
            typeof(CardPileCmd),
            "DrawInternal",
            [typeof(PlayerChoiceContext), typeof(decimal), typeof(Player), typeof(bool)]);
        return draw == null ? null : AccessTools.AsyncMoveNext(draw);
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo first = FirstCard.Method;
        MethodInfo select = AccessTools.Method(
                                 typeof(WorstOrderDrawSelector), nameof(WorstOrderDrawSelector.SelectCard))
                             ?? throw new MissingMethodException(nameof(WorstOrderDrawSelector.SelectCard));
        int matches = 0;
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.Calls(first))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = select;
                matches++;
            }
            yield return instruction;
        }
        if (matches != 1)
            throw new InvalidOperationException($"WorstOrder: expected one draw selection, found {matches}.");
    }
}

internal static class WorstOrderDrawSelector
{
    public static CardModel? SelectCard(IEnumerable<CardModel> cards)
    {
        CardModel? first = null;
        foreach (CardModel card in cards)
        {
            first = card;
            break;
        }
        if (first == null)
            return null;

        try
        {
            Player? owner = first.Owner;
            ICombatState? state = owner?.Creature?.CombatState;
            if (state == null)
                return first;

            // 求解器已经把当前抽牌堆排成最坏顺序 → 正常抽顶（保持求解器的排列生效）
            if (WorstOrderRuntime.IsDrawPileSolverOrdered(state, owner))
                return first;

            // 否则：粗筛规则（攻击回合→Attack/Status/Curse/Event；非攻击回合→真正给格挡的防御牌；Power 垫底）。
            // 当前回合意图不明/分歧时，用群怪修正 + 往后看 1~2 回合的判定结果。
            bool? shared = WorstOrderShufflePatch.GetSharedAttackWithLookahead(state);
            CardModel? preferred = null;
            CardModel? ordinary = null;
            foreach (CardModel card in cards)
            {
                if (card.Type == CardType.Power)
                    continue;
                bool good = shared.HasValue && WorstOrderShufflePatch.IsPreferredCard(card, shared.Value);
                if (good) preferred ??= card;
                else ordinary ??= card;
            }
            return preferred ?? ordinary ?? first;
        }
        catch
        {
            return first;
        }
    }
}
