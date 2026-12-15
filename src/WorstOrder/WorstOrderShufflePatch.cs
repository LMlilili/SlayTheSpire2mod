using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

namespace CombatSolver.WorstOrder;

/// <summary>
/// 洗牌后的"粗筛"排序（模仿 GoodLuck 的意图→牌型规则）：
/// 初始手牌 / 刚洗牌时的抽牌不再等求解器分析（那要 ~5 s），直接在洗牌结果上按粗略规则排好最坏顺序；
/// 之后 WorstOrderRuntime 在 Play 阶段用求解器对剩余抽牌堆做精细重排。
/// 由 Entry.Initialize 用 Harmony 直接挂 Postfix 到 Hook.ModifyShuffleOrder
/// （RitsuLib 的 patcher 注册方式对这类非 Target 注册没生效——日志里补丁数一直是 42）。
/// </summary>
internal static class WorstOrderShufflePatch
{
    [HarmonyPriority(Priority.Last)]
    public static void Postfix(ICombatState combatState, Player player, List<CardModel> cards)
    {
        try
        {
            if (cards == null || cards.Count == 0)
                return;
            OrderByGoodLuckRule(cards, combatState);
        }
        catch
        {
            // 粗筛只是 best-effort，失败不影响游戏
        }
    }

    /// <summary>
    /// 粗筛的排序规则（GoodLuck 的意图→牌型规则 + 群怪修正）：
    /// - 攻击回合(true)：优先 Attack / Status / Curse / Event 稀有度；
    /// - 非攻击回合(false)：优先"真正给格挡的防御牌"（GainsBlock），不再把所有 Skill 都当防御；
    /// - 无偏好(null)：仅把 Power 挪到最后；
    /// - Power 永远垫底。
    /// 优先牌放最上面（最先抽到），其余次之，Power 最后；组内保持原顺序。
    /// </summary>
    internal static void OrderByGoodLuckRule(List<CardModel> cards, ICombatState state)
    {
        bool? sharedAttack = GetSharedAttackWithLookahead(state);
        List<CardModel> preferred = [];
        List<CardModel> ordinary = [];
        List<CardModel> powers = [];

        foreach (CardModel card in cards)
        {
            if (card.Type == CardType.Power)
            {
                powers.Add(card);
                continue;
            }
            bool good = sharedAttack.HasValue && IsPreferredCard(card, sharedAttack.Value);
            if (good) preferred.Add(card);
            else ordinary.Add(card);
        }

        cards.Clear();
        cards.AddRange(preferred);
        cards.AddRange(ordinary);
        cards.AddRange(powers);
    }

    private static int _lookaheadLogCount;

    /// <summary>
    /// 回合性质判定（群怪修正）：
    /// - 全部存活敌人攻击 → 攻击回合(true)；
    /// - 全部不攻击 → 非攻击回合(false)；
    /// - 少数攻击（攻击者 &lt; 一半）→ 视为非攻击回合(false)：给玩家防御牌浪费回合；
    /// - 多数攻击（攻击者 &gt; 一半）→ 攻击回合(true)：给非防御牌让玩家挡不住；
    /// - 正好一半 / 意图分歧 / 未知 → 该回合为 null，看下一回合（最多往后 2 回合）。
    /// 后续回合沿意图状态机预判，不消耗游戏 RNG（随机分支按当前权重取最大的一条）。
    /// </summary>
    internal static bool? GetSharedAttackWithLookahead(ICombatState state)
    {
        bool? s0 = TurnAttackSignal(state, 0);
        bool? s1 = s0.HasValue ? null : TurnAttackSignal(state, 1);
        bool? s2 = (s0 ?? s1).HasValue ? null : TurnAttackSignal(state, 2);
        bool? result = s0 ?? s1 ?? s2;
        if (System.Threading.Volatile.Read(ref _lookaheadLogCount) < 12
            && System.Threading.Interlocked.Increment(ref _lookaheadLogCount) <= 12)
        {
            Entry.Logger?.Info(
                $"[WorstOrder] lookahead s0={Fmt(s0)} s1={Fmt(s1)} s2={Fmt(s2)} -> {Fmt(result)}");
        }
        return result;
    }

    private static string Fmt(bool? value) => value.HasValue ? (value.Value ? "true" : "false") : "null";

    /// <summary>某个回合（0=当前，1=下一回合，2=下下回合）的"攻击回合"判定，见 GetSharedAttackWithLookahead 注释。</summary>
    internal static bool? TurnAttackSignal(ICombatState state, int turnOffset)
    {
        try
        {
            int alive = 0;
            int attackers = 0;
            foreach (Creature enemy in state.Enemies)
            {
                if (!enemy.IsAlive)
                    continue;
                MonsterModel? monster = enemy.Monster;
                if (monster == null)
                    return null;
                MoveState? move = monster.NextMove;
                if (move == null)
                    return null;
                for (int step = 0; step < turnOffset && move != null; step++)
                {
                    move = ResolveNextMove(enemy, monster, move, 0);
                }
                if (move == null)
                    return null;
                bool? attack = MoveAttackStatus(move);
                if (attack == null)
                    return null;
                if (attack.Value)
                    attackers++;
                alive++;
            }
            if (alive == 0)
                return null;
            if (attackers == 0)
                return false;
            if (attackers == alive)
                return true;
            if (attackers * 2 < alive)
                return false;
            if (attackers * 2 > alive)
                return true;
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按"攻击回合 / 非攻击回合"判断这张牌是否应被优先抽到。</summary>
    internal static bool IsPreferredCard(CardModel card, bool attackTurn)
    {
        if (attackTurn)
            return card.Type == CardType.Attack || card.Type == CardType.Status
                   || card.Type == CardType.Curse || card.Rarity == CardRarity.Event;
        return card.GainsBlock;
    }

    private static bool? MoveAttackStatus(MoveState move)
    {
        var intents = move.Intents;
        if (intents == null || intents.Count == 0)
            return null;
        bool attack = intents.Any(intent =>
            intent.IntentType is IntentType.Attack or IntentType.DeathBlow);
        if (!attack && intents.Any(intent =>
                intent.IntentType is IntentType.Hidden or IntentType.Unknown))
            return null;
        return attack;
    }

    /// <summary>
    /// 从 state 解析出"下一个真正的 MoveState"：MoveState 走 FollowUp；ConditionalBranchState 走求值分支；
    /// RandomBranchState 取当前权重最大的分支（不调用会消耗 RNG 的 GetNextState）。
    /// </summary>
    private static MoveState? ResolveNextMove(
        Creature enemy, MonsterModel monster, MonsterState state, int depth)
    {
        if (depth > 8)
            return null;
        try
        {
            MonsterMoveStateMachine? machine = monster.MoveStateMachine;
            if (machine?.States == null)
                return null;
            string? nextId = state switch
            {
                MoveState move => move.GetNextState(enemy, monster.Rng),
                ConditionalBranchState conditional => conditional.GetNextState(enemy, monster.Rng),
                RandomBranchState random => PickRandomBranch(random, enemy),
                _ => null,
            };
            if (string.IsNullOrEmpty(nextId))
                return null;
            if (!machine.States.TryGetValue(nextId, out MonsterState? next))
                return null;
            if (next is MoveState nextMove)
                return nextMove;
            return ResolveNextMove(enemy, monster, next, depth + 1);
        }
        catch
        {
            return null;
        }
    }

    private static string? PickRandomBranch(RandomBranchState branch, Creature enemy)
    {
        try
        {
            float bestWeight = float.NegativeInfinity;
            string? bestId = null;
            foreach (var entry in branch.States)
            {
                float weight = RandomBranchState.GetStateWeight(entry, enemy);
                if (weight > bestWeight)
                {
                    bestWeight = weight;
                    bestId = entry.stateId;
                }
            }
            return bestId;
        }
        catch
        {
            return null;
        }
    }
}
