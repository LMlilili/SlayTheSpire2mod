using System.Diagnostics;
using System.Text;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver.WorstOrder;

internal sealed record WorstOrderOptions(
    int TopK = 8,
    int CheapBeamWidth = 24,
    long DeterministicNodes = 20_000,
    int Parallelism = 8,
    double ClimbSeconds = 5.0,
    int MaxSteps = 20,
    int SampleSwaps = 0,
    double VerifySeconds = 6.0,
    int MaxTopCardProbes = 0,
    double ProbeSeconds = 1.0,
    int BeamWidth = 4,
    int BeamDepth = 5,
    int BeamBranch = 12,
    double BeamSeconds = 2.5,
    bool IncludeHand = true,
    bool InsertMoves = true,
    int VerifyCandidates = 5);

internal sealed record WorstOrderResult(
    string[] BaseCards,
    string[] WorstCards,
    int[] WorstPerm,
    int BaselineLoss,
    bool BaselineDefeat,
    int WorstLoss,
    bool WorstDefeat,
    double BaselineScore,
    double WorstScore,
    int Steps,
    int Evaluations,
    double ElapsedSeconds,
    int DrawCount,
    bool Verified,
    bool IncludesHand,
    int HandCount,
    string Summary);

/// <summary>
/// 最坏抽牌顺序求解（探针逻辑的 mod 版）：
/// 以当前根为基准，枚举两两交换邻居，先 cheap(束宽较小) 粗筛，取前 K 名用正式配置精评，
/// 再爬山取"战损最大"的顺序；受墙钟预算约束（到点取消未完成的求解）。
/// </summary>
internal static class WorstOrderAnalyzer
{
    private readonly record struct Eval(int Loss, bool Defeat, double Score);

    public static WorstOrderResult Run(
        CombatRootSnapshot baseRoot,
        SolverDisplayNames names,
        BattleDamageSnapshot damage,
        SearchPolicySnapshot basePolicy,
        WorstOrderOptions options,
        CancellationToken cancellationToken = default,
        Action<WorstOrderResult>? onCheapComplete = null)
    {
        Stopwatch watch = Stopwatch.StartNew();
        CombatHotState state = baseRoot.HotRoot.RootState;
        int handCount = state.HandCount;
        (int sliceStart, int sliceCount) = SliceOf(baseRoot, options.IncludeHand);
        bool includesHand = sliceStart == 0 && handCount > 0;
        int[] identity = Enumerable.Range(0, sliceCount).ToArray();
        string[] baseCards = CardEntries(baseRoot, identity, sliceStart);

        SearchPolicySnapshot refinePolicy = WithDeterministicNodes(basePolicy, options.DeterministicNodes);
        SearchPolicySnapshot cheapPolicy = refinePolicy with
        {
            Profile = refinePolicy.Profile with
            {
                BeamWidth = Math.Min(refinePolicy.Profile.BeamWidth, options.CheapBeamWidth),
            },
        };

        Dictionary<string, Eval> precise = new(StringComparer.Ordinal);
        Dictionary<string, Eval> cheap = new(StringComparer.Ordinal);
        int evaluations = 0;

        (int[] Perm, string Key) identityKeyed = (identity, Key(identity));
        Eval baseline = EvaluateOne(
            baseRoot, identity, names, damage, refinePolicy, cancellationToken, options.IncludeHand);
        precise[identityKeyed.Key] = baseline;
        evaluations++;

        int[] current = identity;
        Eval currentEval = baseline;
        int[] best = identity;
        Eval bestEval = baseline;
        int steps = 0;

        // 1) 顶牌探测：每种"不同的牌"放顶各评一次（cheap），得到"最坏顶牌"排名，
        //    用它替代 GoodLuck 那套按牌型/意图的静态偏好。
        ProbeResult probe = ProbeTopCards(
            baseRoot, names, damage, cheapPolicy, options, watch, cancellationToken,
            precise, cheap, ref evaluations);

        // 2) 种子：斩杀窗口 / 探测排名 / 完全反转。先用 cheap 批量评，取最坏的再用 refine 评一次。
        List<(string Label, int[] Perm, string Key)> seedItems = [];
        foreach (int[] seed in BuildSeedOrders(baseRoot, probe.Order, options.IncludeHand))
        {
            string seedKey = Key(seed);
            if (precise.ContainsKey(seedKey) || cheap.ContainsKey(seedKey)
                || seedItems.Any(item => item.Key == seedKey))
                continue;
            seedItems.Add(($"seed-{seedItems.Count}", seed, seedKey));
        }
        if (seedItems.Count > 0)
        {
            List<(string Key, Eval Value)> seedEvals = EvaluateBatch(
                baseRoot, seedItems, names, damage, cheapPolicy, options.Parallelism, cancellationToken,
                options.IncludeHand);
            evaluations += seedEvals.Count;
            foreach ((string key, Eval value) in seedEvals) cheap[key] = value;
        }
        int[]? seedBest = null;
        Eval seedBestEval = default;
        foreach ((string _unusedLabel, int[] seed, string seedKey) in seedItems)
        {
            if (!cheap.TryGetValue(seedKey, out Eval seedEval)) continue;
            if (seedBest == null || IsWorse(seedEval, seedBestEval))
            {
                seedBest = seed;
                seedBestEval = seedEval;
            }
        }
        if (seedBest != null)
        {
            Eval seedRefined = EvaluateOne(
                baseRoot, seedBest, names, damage, refinePolicy, cancellationToken, options.IncludeHand);
            evaluations++;
            precise[Key(seedBest)] = seedRefined;
            if (IsWorse(seedRefined, bestEval))
            {
                best = seedBest;
                bestEval = seedRefined;
            }
        }

        // 3) 前缀束搜索（solver-in-the-loop，cheap 评估）：逐位决定抽牌堆顶部最关键的 D 张
        (int[] Perm, Eval Value, bool Found) beam = BeamSearchPrefix(
            baseRoot, names, damage, cheapPolicy, probe.Ranks, options, watch, cancellationToken,
            precise, cheap, ref evaluations);
        if (beam.Found)
        {
            string beamKey = Key(beam.Perm);
            Eval beamRefined = precise.TryGetValue(beamKey, out Eval known)
                ? known
                : EvaluateOne(
                    baseRoot, beam.Perm, names, damage, refinePolicy, cancellationToken, options.IncludeHand);
            if (!precise.ContainsKey(beamKey))
            {
                evaluations++;
                precise[beamKey] = beamRefined;
            }
            if (IsWorse(beamRefined, bestEval))
            {
                best = beam.Perm;
                bestEval = beamRefined;
            }
        }

        current = best;
        currentEval = bestEval;

        while (steps < options.MaxSteps)
        {
            if (options.ClimbSeconds > 0 && watch.Elapsed.TotalSeconds >= options.ClimbSeconds)
                break;

            steps++;
            // 邻域：swap(i,j) + insert(i→j)。大牌堆时全邻域很大（36 张 ≈ 630 swap + 1260 insert），
            // 按"位置权重"（越靠堆顶权重越大）做确定性加权采样，取前 candidateCap 个。
            List<Move> moves = BuildMoves(sliceCount, options.InsertMoves);
            int candidateCap = options.SampleSwaps > 0 ? options.SampleSwaps : 72;
            if (moves.Count > candidateCap)
                moves = WeightedSample(moves, candidateCap, unchecked(1234567 + steps * 7919));

            List<(string Label, int[] Perm, string Key)> candidates = [];
            foreach (Move move in moves)
            {
                int[] perm = ApplyMove(current, move);
                candidates.Add(($"s{steps}-{(move.IsInsert ? "ins" : "swap")}{move.A}_{move.B}", perm, Key(perm)));
            }

            double remaining = options.ClimbSeconds > 0
                ? options.ClimbSeconds - watch.Elapsed.TotalSeconds
                : double.PositiveInfinity;
            if (remaining <= 0)
                break;
            using CancellationTokenSource timeout = new();
            if (!double.IsInfinity(remaining))
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.05, remaining)));
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            // 第一段：粗筛（只排名）
            List<(string Label, int[] Perm, string Key)> toScreen = candidates
                .Where(c => !precise.ContainsKey(c.Key) && !cheap.ContainsKey(c.Key))
                .ToList();
            if (toScreen.Count > 0)
            {
                List<(string Key, Eval Value)> screened = EvaluateBatch(
                    baseRoot, toScreen, names, damage, cheapPolicy, options.Parallelism, linked.Token,
                    options.IncludeHand);
                evaluations += screened.Count;
                foreach ((string key, Eval value) in screened) cheap[key] = value;
            }

            // 第二段：按粗筛排名取前 K 名精评
            List<(string Label, int[] Perm, string Key)> toRefine = candidates
                .Select(c => (C: c, HasPrecise: precise.ContainsKey(c.Key), Score: RankScore(precise, cheap, c.Key)))
                .Where(x => x.HasPrecise || double.IsFinite(x.Score))
                .OrderByDescending(x => x.Score)
                .Where(x => !x.HasPrecise)
                .Take(options.TopK)
                .Select(x => x.C)
                .ToList();
            if (toRefine.Count > 0)
            {
                List<(string Key, Eval Value)> refined = EvaluateBatch(
                    baseRoot, toRefine, names, damage, refinePolicy, options.Parallelism, linked.Token,
                    options.IncludeHand);
                evaluations += refined.Count;
                foreach ((string key, Eval value) in refined) precise[key] = value;
            }

            // 只认精评分数找最优邻居
            int[]? bestNeighbor = null;
            Eval bestNeighborEval = currentEval;
            foreach ((string _, int[] perm, string key) in candidates)
            {
                if (!precise.TryGetValue(key, out Eval value)) continue;
                if (IsWorse(value, bestNeighborEval))
                {
                    bestNeighborEval = value;
                    bestNeighbor = perm;
                }
            }

            if (bestNeighbor == null)
                break;

            current = bestNeighbor;
            currentEval = bestNeighborEval;
            if (IsWorse(currentEval, bestEval))
            {
                best = current;
                bestEval = currentEval;
            }
        }

        int sliceHandCount = includesHand ? handCount : 0;
        // cheap 搜索结束：先给调用方一个"近似结果"（可用于尽早应用最坏顺序；复核可能再改）。
        if (onCheapComplete != null)
        {
            onCheapComplete(new WorstOrderResult(
                baseCards,
                CardEntries(baseRoot, best, sliceStart),
                best,
                baseline.Loss,
                baseline.Defeat,
                bestEval.Loss,
                bestEval.Defeat,
                baseline.Score,
                bestEval.Score,
                steps,
                evaluations,
                watch.Elapsed.TotalSeconds,
                sliceCount,
                false,
                includesHand,
                sliceHandCount,
                (includesHand ? "近似(含手牌) " : "近似 ")
                + $"基线 {Describe(baseline)} → 最坏 {Describe(bestEval)}"));
        }

        // 复核：前面的爬山用的是"确定性节点预算"的弱搜索（快，但会把战损估高）。
        // 这里用与正式求解器等价的 HotSearchCoordinator.Solve（不带 det 覆盖、按设置预算）复核
        // 基线 + 最坏的几个候选，最终展示的数字以复核为准。
        bool verified = false;
        int verifiedCount = 0;
        if (options.VerifySeconds > 0)
        {
            try
            {
                SearchPolicySnapshot verifyPolicy = basePolicy with
                {
                    MaxCombatSolveSeconds = Math.Min(
                        basePolicy.MaxCombatSolveSeconds, Math.Max(1d, options.VerifySeconds)),
                };

                List<(string Key, int[] Perm)> verifyList = [(identityKeyed.Key, identity), (Key(best), best)];
                foreach ((string key, Eval _) in precise
                             .OrderByDescending(item => RankScore(precise, cheap, item.Key)))
                {
                    if (verifyList.Count >= Math.Max(1, options.VerifyCandidates))
                        break;
                    if (verifyList.Any(item => item.Key == key))
                        continue;
                    verifyList.Add((key, ParseKey(key)));
                }

                Eval verifiedBaseline = baseline;
                Eval? verifiedWorst = null;
                int[] verifiedWorstPerm = best;
                foreach ((string key, int[] perm) in verifyList)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;
                    CombatRootSnapshot clone = CloneRootWithOrder(baseRoot, perm, options.IncludeHand);
                    SolverResult strong = HotSearchCoordinator.Solve(
                        clone, names, damage, verifyPolicy, cancellationToken);
                    double strongScore = Convert.ToDouble(strong.BestNode.Score);
                    Eval strongEval = new(strong.ProjectedBattleHpLost, strongScore < 0, strongScore);
                    verifiedCount++;
                    if (string.Equals(key, identityKeyed.Key, StringComparison.Ordinal))
                        verifiedBaseline = strongEval;
                    if (verifiedWorst == null || IsWorse(strongEval, verifiedWorst.Value))
                    {
                        verifiedWorst = strongEval;
                        verifiedWorstPerm = perm;
                    }
                }

                if (verifiedWorst != null)
                {
                    baseline = verifiedBaseline;
                    best = verifiedWorstPerm;
                    bestEval = verifiedWorst.Value;
                    verified = true;
                }
            }
            catch (OperationCanceledException)
            {
                // 复核被取消：保留近似值
            }
            catch (Exception)
            {
                // 复核失败：保留近似值
            }
        }

        watch.Stop();
        string[] worstCards = CardEntries(baseRoot, best, sliceStart);
        string summary = (verified ? "精算 " : "近似 ")
            + $"基线 {Describe(baseline)} → 最坏 {Describe(bestEval)}";
        return new WorstOrderResult(
            baseCards,
            worstCards,
            best,
            baseline.Loss,
            baseline.Defeat,
            bestEval.Loss,
            bestEval.Defeat,
            baseline.Score,
            bestEval.Score,
            steps,
            evaluations,
            watch.Elapsed.TotalSeconds,
            sliceCount,
            verified,
            includesHand,
            sliceHandCount,
            summary);
    }

    private static int[] ParseKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return [];
        return key.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(static part => int.Parse(part, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
    }

    /// <summary>
    /// 局部最坏抽牌启发式：镜像 GoodLuck 的"意图 → 牌型"规则并取反向。
    /// GoodLuck 在全体敌人意图攻击时优先 Attack/Status/Curse/Event 稀有度，否则优先 Skill，Power 永远垫底；
    /// 这里反过来——把"它不会优先抽的牌"放前面、Power 提前，再生成按"有没有用"分组的种子顺序。
    /// 只生成候选顺序，最终好坏仍由求解器评估决定。
    /// </summary>
    private static bool IsDamageCard(HotCardDef def)
        => def.Type == CardType.Attack || def.BaseDamage > 0 || def.UpgradedDamage > 0;

    private static int CardDamage(HotCard card, HotCardDef def)
    {
        bool upgraded = card.UpgradeLevel > 0;
        int damage = Math.Max(0, (int)(upgraded ? def.UpgradedDamage : def.BaseDamage));
        int hits = Math.Max(1, (int)(upgraded ? def.UpgradedHits : def.BaseHits));
        return damage * hits;
    }

    /// <summary>
    /// 粗略的"斩杀窗口"判断：只看手牌 + 抽牌堆里的 Attack 伤害和当前能量，
    /// 只要能凑够敌方总血量（含格挡），就认为"抽到伤害牌可能直接斩杀"。
    /// 不在乎精确——它只是生成一个坏顺序种子，最终好坏仍由求解器评估决定。
    /// </summary>
    private static bool LooksLikeLethalWindow(CombatHotState state, HotRules rules)
    {
        int enemyHp = 0;
        for (int i = 0; i < state.EnemyCount; i++)
        {
            HotCreature vital = state.Enemies[i].Vital;
            if (vital.CurrentHp > 0) enemyHp += vital.CurrentHp + Math.Max(0, vital.Block);
        }
        if (enemyHp <= 0)
            return false;

        int energy = Math.Max(0, state.Energy);
        int reachableDamage = 0;
        for (int i = 0; i < state.HandCount + state.DrawCount; i++)
        {
            HotCard card = state.Cards[i];
            if (card.CardDefId >= rules.Cards.Length) continue;
            HotCardDef def = rules.Cards[card.CardDefId];
            if (!IsDamageCard(def)) continue;
            if (Math.Max(0, (int)card.BaseEnergyCost) > energy) continue;
            reachableDamage += CardDamage(card, def);
        }
        return reachableDamage >= enemyHp;
    }

    /// <summary>
    /// 排序切片：默认只排抽牌堆；IncludeHand 时把"当前手牌 + 抽牌堆"当作一个整体排
    /// （把整段排成"玩家最不想看到的前缀"，前 HandCount 张就是最坏手牌）。
    /// </summary>
    private static (int Start, int Count) SliceOf(CombatRootSnapshot root, bool includeHand)
    {
        CombatHotState state = root.HotRoot.RootState;
        return includeHand && state.HandCount > 0
            ? (0, state.HandCount + state.DrawCount)
            : (state.HandCount, state.DrawCount);
    }

    private static List<int[]> BuildSeedOrders(CombatRootSnapshot root, int[] probeOrder, bool includeHand)
    {
        CombatHotState state = root.HotRoot.RootState;
        HotRules rules = root.HotRoot.Rules;
        (int drawStart, int drawCount) = SliceOf(root, includeHand);

        List<int[]> seeds = [];
        if (LooksLikeLethalWindow(state, rules))
        {
            // 斩杀窗口：这回合靠手牌 + 抽牌堆里的伤害牌已经能打死敌人 →
            // 故意先给非伤害牌、把伤害牌压到后面，阻止直接斩杀。
            List<int> nonDamage = [];
            List<int> damage = [];
            for (int i = 0; i < drawCount; i++)
            {
                HotCard card = state.Cards[drawStart + i];
                if (card.CardDefId < rules.Cards.Length && IsDamageCard(rules.Cards[card.CardDefId]))
                    damage.Add(i);
                else
                    nonDamage.Add(i);
            }
            seeds.Add(Concat(nonDamage, damage));
        }

        // 顶牌探测排名种子：按"放顶最糟"的牌型顺序整体重排（替代 GoodLuck 的类型偏好）。
        if (probeOrder.Length == drawCount)
            seeds.Add([.. probeOrder]);

        // 兜底：完全反转也是一个便宜的候选。
        int[] reverse = new int[drawCount];
        for (int i = 0; i < drawCount; i++) reverse[i] = drawCount - 1 - i;
        seeds.Add(reverse);
        return seeds;
    }

    private readonly record struct CardSignature(
        ushort DefId,
        byte UpgradeLevel,
        sbyte EnergyCost,
        sbyte StarCost,
        byte Replay,
        HotCardKeywordMask LocalKeywords,
        HotCardKeywordMask KeywordsAddedOutside,
        HotCardKeywordMask KeywordsRemovedOutside,
        byte CostModCount,
        byte EnchId,
        byte AfflId,
        short Var0Delta,
        short Var1Delta);

    private static CardSignature Signature(in HotCard card) => new(
        card.CardDefId,
        card.UpgradeLevel,
        card.BaseEnergyCost,
        card.BaseStarCost,
        card.BaseReplayCount,
        card.LocalKeywordsMask,
        card.KeywordsAddedOutsideMask,
        card.KeywordsRemovedOutsideMask,
        card.CostModCount,
        card.EnchId,
        card.AfflId,
        card.Var0Delta,
        card.Var1Delta);

    private static bool IsPowerSignature(HotRules rules, CardSignature sig)
        => sig.DefId < rules.Cards.Length && rules.Cards[sig.DefId].Type == CardType.Power;

    private sealed record ProbeResult(int[] Order, Dictionary<CardSignature, int> Ranks);

    /// <summary>
    /// 顶牌价值探测：每种"不同的牌"放顶各评一次（cheap，批量并行）。
    /// 返回：按"放顶最糟"排序的整堆顺序（牌型优先级种子），以及牌型 → 名次的映射（供束搜索分支排序用）。
    /// 这替代了 GoodLuck 那套只看牌型/意图、且在多怪意图不一致时退化为无偏好的静态规则。
    /// </summary>
    private static ProbeResult ProbeTopCards(
        CombatRootSnapshot baseRoot,
        SolverDisplayNames names,
        BattleDamageSnapshot damage,
        SearchPolicySnapshot cheapPolicy,
        WorstOrderOptions options,
        Stopwatch watch,
        CancellationToken cancellationToken,
        Dictionary<string, Eval> precise,
        Dictionary<string, Eval> cheap,
        ref int evaluations)
    {
        CombatHotState state = baseRoot.HotRoot.RootState;
        (int drawStart, int drawCount) = SliceOf(baseRoot, options.IncludeHand);
        if (drawCount <= 0)
            return new ProbeResult([], new Dictionary<CardSignature, int>());

        List<(int Index, CardSignature Sig)> representatives = [];
        HashSet<CardSignature> seen = [];
        for (int i = 0; i < drawCount; i++)
        {
            CardSignature sig = Signature(state.Cards[drawStart + i]);
            if (!seen.Add(sig)) continue;
            representatives.Add((i, sig));
        }
        if (options.MaxTopCardProbes > 0 && representatives.Count > options.MaxTopCardProbes)
            representatives = representatives.GetRange(0, options.MaxTopCardProbes);

        double remaining = Math.Min(options.ProbeSeconds, options.ClimbSeconds) - watch.Elapsed.TotalSeconds;
        if (remaining > 0.05)
        {
            List<(string Label, int[] Perm, string Key)> items = [];
            foreach ((int index, CardSignature _sig) in representatives)
            {
                int[] perm = TopPerm(drawCount, index);
                string key = Key(perm);
                if (precise.ContainsKey(key) || cheap.ContainsKey(key)) continue;
                items.Add(($"probe-{index}", perm, key));
            }
            if (items.Count > 0)
            {
                using CancellationTokenSource timeout = new();
                timeout.CancelAfter(TimeSpan.FromSeconds(remaining));
                using CancellationTokenSource linked =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            List<(string Key, Eval Value)> results = EvaluateBatch(
                baseRoot, items, names, damage, cheapPolicy, options.Parallelism, linked.Token,
                options.IncludeHand);
                evaluations += results.Count;
                foreach ((string key, Eval value) in results) cheap[key] = value;
            }
        }

        List<(int Index, CardSignature Sig, bool HasEval, Eval Value)> ranked = [];
        foreach ((int index, CardSignature sig) in representatives)
        {
            string key = Key(TopPerm(drawCount, index));
            if (precise.TryGetValue(key, out Eval preciseEval))
                ranked.Add((index, sig, true, preciseEval));
            else if (cheap.TryGetValue(key, out Eval cheapEval))
                ranked.Add((index, sig, true, cheapEval));
            else
                ranked.Add((index, sig, false, default));
        }
        ranked.Sort((a, b) =>
        {
            if (a.HasEval != b.HasEval) return a.HasEval ? -1 : 1;
            if (a.HasEval)
            {
                double keyA = WorseKey(a.Value);
                double keyB = WorseKey(b.Value);
                if (keyA != keyB) return keyB.CompareTo(keyA); // 越糟越前
            }
            return a.Index.CompareTo(b.Index);
        });

        // 能力牌（Power）不参与"最坏顶牌"竞争：不管探测评分如何，名次一律压到最后
        // （让探测排名种子 / 束搜索分支顺序都尽量不优先把 Power 放到顶上）。
        HotRules probeRules = baseRoot.HotRoot.Rules;
        List<(int Index, CardSignature Sig, bool HasEval, Eval Value)> rankedNonPower = [];
        List<(int Index, CardSignature Sig, bool HasEval, Eval Value)> rankedPower = [];
        foreach ((int index, CardSignature sig, bool hasEval, Eval value) in ranked)
        {
            if (IsPowerSignature(probeRules, sig))
                rankedPower.Add((index, sig, hasEval, value));
            else
                rankedNonPower.Add((index, sig, hasEval, value));
        }
        ranked = [.. rankedNonPower, .. rankedPower];

        Dictionary<CardSignature, int> ranks = [];
        for (int r = 0; r < ranked.Count; r++) ranks[ranked[r].Sig] = r;

        List<(int Rank, int Index)> positions = new(drawCount);
        for (int i = 0; i < drawCount; i++)
        {
            CardSignature sig = Signature(state.Cards[drawStart + i]);
            int rank = ranks.TryGetValue(sig, out int value) ? value : int.MaxValue;
            positions.Add((rank, i));
        }
        int[] order = positions
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Index)
            .Select(item => item.Index)
            .ToArray();
        return new ProbeResult(order, ranks);
    }

    /// <summary>
    /// 前缀束搜索：抽牌顺序逐位决定（顶部几张最关键），每层对每个 beam 前缀枚举"下一张不同的牌"
    /// （按顶牌探测排名排序、最多 BeamBranch 个），用 cheap policy 评估"前缀 + 剩余原序"的完整排列，
    /// 保留最坏的 BeamWidth 个前缀，直到 BeamDepth 层或时间预算用完。
    /// </summary>
    private static (int[] Perm, Eval Value, bool Found) BeamSearchPrefix(
        CombatRootSnapshot baseRoot,
        SolverDisplayNames names,
        BattleDamageSnapshot damage,
        SearchPolicySnapshot cheapPolicy,
        Dictionary<CardSignature, int> probeRanks,
        WorstOrderOptions options,
        Stopwatch watch,
        CancellationToken cancellationToken,
        Dictionary<string, Eval> precise,
        Dictionary<string, Eval> cheap,
        ref int evaluations)
    {
        CombatHotState state = baseRoot.HotRoot.RootState;
        (int drawStart, int drawCount) = SliceOf(baseRoot, options.IncludeHand);
        if (drawCount <= 0 || options.BeamDepth <= 0 || options.BeamWidth <= 0 || options.BeamBranch <= 0)
            return ([], default, false);

        List<int[]> levelPrefixes = [Array.Empty<int>()];
        int[]? bestPerm = null;
        Eval bestEval = default;
        bool found = false;

        for (int depth = 0; depth < options.BeamDepth; depth++)
        {
            double remaining = Math.Min(options.BeamSeconds, options.ClimbSeconds) - watch.Elapsed.TotalSeconds;
            if (remaining <= 0.05) break;

            List<(int[] Prefix, int[] Perm, string Key)> expansions = [];
            foreach (int[] prefix in levelPrefixes)
            {
                HashSet<int> used = [.. prefix];
                HashSet<CardSignature> seenSig = [];
                List<(int Rank, int Index)> candidates = [];
                for (int i = 0; i < drawCount; i++)
                {
                    if (used.Contains(i)) continue;
                    CardSignature sig = Signature(state.Cards[drawStart + i]);
                    if (!seenSig.Add(sig)) continue;
                    candidates.Add((probeRanks.TryGetValue(sig, out int rank) ? rank : int.MaxValue, i));
                }
                candidates.Sort((a, b) =>
                    a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.Index.CompareTo(b.Index));
                int take = Math.Min(options.BeamBranch, candidates.Count);
                for (int k = 0; k < take; k++)
                {
                    int[] newPrefix = new int[prefix.Length + 1];
                    Array.Copy(prefix, newPrefix, prefix.Length);
                    newPrefix[prefix.Length] = candidates[k].Index;
                    int[] perm = PermFromPrefix(newPrefix, drawCount);
                    expansions.Add((newPrefix, perm, Key(perm)));
                }
            }
            if (expansions.Count == 0) break;

            List<(string Label, int[] Perm, string Key)> toEval = expansions
                .Where(item => !precise.ContainsKey(item.Key) && !cheap.ContainsKey(item.Key))
                .Select(item => ($"beam-d{depth}", item.Perm, item.Key))
                .ToList();
            if (toEval.Count > 0)
            {
                using CancellationTokenSource timeout = new();
                timeout.CancelAfter(TimeSpan.FromSeconds(remaining));
                using CancellationTokenSource linked =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            List<(string Key, Eval Value)> results = EvaluateBatch(
                baseRoot, toEval, names, damage, cheapPolicy, options.Parallelism, linked.Token,
                options.IncludeHand);
                evaluations += results.Count;
                foreach ((string key, Eval value) in results) cheap[key] = value;
            }

            List<(int[] Prefix, Eval Value)> next = [];
            foreach ((int[] prefix, int[] perm, string key) in expansions)
            {
                if (precise.TryGetValue(key, out Eval eval) || cheap.TryGetValue(key, out eval))
                {
                    next.Add((prefix, eval));
                    if (!found || IsWorse(eval, bestEval))
                    {
                        bestPerm = perm;
                        bestEval = eval;
                        found = true;
                    }
                }
            }
            if (next.Count == 0) break;
            levelPrefixes = next
                .OrderByDescending(item => WorseKey(item.Value))
                .Select(item => item.Prefix)
                .Take(options.BeamWidth)
                .ToList();
        }

        return found && bestPerm != null ? (bestPerm, bestEval, true) : ([], default, false);
    }

    private static int[] PermFromPrefix(int[] prefix, int drawCount)
    {
        int[] perm = new int[drawCount];
        int position = 0;
        foreach (int index in prefix) perm[position++] = index;
        if (position >= drawCount) return perm;
        bool[] used = new bool[drawCount];
        foreach (int index in prefix) used[index] = true;
        for (int i = 0; i < drawCount; i++)
        {
            if (!used[i]) perm[position++] = i;
        }
        return perm;
    }

    private static int[] TopPerm(int drawCount, int topIndex)
    {
        int[] perm = new int[drawCount];
        perm[0] = topIndex;
        int position = 1;
        for (int i = 0; i < drawCount; i++)
        {
            if (i == topIndex) continue;
            perm[position++] = i;
        }
        return perm;
    }

    private static int[] Concat(params List<int>[] groups)
    {
        List<int> merged = [];
        foreach (List<int> group in groups) merged.AddRange(group);
        return [.. merged];
    }

    private static string Describe(Eval eval) => eval.Defeat ? $"死亡({eval.Loss})" : $"{eval.Loss} HP";

    private static double WorseKey(Eval eval)
    {
        // 主判据：战损（HP loss）越大越排前；同战损时"死亡"排前；再同才用 Score（越低越糟）细分。
        // 注意不能拿 Score 当主判据：Score 还含敌人血量/风险/行动惩罚等，可能出现"战损更低但 Score 更低"。
        double tieBreak = double.IsFinite(eval.Score)
            ? Math.Clamp(-eval.Score * 1e-15, -0.5, 0.5)
            : 0d;
        return eval.Loss * 4d + (eval.Defeat ? 2d : 0d) + tieBreak;
    }

    private static double RankScore(
        Dictionary<string, Eval> precise, Dictionary<string, Eval> cheap, string key)
    {
        if (precise.TryGetValue(key, out Eval p))
            return WorseKey(p);
        if (cheap.TryGetValue(key, out Eval c))
            return WorseKey(c);
        return double.NegativeInfinity;
    }

    // 返回 true 表示 a 比 b 更"糟"：先比战损（越大越糟），同战损时死亡更糟，最后用 Score 细分。
    // （死亡时战损恒等于当前 HP，所以死亡局之间需要用 Score 区分死得早晚/残敌血量等。）
    private static bool IsWorse(Eval a, Eval b)
    {
        if (a.Loss != b.Loss) return a.Loss > b.Loss;
        if (a.Defeat != b.Defeat) return a.Defeat;
        return a.Score < b.Score;
    }

    private readonly record struct Move(int A, int B, bool IsInsert);

    private static List<Move> BuildMoves(int count, bool includeInsert)
    {
        List<Move> moves = [];
        for (int i = 0; i < count; i++)
            for (int j = i + 1; j < count; j++)
                moves.Add(new Move(i, j, false));
        if (includeInsert)
        {
            for (int i = 0; i < count; i++)
                for (int j = 0; j < count; j++)
                    if (i != j) moves.Add(new Move(i, j, true));
        }
        return moves;
    }

    private static int[] ApplyMove(int[] perm, Move move)
    {
        int[] next = (int[])perm.Clone();
        if (!move.IsInsert)
        {
            (next[move.A], next[move.B]) = (next[move.B], next[move.A]);
            return next;
        }
        int value = next[move.A];
        if (move.A < move.B)
            Array.Copy(next, move.A + 1, next, move.A, move.B - move.A);
        else
            Array.Copy(next, move.B, next, move.B + 1, move.A - move.B);
        next[move.B] = value;
        return next;
    }

    /// <summary>
    /// 位置加权采样：越靠堆顶权重越大（w(p)=1/(p+1)），
    /// 用 Efraimidis–Spirakis 键 = log(u)/weight 取键最大的 cap 个（确定性，同一 seed 可复现）。
    /// </summary>
    private static List<Move> WeightedSample(List<Move> moves, int cap, int seed)
    {
        Random rng = new(seed);
        List<(double Key, Move Move)> keyed = new(moves.Count);
        foreach (Move move in moves)
        {
            double weight = 1.0 / ((move.A + 1.0) * (move.B + 1.0));
            double u = Math.Max(1e-12, rng.NextDouble());
            keyed.Add((Math.Log(u) / weight, move));
        }
        keyed.Sort((a, b) => b.Key.CompareTo(a.Key));
        List<Move> selected = new(Math.Min(cap, keyed.Count));
        for (int i = 0; i < cap && i < keyed.Count; i++) selected.Add(keyed[i].Move);
        return selected;
    }

    private static string Key(int[] perm) => string.Join(",", perm);

    private static string[] CardEntries(CombatRootSnapshot root, int[] perm, int sliceStart)
    {
        CombatHotState state = root.HotRoot.RootState;
        HotRules rules = root.HotRoot.Rules;
        string[] entries = new string[perm.Length];
        for (int i = 0; i < perm.Length; i++)
        {
            HotCard card = state.Cards[sliceStart + perm[i]];
            entries[i] = card.CardDefId < rules.Cards.Length
                ? rules.Cards[card.CardDefId].Entry
                : card.CardDefId.ToString();
        }
        return entries;
    }

    private static SearchPolicySnapshot WithDeterministicNodes(SearchPolicySnapshot policy, long nodes)
    {
        if (nodes <= 0) return policy;
        return policy with
        {
            DeterministicNodeBudgetEnabled = true,
            DeterministicBaseTotalNodes = nodes,
            DeterministicUnwonExtendTotalNodes = nodes,
        };
    }

    private static Eval EvaluateOne(
        CombatRootSnapshot baseRoot,
        int[] perm,
        SolverDisplayNames names,
        BattleDamageSnapshot damage,
        SearchPolicySnapshot policy,
        CancellationToken cancellationToken,
        bool includeHand)
    {
        CombatRootSnapshot candidate = CloneRootWithOrder(baseRoot, perm, includeHand);
        SolverResult result = HotSearchCoordinator.SolveSingleBeam(candidate, names, damage, policy, cancellationToken);
        double score = Convert.ToDouble(result.BestNode.Score);
        bool defeat = score < 0;
        return new Eval(result.ProjectedBattleHpLost, defeat, score);
    }

    private static List<(string Key, Eval Value)> EvaluateBatch(
        CombatRootSnapshot baseRoot,
        List<(string Label, int[] Perm, string Key)> items,
        SolverDisplayNames names,
        BattleDamageSnapshot damage,
        SearchPolicySnapshot policy,
        int parallelism,
        CancellationToken cancellationToken,
        bool includeHand)
    {
        List<(string Key, Eval Value)> results = [];
        if (items.Count == 0) return results;
        object gate = new();
        using SemaphoreSlim semaphore = new(Math.Max(1, parallelism));

        Task[] tasks = items.Select(item => Task.Run(async () =>
        {
            try
            {
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                Eval eval = EvaluateOne(
                    baseRoot, item.Perm, names, damage, policy, cancellationToken, includeHand);
                lock (gate)
                {
                    results.Add((item.Key, eval));
                }
            }
            catch (OperationCanceledException)
            {
                // 预算到点：丢弃这个未完成的结果
            }
            finally
            {
                semaphore.Release();
            }
        })).ToArray();
        Task.WhenAll(tasks).GetAwaiter().GetResult();
        return results;
    }

    /// <summary>
    /// 以一次捕获的根为基准，重排抽牌堆切片并规范化 uid（与真捕获一致的编号规则），
    /// 并把引用这些 uid 的 Power / Fool / 冷侧数据同步重映射。
    /// </summary>
    private static CombatRootSnapshot CloneRootWithOrder(
        CombatRootSnapshot baseRoot, int[] perm, bool includeHand)
    {
        CombatHotState state = baseRoot.HotRoot.RootState;
        (int drawStart, int drawCount) = SliceOf(baseRoot, includeHand);

        Dictionary<ushort, ushort> uidMap = [];
        HotCard[] cards = new HotCard[drawCount];
        for (int i = 0; i < drawCount; i++)
        {
            HotCard card = state.Cards[drawStart + perm[i]];
            ushort oldUid = card.CardUid;
            ushort newUid = (ushort)(drawStart + 1 + i);
            uidMap[oldUid] = newUid;
            card.CardUid = newUid;
            cards[i] = card;
        }
        for (int i = 0; i < drawCount; i++) state.Cards[drawStart + i] = cards[i];

        for (int i = 0; i < state.PowerCount; i++)
        {
            HotPower power = state.Powers[i];
            if (power.AuxCardUid != 0 && uidMap.TryGetValue(power.AuxCardUid, out ushort mappedPower))
            {
                power.AuxCardUid = mappedPower;
                state.Powers[i] = power;
            }
        }
        for (int k = 0; k < 3; k++)
        {
            ushort uid = state.Fool.FirstPlayCardUid[k];
            if (uid != 0 && uidMap.TryGetValue(uid, out ushort mappedFool))
                state.Fool.FirstPlayCardUid[k] = mappedFool;
        }

        HotColdSidecar? cold = baseRoot.HotRoot.RootCold;
        if (cold != null && uidMap.Count > 0)
            cold = RemapColdSidecar(cold, uidMap);

        HotRootBundle bundle = baseRoot.HotRoot with { RootState = state, RootCold = cold };
        return baseRoot.WithHotRoot(bundle);
    }

    private static ushort RemapUid(ushort uid, Dictionary<ushort, ushort> map)
        => uid != 0 && map.TryGetValue(uid, out ushort mapped) ? mapped : uid;

    private static HotColdSidecar RemapColdSidecar(HotColdSidecar cold, Dictionary<ushort, ushort> map)
    {
        HotCard[]? detached = cold.DetachedCards;
        if (detached != null)
        {
            detached = detached.ToArray();
            for (int i = 0; i < detached.Length; i++)
            {
                HotCard card = detached[i];
                card.CardUid = RemapUid(card.CardUid, map);
                detached[i] = card;
            }
        }
        HotDecimalVarEntry[]? decimalVars = cold.DecimalVars?
            .Select(entry => entry with { CardUid = RemapUid(entry.CardUid, map) }).ToArray();
        HotCardCostOverflow[]? costOverflow = cold.CostOverflow?
            .Select(entry => entry with { CardUid = RemapUid(entry.CardUid, map) }).ToArray();
        HotRuptureEntry[]? ruptures = cold.RuptureEntries?
            .Select(entry => entry with { CardUid = RemapUid(entry.CardUid, map) }).ToArray();
        HotDampenEntry[]? dampens = cold.DampenEntries?
            .Select(entry => entry with { CardUid = RemapUid(entry.CardUid, map) }).ToArray();
        return cold with
        {
            DetachedCards = detached,
            DecimalVars = decimalVars,
            CostOverflow = costOverflow,
            RuptureEntries = ruptures,
            DampenEntries = dampens,
        };
    }
}
