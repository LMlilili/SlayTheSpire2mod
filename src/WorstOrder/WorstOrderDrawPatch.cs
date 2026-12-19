using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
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
            CardModel? lethal = null;   // 抽到后能让玩家凑出"斩杀进攻意图敌人"的牌：尽量留到最后
            foreach (CardModel card in cards)
            {
                if (card.Type == CardType.Power)
                    continue;
                if (EnablesLethalOnAttacker(state, owner, card))
                {
                    lethal ??= card;
                    continue;
                }
                bool good = shared.HasValue && WorstOrderShufflePatch.IsPreferredCard(card, shared.Value);
                if (good) preferred ??= card;
                else ordinary ??= card;
            }
            return preferred ?? ordinary ?? lethal ?? first;
        }
        catch
        {
            return first;
        }
    }

    /// <summary>
    /// 抽到这张牌后，玩家（当前手牌 + 这张牌，按当前能量粗略筛选）是否就能直接斩杀某个
    /// "意图攻击"的敌人。是的话粗筛尽量不抽它：让玩家凑不出斩杀、打不掉攻击者 → 战损更大。
    /// 群怪场景（例如一个怪非进攻意图、一个怪进攻意图）下，避免把能斩杀进攻者的伤害牌喂给玩家。
    /// </summary>
    private static bool EnablesLethalOnAttacker(ICombatState state, Player? owner, CardModel candidate)
    {
        try
        {
            if (candidate.Type != CardType.Attack)
                return false;
            PlayerCombatState? pcs = owner?.PlayerCombatState;
            if (pcs == null)
                return false;
            int energy = Math.Max(0, pcs.Energy);
            if (candidate.EnergyCost.Canonical > energy)
                return false;
            int total = DamageOf(candidate);
            if (total <= 0)
                return false;
            foreach (CardModel card in pcs.Hand.Cards)
            {
                if (card.Type != CardType.Attack)
                    continue;
                if (card.EnergyCost.Canonical > energy)
                    continue;
                total += DamageOf(card);
            }
            foreach (Creature enemy in state.Enemies)
            {
                if (!enemy.IsAlive)
                    continue;
                MonsterModel? monster = enemy.Monster;
                if (monster == null || !monster.IntendsToAttack)
                    continue;
                int effectiveHp = enemy.CurrentHp + Math.Max(0, enemy.Block);
                if (effectiveHp > 0 && total >= effectiveHp)
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static int DamageOf(CardModel card)
    {
        try
        {
            int hits = 1;
            try
            {
                hits = Math.Max(1, card.DynamicVars.HitCount.IntValue);
            }
            catch
            {
                // 没有 HitCount 变量 → 按单段伤害算
            }
            return Math.Max(0, card.DynamicVars.Damage.IntValue) * hits;
        }
        catch
        {
            return 0;
        }
    }
}
