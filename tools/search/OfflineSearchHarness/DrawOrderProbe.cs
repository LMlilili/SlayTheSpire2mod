using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CombatSolver;
using CombatSolver.HotKernel;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace OfflineSearchHarness;

/// <summary>
/// 探针：同一局面下，反复重排抽牌堆顺序后再求解，测量「牌序对战损」的方差。
/// 不改变游戏规则，只在离线宿主里就地重排 import 前的那份 live 牌堆。
/// 用法：OfflineSearchHarness --probe-draw-order [--trials N] [--salt S] [其余同常规参数]
/// </summary>
internal static class DrawOrderProbe
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Trial(string Label, double Loss, double Score, double WallSeconds, string Order);

    public static int DumpCards()
    {
        MainLoopContext loop = new();
        SynchronizationContext.SetSynchronizationContext(loop);
        GameBootstrap.ApplyGodotBypasses();
        GameBootstrap.SkipGodotNodeStaticConstructors();
        GameBootstrap.InitializeStaticState();
        foreach (CardModel card in ModelDb.All.OfType<CardModel>())
        {
            string pool = "?";
            try { pool = card.Pool.ToString(); } catch { /* ignore */ }
            Console.WriteLine($"{card.Id.Entry}\t{card.Type}\t{card.Rarity}\t{pool}");
        }
        return 0;
    }

    public static int Run(string[] raw)
    {
        int trials = 10;
        long salt = 20261214;
        int climbSteps = 0;
        int evalBudgetMilliseconds = 2500;
        int maxEvaluations = 600;
        int sampleSwaps = 0;
        int parallel = 1;
        long deterministicNodes = 0;
        double climbTimeSeconds = 0;
        int restartSteps = 0;
        bool sanity = false;
        int rankCheck = 0;
        int twoStageTopK = 0;
        int cheapBeam = 0;
        long cheapDetNodes = 0;
        string climbStart = "original";

        // 已采纳的“最坏顺序”默认配置：全邻域粗筛(beam24)+K=8精评+16线程+det node 20000+5s
        if (Array.IndexOf(raw, "--preset") is int presetIdx and >= 0
            && presetIdx + 1 < raw.Length && raw[presetIdx + 1] == "worst")
        {
            sampleSwaps = 0;
            twoStageTopK = 8;
            cheapBeam = 24;
            parallel = 16;
            deterministicNodes = 20000;
            climbTimeSeconds = 5;
            climbSteps = 20;
        }

        List<string> rest = [];
        for (int i = 0; i < raw.Length; i++)
        {
            switch (raw[i])
            {
                case "--trials": trials = int.Parse(raw[++i]); break;
                case "--salt": salt = long.Parse(raw[++i]); break;
                case "--climb": climbSteps = int.Parse(raw[++i]); break;
                case "--eval-budget-ms": evalBudgetMilliseconds = int.Parse(raw[++i]); break;
                case "--max-evals": maxEvaluations = int.Parse(raw[++i]); break;
                case "--sample-swaps": sampleSwaps = int.Parse(raw[++i]); break;
                case "--parallel": parallel = int.Parse(raw[++i]); break;
                case "--det-nodes": deterministicNodes = long.Parse(raw[++i]); break;
                case "--climb-time-s": climbTimeSeconds = double.Parse(raw[++i]); break;
                case "--restart-steps": restartSteps = int.Parse(raw[++i]); break;
                case "--rank-check": rankCheck = int.Parse(raw[++i]); break;
                case "--two-stage": twoStageTopK = int.Parse(raw[++i]); break;
                case "--cheap-beam": cheapBeam = int.Parse(raw[++i]); break;
                case "--cheap-det-nodes": cheapDetNodes = long.Parse(raw[++i]); break;
                case "--sanity": sanity = true; break;
                case "--climb-start": climbStart = raw[++i]; break;
                case "--preset": i++; break;
                default: rest.Add(raw[i]); break;
            }
        }

        HarnessOptions options = HarnessOptions.Parse(rest.ToArray());
        Directory.CreateDirectory(options.OutputDirectory);

        MainLoopContext loop = new();
        SynchronizationContext.SetSynchronizationContext(loop);

        Console.WriteLine("[probe] bootstrapping offline game...");
        GameBootstrap.ApplyGodotBypasses();
        GameBootstrap.SkipGodotNodeStaticConstructors();
        GameBootstrap.InitializeStaticState();
        ModRuntime.Initialize(options);

        UnattendedTestRunner.OfflineScenarioSession session;
        CombatState combat;
        if (options.RequestPath != null)
        {
            Console.WriteLine($"[probe] request: {options.RequestPath}");
            UnattendedTestRequest request = GeneratedScenarioSetup.ReadRequest(options.RequestPath);
            GeneratedScenarioSetup generated = GeneratedScenarioSetup.Prepare(
                request, Path.Combine(options.OutputDirectory, "evidence"));
            session = generated.Session;
            Task<IDisposable?> enterRequest = generated.EnterCombatRoomAsync();
            loop.RunUntilCompleted(enterRequest, TimeSpan.FromSeconds(300), "EnterRoom");
            enterRequest.GetAwaiter().GetResult();
            combat = OfflineCombat.WaitForPlayableCombat(loop);
            generated.CaptureOpening(combat);
            if (!generated.Request.PreserveNativeCombatStateForTest)
            {
                loop.RunUntilCompleted(
                    generated.Session.InjectInitialStateAsync(combat, LocalContext.GetMe(combat)!),
                    TimeSpan.FromSeconds(60), "InjectInitialState");
            }
        }
        else
        {
            session = UnattendedTestRunner.OfflineScenarioSession.Create(new UnattendedTestRequest());
            Task enter = OfflineCombat.EnterCombatRoomAsync(options.Scenario);
            loop.RunUntilCompleted(enter, TimeSpan.FromSeconds(300), "EnterRoom");
            enter.GetAwaiter().GetResult();
            combat = OfflineCombat.WaitForPlayableCombat(loop);
        }
        Player player = LocalContext.GetMe(combat) ?? throw new InvalidOperationException("no local player");
        PlayerCombatState pcs = player.PlayerCombatState ?? throw new InvalidOperationException("no player combat state");
        CardPile draw = pcs.DrawPile;

        List<CardModel>? list = FindLiveCardList(draw);
        if (list == null)
        {
            Console.Error.WriteLine("[probe] could not locate live card list inside CardPile");
            return 3;
        }

        List<CardModel> original = list.ToList();
        Console.WriteLine($"[probe] root: {OfflineCombat.DescribeRoot(combat)}");
        Console.WriteLine($"[probe] draw pile ({list.Count}): {string.Join(",", list.Select(c => c.Id.Entry))}");
        Console.WriteLine($"[probe] budget_ms={options.BudgetMilliseconds} profile={options.Profile} mode={options.SearchMode} trials={trials} climb={climbSteps}");

        List<Trial> results = [];
        List<ClimbStep> climbTrace = [];
        int evaluations = 0;
        System.Diagnostics.Stopwatch? climbWatch = null;

        Trial Evaluate(string label, List<CardModel> order, int budgetMilliseconds, bool verbose)
        {
            Restore(list, order);
            HarnessOptions callOptions = options with { BudgetMilliseconds = budgetMilliseconds };
            ModRuntime.SearchOutcome outcome = ModRuntime.RunSearchDetailed(combat, callOptions, loop, session, null);
            evaluations++;
            double loss = Metric(outcome.LegacyMetrics, "projectedBattleHpLost");
            double score = Metric(outcome.LegacyMetrics, "score");
            string text = string.Join(",", order.Select(c => c.Id.Entry));
            if (verbose)
                Console.WriteLine($"[probe] {label,-22} loss={loss,8:0.0} score={score,12:0.0} wall={outcome.WallSeconds,6:0.00}s");
            return new Trial(label, loss, score, outcome.WallSeconds, text);
        }

        // 并行批量评估：只捕获一次根，再把 RootState 的 Draw 切片按候选顺序重排并克隆出独立快照。
        // 若爬山设置了墙钟预算，则把剩余时间交给 CancellationToken：预算到点后未开始的邻居
        // 不再启动、进行中的搜索会被取消（返回 NaN 丢弃，不进入缓存）。
        Trial[] EvaluateBatch(List<(string Label, List<CardModel> Order)> batch, int budgetMilliseconds,
            bool cheap = false)
        {
            double remainingSeconds = double.PositiveInfinity;
            if (climbTimeSeconds > 0 && climbWatch != null)
                remainingSeconds = climbTimeSeconds - climbWatch.Elapsed.TotalSeconds;

            using CancellationTokenSource budgetCts = new();
            if (!double.IsInfinity(remainingSeconds))
            {
                if (remainingSeconds <= 0)
                {
                    Console.WriteLine("[probe] batch skipped: climb time budget already exhausted");
                    return [];
                }
                budgetCts.CancelAfter(TimeSpan.FromSeconds(remainingSeconds));
            }
            CancellationToken token = budgetCts.Token;

            System.Diagnostics.Stopwatch captureWatch = System.Diagnostics.Stopwatch.StartNew();
            Restore(list, original);
            CombatRootSnapshot baseRoot = CombatRootSnapshot.Capture(combat);
            List<(string Label, List<CardModel> Order, CombatRootSnapshot Root)> captured = new(batch.Count);
            foreach ((string label, List<CardModel> order) in batch)
            {
                captured.Add((label, order, CloneRootWithOrder(baseRoot, combat, original, order)));
            }
            Restore(list, original);
            double captureSeconds = captureWatch.Elapsed.TotalSeconds;
            using SemaphoreSlim semaphore = new(Math.Max(1, parallel));

            SolverDisplayNames names = SolverDisplayNames.Capture(combat);
            BattleDamageSnapshot damage = BattleDamageTracker.Observe(combat);
            SolverSettingsSnapshot settings = SolverSettings.Capture();
            SearchPolicySnapshot basePolicy = SolverController.CaptureSearchPolicy(
                settings, combat, includeTurnSetup: false,
                theftPolicy: SolverController.ResolveTheftPolicy(combat));
            SearchPolicySnapshot policy = basePolicy with
            {
                Profile = basePolicy.Profile with { SoftTimeBudgetMilliseconds = budgetMilliseconds },
            };
            if (deterministicNodes > 0)
            {
                policy = policy with
                {
                    DeterministicNodeBudgetEnabled = true,
                    DeterministicBaseTotalNodes = deterministicNodes,
                    DeterministicUnwonExtendTotalNodes = deterministicNodes,
                };
            }
            if (cheap)
            {
                if (cheapBeam > 0)
                {
                    policy = policy with
                    {
                        Profile = policy.Profile with { BeamWidth = cheapBeam },
                    };
                }
                if (cheapDetNodes > 0)
                {
                    policy = policy with
                    {
                        DeterministicNodeBudgetEnabled = true,
                        DeterministicBaseTotalNodes = cheapDetNodes,
                        DeterministicUnwonExtendTotalNodes = cheapDetNodes,
                    };
                }
            }

            Task<(string Label, List<CardModel> Order, double Loss, double Score, double Wall)>[] tasks =
                captured.Select(item => Task.Run(async () =>
                {
                    try
                    {
                        await semaphore.WaitAsync(token);
                    }
                    catch (OperationCanceledException)
                    {
                        return (item.Label, item.Order, double.NaN, double.NaN, 0d);
                    }
                    try
                    {
                        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
                        SolverResult result = HotSearchCoordinator.SolveSingleBeam(
                            item.Root, names, damage, policy, token);
                        return (item.Label, item.Order, (double)result.ProjectedBattleHpLost,
                            Convert.ToDouble(result.BestNode.Score), watch.Elapsed.TotalSeconds);
                    }
                    catch (OperationCanceledException)
                    {
                        return (item.Label, item.Order, double.NaN, double.NaN, 0d);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                })).ToArray();

            Task all = Task.WhenAll(tasks);
            loop.RunUntilCompleted(all, TimeSpan.FromSeconds(900), "parallel-probe");
            List<Trial> completed = [];
            int canceled = 0;
            foreach (var task in tasks)
            {
                var value = task.GetAwaiter().GetResult();
                if (double.IsNaN(value.Loss))
                {
                    canceled++;
                    continue;
                }
                completed.Add(new Trial(
                    value.Label,
                    value.Loss,
                    value.Score,
                    value.Wall,
                    string.Join(",", value.Order.Select(c => c.Id.Entry))));
            }
            Trial[] trials = completed.ToArray();
            evaluations += trials.Length;
            Console.WriteLine($"[probe] batch of {trials.Length}/{captured.Count} with {parallel} threads "
                + $"(canceled={canceled}): capture={captureSeconds:0.00}s "
                + $"total={trials.Sum(t => t.WallSeconds) / Math.Max(1, parallel):0.0}s "
                + $"max={(trials.Length == 0 ? 0 : trials.Max(t => t.WallSeconds)):0.00}s");
            return trials;
        }

        // 1) 原始顺序
        Trial baseline = Evaluate("original", original, options.BudgetMilliseconds, true);
        results.Add(baseline);

        // 2) 完全反转
        List<CardModel> reversed = original.AsEnumerable().Reverse().ToList();
        Trial reversedTrial = Evaluate("reversed", reversed, options.BudgetMilliseconds, true);
        results.Add(reversedTrial);

        if (sanity)
        {
            Trial[] viaClone = EvaluateBatch(
                [("clone-original", original), ("clone-reversed", reversed)],
                options.BudgetMilliseconds);
            Console.WriteLine($"[probe] sanity original: capture={baseline.Loss:0.0} clone={viaClone[0].Loss:0.0}");
            Console.WriteLine($"[probe] sanity reversed: capture={reversedTrial.Loss:0.0} clone={viaClone[1].Loss:0.0}");

            // 对比“活状态捕获”和“克隆根”的 HotRoot 状态逐字段差异
            Restore(list, original);
            CombatRootSnapshot baseForDiff = CombatRootSnapshot.Capture(combat);
            Restore(list, reversed);
            CombatRootSnapshot liveForDiff = CombatRootSnapshot.Capture(combat);
            Restore(list, original);
            CombatRootSnapshot cloneForDiff =
                CloneRootWithOrder(baseForDiff, combat, original, reversed);
            Console.WriteLine($"[probe] state diff (live-reversed vs clone): "
                + DescribeStateDiff(liveForDiff.HotRoot.RootState, cloneForDiff.HotRoot.RootState));
            Console.WriteLine($"[probe] cold same reference: "
                + ReferenceEquals(liveForDiff.HotRoot.RootCold, cloneForDiff.HotRoot.RootCold));
            CombatHotState s1 = liveForDiff.HotRoot.RootState;
            CombatHotState s2 = cloneForDiff.HotRoot.RootState;
            Console.WriteLine($"[probe] draw uids live: {string.Join(",", Enumerable.Range(0, s1.DrawCount)
                .Select(i => s1.Cards[s1.HandCount + i].CardUid))}");
            Console.WriteLine($"[probe] draw uids clone: {string.Join(",", Enumerable.Range(0, s2.DrawCount)
                .Select(i => s2.Cards[s2.HandCount + i].CardUid))}");
            Console.WriteLine($"[probe] card field diff: {DescribeCardDiff(s1, s2)}");
        }

        // 3) 静态启发式：Power 全部提前（模拟"卡手"）
        List<CardModel> powersFirst = original
            .OrderBy(c => c.Type == CardType.Power ? 0 : 1)
            .ToList();
        results.Add(Evaluate("powers-first", powersFirst, options.BudgetMilliseconds, true));

        // 4) 随机排列
        Random rng = new(unchecked((int)salt));
        for (int t = 0; t < trials; t++)
        {
            List<CardModel> shuffled = original.ToList();
            Shuffle(shuffled, rng);
            results.Add(Evaluate($"random#{t + 1}", shuffled, options.BudgetMilliseconds, true));
        }

        // 4.5) 廉价评估的排序校验：同一批随机顺序分别用正式配置和 cheap 配置评估，比较排名一致性
        if (rankCheck > 0)
        {
            Random rankRng = new(unchecked((int)(salt * 31 + 7)));
            List<(string Label, List<CardModel> Order)> rankLabels = [];
            for (int i = 0; i < rankCheck; i++)
            {
                List<CardModel> order = original.ToList();
                Shuffle(order, rankRng);
                rankLabels.Add(($"rank-{i}", order));
            }

            System.Diagnostics.Stopwatch refWatch = System.Diagnostics.Stopwatch.StartNew();
            Trial[] refTrials = EvaluateBatch(rankLabels, evalBudgetMilliseconds);
            double refSeconds = refWatch.Elapsed.TotalSeconds;

            System.Diagnostics.Stopwatch cheapWatch = System.Diagnostics.Stopwatch.StartNew();
            Trial[] cheapTrials = EvaluateBatch(rankLabels, evalBudgetMilliseconds, cheap: true);
            double cheapSeconds = cheapWatch.Elapsed.TotalSeconds;

            Dictionary<string, double> refMap = refTrials.ToDictionary(t => t.Order, t => t.Loss);
            Dictionary<string, double> cheapMap = cheapTrials.ToDictionary(t => t.Order, t => t.Loss);
            List<(double Ref, double Cheap)> pairs = [];
            foreach ((string order, double refLoss) in refMap)
            {
                if (cheapMap.TryGetValue(order, out double cheapLoss)) pairs.Add((refLoss, cheapLoss));
            }

            double spearman = Spearman(
                pairs.Select(p => p.Ref).ToArray(), pairs.Select(p => p.Cheap).ToArray());
            Console.WriteLine($"[probe] rank-check n={pairs.Count} ref={refSeconds:0.00}s cheap={cheapSeconds:0.00}s "
                + $"spearman={spearman:0.000}");
            foreach ((double refLoss, double cheapLoss) in pairs.OrderBy(p => p.Ref))
                Console.WriteLine($"[probe]   ref={refLoss,6:0.0} cheap={cheapLoss,6:0.0}");
        }

        // 5) 爬山：swap 邻域 + 最优改进
        List<CardModel> climbBest = original.ToList();
        double climbBestLoss = baseline.Loss;
        Dictionary<string, double> cache = new(StringComparer.Ordinal)
        {
            [baseline.Order] = baseline.Loss,
        };
        // 粗筛分数（cheap 配置评出来的），只用于排名，绝不当作最终分数。
        Dictionary<string, double> cheapCache = new(StringComparer.Ordinal);

        if (climbSteps > 0)
        {
            List<CardModel> current = climbStart switch
            {
                "reversed" => reversed.ToList(),
                "random" => ShuffledCopy(original, new Random(unchecked((int)salt))),
                _ => original.ToList(),
            };
            double currentLoss = climbStart switch
            {
                "reversed" => results.First(r => r.Label == "reversed").Loss,
                "random" => Evaluate("climb-start", current, options.BudgetMilliseconds, true).Loss,
                _ => baseline.Loss,
            };
            climbBest = current.ToList();
            climbBestLoss = currentLoss;

            climbWatch = System.Diagnostics.Stopwatch.StartNew();

            int restartIndex = 0;
            int stepsSinceRestart = 0;
            Random restartRng = new(unchecked((int)(salt * 7919 + 17)));

            // 从最佳解（或收敛点）跳到随机新起点，继续爬山；时间预算用完则放弃。
            bool TryRestart(out List<CardModel> start, out double startLoss)
            {
                start = original.ToList();
                Shuffle(start, restartRng);
                Trial[] startTrial = EvaluateBatch([($"restart#{restartIndex + 1}-start", start)],
                    evalBudgetMilliseconds);
                if (startTrial.Length == 0)
                {
                    startLoss = double.NaN;
                    return false;
                }
                startLoss = startTrial[0].Loss;
                return true;
            }

            for (int step = 1; step <= climbSteps && evaluations < maxEvaluations; step++)
            {
                if (climbTimeSeconds > 0 && climbWatch.Elapsed.TotalSeconds >= climbTimeSeconds)
                {
                    Console.WriteLine($"[probe] climb time budget {climbTimeSeconds:0.0}s reached at step {step} "
                        + $"(elapsed={climbWatch.Elapsed.TotalSeconds:0.0}s)");
                    break;
                }
                List<CardModel>? bestNeighbor = null;
                double bestNeighborLoss = currentLoss;
                int improvedEvaluations = 0;
                int considered = 0;

                List<(int I, int J)> swaps = [];
                for (int i = 0; i < current.Count; i++)
                    for (int j = i + 1; j < current.Count; j++)
                        swaps.Add((i, j));
                if (sampleSwaps > 0 && sampleSwaps < swaps.Count)
                {
                    Random stepRng = new(unchecked((int)(salt * 1000 + step)));
                    Shuffle(swaps, stepRng);
                    swaps = swaps.GetRange(0, sampleSwaps);
                }

                List<(string Label, List<CardModel> Order, string Key)> candidates = [];
                foreach ((int i, int j) in swaps)
                {
                    List<CardModel> candidate = current.ToList();
                    (candidate[i], candidate[j]) = (candidate[j], candidate[i]);
                    string key = string.Join(",", candidate.Select(c => c.Id.Entry));
                    candidates.Add(($"s{step}-swap{i}_{j}", candidate, key));
                }

                // 只把缓存里没有的邻居送去评估，并且不超出 max-evals。
                int remaining = Math.Max(0, maxEvaluations - evaluations);
                List<(string Label, List<CardModel> Order, string Key)> toEvaluate;

                if (twoStageTopK > 0)
                {
                    // 第一段：粗筛（cheap 配置）。已经有精评分数的不用再粗筛。
                    List<(string Label, List<CardModel> Order, string Key)> toScreen = candidates
                        .Where(c => !cache.ContainsKey(c.Key) && !cheapCache.ContainsKey(c.Key))
                        .Take(remaining)
                        .ToList();
                    if (toScreen.Count > 0)
                    {
                        Trial[] screened = EvaluateBatch(
                            toScreen.Select(m => (m.Label, m.Order)).ToList(), evalBudgetMilliseconds, cheap: true);
                        foreach (Trial trial in screened) cheapCache[trial.Order] = trial.Loss;
                    }

                    // 第二段：按粗筛分数排名，取前 K 名（还没有精评的）做精评。
                    List<(string Label, List<CardModel> Order, string Key)> toRefine = candidates
                        .Select(c => (
                            C: c,
                            HasPrecise: cache.ContainsKey(c.Key),
                            Score: cache.TryGetValue(c.Key, out double precise) ? precise
                                : cheapCache.TryGetValue(c.Key, out double cheap) ? cheap
                                : double.NegativeInfinity))
                        .Where(x => x.HasPrecise || double.IsFinite(x.Score))
                        .OrderByDescending(x => x.Score)
                        .Where(x => !x.HasPrecise)
                        .Take(twoStageTopK)
                        .Take(Math.Max(0, maxEvaluations - evaluations))
                        .Select(x => x.C)
                        .ToList();

                    considered = candidates.Count;
                    improvedEvaluations = toScreen.Count + toRefine.Count;
                    toEvaluate = toRefine;
                }
                else
                {
                    toEvaluate = candidates
                        .Where(c => !cache.ContainsKey(c.Key))
                        .Take(remaining)
                        .ToList();
                    considered = candidates.Count;
                    improvedEvaluations = toEvaluate.Count;
                }

                if (toEvaluate.Count > 0)
                {
                    Trial[] batch = EvaluateBatch(
                        toEvaluate.Select(m => (m.Label, m.Order)).ToList(), evalBudgetMilliseconds);
                    foreach (Trial trial in batch) cache[trial.Order] = trial.Loss;
                }

                foreach ((string _, List<CardModel> candidate, string key) in candidates)
                {
                    if (!cache.TryGetValue(key, out double loss)) continue;
                    if (loss > bestNeighborLoss)
                    {
                        bestNeighborLoss = loss;
                        bestNeighbor = candidate;
                    }
                }

                if (bestNeighbor == null)
                {
                    climbTrace.Add(new ClimbStep(step, currentLoss, currentLoss, improvedEvaluations,
                        considered, false, climbWatch.Elapsed.TotalSeconds));
                    Console.WriteLine($"[probe] climb step {step}: no improving swap (loss={currentLoss:0.0})"
                        + (restartSteps > 0 ? " -> restart" : " -> stop"));

                    if (restartSteps > 0)
                    {
                        if (!TryRestart(out current, out double restartLoss)) break;
                        restartIndex++;
                        stepsSinceRestart = 0;
                        currentLoss = restartLoss;
                        Console.WriteLine($"[probe] restart #{restartIndex}: start loss={currentLoss:0.0} "
                            + $"(elapsed={climbWatch.Elapsed.TotalSeconds:0.0}s)");
                        if (currentLoss > climbBestLoss)
                        {
                            climbBestLoss = currentLoss;
                            climbBest = current.ToList();
                        }
                        continue;
                    }
                    break;
                }

                current = bestNeighbor;
                currentLoss = bestNeighborLoss;
                stepsSinceRestart++;
                climbTrace.Add(new ClimbStep(step, currentLoss, currentLoss, improvedEvaluations, considered, true,
                    climbWatch.Elapsed.TotalSeconds));
                Console.WriteLine($"[probe] climb step {step}: loss={currentLoss:0.0} "
                    + $"(new evals={improvedEvaluations}, elapsed={climbWatch.Elapsed.TotalSeconds:0.0}s)");
                if (currentLoss > climbBestLoss)
                {
                    climbBestLoss = currentLoss;
                    climbBest = current.ToList();
                }

                if (restartSteps > 0 && stepsSinceRestart >= restartSteps)
                {
                    if (!TryRestart(out current, out double restartLoss)) break;
                    restartIndex++;
                    stepsSinceRestart = 0;
                    currentLoss = restartLoss;
                    Console.WriteLine($"[probe] restart #{restartIndex}: start loss={currentLoss:0.0} "
                        + $"(elapsed={climbWatch.Elapsed.TotalSeconds:0.0}s)");
                    if (currentLoss > climbBestLoss)
                    {
                        climbBestLoss = currentLoss;
                        climbBest = current.ToList();
                    }
                }
            }

            Console.WriteLine($"[probe] climb done: evals={evaluations}, best={climbBestLoss:0.0}, "
                + $"wall={climbWatch.Elapsed.TotalSeconds:0.0}s");
        }

        // 6) 用正式预算复核爬山结果
        Trial climbVerify = Evaluate("climb-best (verify)", climbBest, options.BudgetMilliseconds, true);
        results.Add(climbVerify);
        Restore(list, original);

        double[] losses = results.Where(r => r.Label != "climb-best (verify)")
            .Select(r => r.Loss).Where(v => !double.IsNaN(v)).ToArray();
        if (losses.Length == 0)
        {
            Console.Error.WriteLine("[probe] no numeric projectedBattleHpLost reported");
            return 4;
        }

        Array.Sort(losses);
        double mean = losses.Average();
        double std = Math.Sqrt(losses.Select(v => (v - mean) * (v - mean)).Average());
        Trial worst = results.Where(r => !double.IsNaN(r.Loss) && r.Label != "climb-best (verify)")
            .MaxBy(r => r.Loss)!;
        Trial best = results.Where(r => !double.IsNaN(r.Loss) && r.Label != "climb-best (verify)")
            .MinBy(r => r.Loss)!;

        Console.WriteLine();
        Console.WriteLine($"[probe] loss: min={losses[0]:0.0} median={losses[losses.Length / 2]:0.0} max={losses[^1]:0.0} mean={mean:0.0} std={std:0.0}");
        Console.WriteLine($"[probe] worst: {worst.Label} ({worst.Loss:0.0})  best: {best.Label} ({best.Loss:0.0})  spread={worst.Loss - best.Loss:0.0}");
        Console.WriteLine($"[probe] climb-best verified: {climbVerify.Loss:0.0} (baseline {baseline.Loss:0.0}, "
            + $"gain +{climbVerify.Loss - baseline.Loss:0.0})");
        Console.WriteLine($"[probe] worst order: {worst.Order}");

        string reportPath = Path.Combine(options.OutputDirectory, "draw-order-probe.json");
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new
        {
            root = OfflineCombat.DescribeRoot(combat),
            options = new
            {
                options.BudgetMilliseconds,
                options.Profile,
                options.SearchMode,
                options.MaxDegreeOfParallelism,
                scenario = options.Scenario,
                climbSteps,
                climbStart,
                evalBudgetMilliseconds,
                maxEvaluations,
                sampleSwaps,
                parallel,
                deterministicNodes,
                climbTimeSeconds,
                restartSteps,
                rankCheck,
                twoStageTopK,
                cheapBeam,
                cheapDetNodes,
                evaluations,
            },
            drawPile = original.Select(c => c.Id.Entry).ToArray(),
            originalOrder = string.Join(",", original.Select(c => c.Id.Entry)),
            stats = new { min = losses[0], median = losses[losses.Length / 2], max = losses[^1], mean, std },
            climb = new
            {
                best = climbBestLoss,
                verified = climbVerify.Loss,
                order = climbVerify.Order,
                trace = climbTrace,
            },
            trials = results,
        }, Json));
        Console.WriteLine($"[probe] report -> {reportPath}");
        return 0;
    }

    private sealed record ClimbStep(
        int Step,
        double Loss,
        double PreviousLoss,
        int EvaluatedInStep,
        int Considered,
        bool Improved,
        double ElapsedSeconds);

    /// <summary>
    /// 从一次捕获的根克隆出“抽牌堆被重排”的独立根：直接拷贝 HotRootBundle.RootState 并按顺序
    /// 重排 [HandCount, HandCount+DrawCount) 切片，其余字段与冷侧数据都按 uid 索引，不受位置影响。
    /// 同时把卡牌 uid 按真捕获（BuildFromLive 从 1 起按 [Hand|Draw|Discard|Exhaust|Play] 顺序编号）
    /// 的规范重新编号，并同步更新所有 uid 引用，保证克隆状态与“把同一顺序写回 live 再捕获”逐字节一致。
    /// </summary>
    private static CombatRootSnapshot CloneRootWithOrder(
        CombatRootSnapshot baseRoot,
        CombatState combat,
        List<CardModel> baseOrder,
        List<CardModel> newOrder)
    {
        CombatHotState state = baseRoot.HotRoot.RootState;
        int drawStart = state.HandCount;
        int drawCount = state.DrawCount;

        // 新顺序第 i 位 → 真捕获里该位的 uid（Hand 占 1..drawStart，Draw 从 drawStart+1 起）
        Dictionary<ushort, ushort> uidMap = [];
        HotCard[] cards = new HotCard[drawCount];
        for (int i = 0; i < drawCount; i++)
        {
            int src = baseOrder.FindIndex(card => ReferenceEquals(card, newOrder[i]));
            if (src < 0)
                throw new InvalidOperationException("clone root: card of new order not found in base order");
            HotCard card = state.Cards[drawStart + src];
            ushort oldUid = card.CardUid;
            ushort newUid = (ushort)(drawStart + 1 + i);
            uidMap[oldUid] = newUid;
            card.CardUid = newUid;
            cards[i] = card;
        }
        for (int i = 0; i < drawCount; i++) state.Cards[drawStart + i] = cards[i];

        // 同步所有引用旧 uid 的位置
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
        {
            cold = RemapColdSidecar(cold, uidMap);
        }

        HotRootBundle bundle = baseRoot.HotRoot with { RootState = state, RootCold = cold };
        CapturedHotRoot prebuilt = new(bundle, baseRoot.ContinuationStamp, 0d);
        return CombatRootSnapshot.Capture(combat, prebuiltRoot: prebuilt);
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

    private static double[] Ranks(double[] values)
    {
        var sorted = values.Select((v, i) => (V: v, I: i)).OrderBy(p => p.V).ToArray();
        double[] ranks = new double[values.Length];
        int k = 0;
        while (k < sorted.Length)
        {
            int j = k;
            while (j + 1 < sorted.Length && sorted[j + 1].V == sorted[k].V) j++;
            double rank = (k + j) / 2.0 + 1;
            for (int m = k; m <= j; m++) ranks[sorted[m].I] = rank;
            k = j + 1;
        }
        return ranks;
    }

    private static double Spearman(double[] a, double[] b)
    {
        if (a.Length != b.Length || a.Length < 2) return double.NaN;
        double[] ra = Ranks(a);
        double[] rb = Ranks(b);
        double ma = ra.Average();
        double mb = rb.Average();
        double num = 0, da = 0, db = 0;
        for (int i = 0; i < ra.Length; i++)
        {
            num += (ra[i] - ma) * (rb[i] - mb);
            da += (ra[i] - ma) * (ra[i] - ma);
            db += (rb[i] - mb) * (rb[i] - mb);
        }
        return da * db <= 0 ? double.NaN : num / Math.Sqrt(da * db);
    }

    private static double Metric(Dictionary<string, object?> metrics, string key)    {
        try
        {
            if (metrics.TryGetValue(key, out object? value) && value != null)
                return Convert.ToDouble(value);
        }
        catch
        {
            // ignore
        }
        return double.NaN;
    }

    private static void Restore(List<CardModel> target, List<CardModel> order)
    {
        for (int i = 0; i < target.Count; i++) target[i] = order[i];
    }

    private static List<CardModel> ShuffledCopy(List<CardModel> source, Random rng)
    {
        List<CardModel> copy = source.ToList();
        Shuffle(copy, rng);
        return copy;
    }

    private static void Shuffle<T>(List<T> items, Random rng)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static byte[] StateBytes(CombatHotState state)
    {
        ReadOnlySpan<byte> span = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref state, 1));
        return span.ToArray();
    }

    private static string DescribeStateDiff(CombatHotState a, CombatHotState b)
    {
        byte[] ba = StateBytes(a);
        byte[] bb = StateBytes(b);
        if (ba.Length != bb.Length)
            return $"size differs: {ba.Length} vs {bb.Length}";

        List<(string Name, int Offset, int Size)> fields = [];
        foreach (FieldInfo field in typeof(CombatHotState).GetFields(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            try
            {
                fields.Add((field.Name, (int)Marshal.OffsetOf<CombatHotState>(field.Name),
                    Marshal.SizeOf(field.FieldType)));
            }
            catch
            {
                // ignore unmeasurable fields
            }
        }

        List<string> changed = [];
        foreach ((string name, int offset, int size) in fields)
        {
            int changedBytes = 0;
            for (int i = offset; i < Math.Min(offset + size, ba.Length); i++)
                if (ba[i] != bb[i]) changedBytes++;
            if (changedBytes > 0) changed.Add($"{name}:{changedBytes}B");
        }
        return changed.Count == 0 ? "identical" : string.Join(", ", changed);
    }

    private static byte[] CardBytes(HotCard card)
    {
        ReadOnlySpan<byte> span = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref card, 1));
        return span.ToArray();
    }

    private static string DescribeCardDiff(CombatHotState a, CombatHotState b)
    {
        int count = a.TotalCardCount;
        List<(string Name, int Offset, int Size)> fields = [];
        foreach (FieldInfo field in typeof(HotCard).GetFields(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            try
            {
                fields.Add((field.Name, (int)Marshal.OffsetOf<HotCard>(field.Name),
                    Marshal.SizeOf(field.FieldType)));
            }
            catch
            {
                // ignore unmeasurable fields
            }
        }

        List<string> parts = [];
        for (int i = 0; i < count; i++)
        {
            HotCard ca = a.Cards[i];
            HotCard cb = b.Cards[i];
            byte[] ba = CardBytes(ca);
            byte[] bb = CardBytes(cb);
            if (ba.AsSpan().SequenceEqual(bb)) continue;
            List<string> changed = [];
            foreach ((string name, int offset, int size) in fields)
            {
                for (int k = offset; k < Math.Min(offset + size, ba.Length); k++)
                {
                    if (ba[k] != bb[k])
                    {
                        changed.Add(name);
                        break;
                    }
                }
            }
            parts.Add($"i{i}(uid {ca.CardUid}):[{string.Join("/", changed)}]");
        }
        return parts.Count == 0 ? "none" : string.Join("; ", parts);
    }

    private static List<CardModel>? FindLiveCardList(CardPile pile)
    {
        foreach (FieldInfo field in typeof(CardPile).GetFields(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            object? value;
            try { value = field.GetValue(pile); }
            catch { continue; }
            if (value is List<CardModel> list) return list;
        }
        return null;
    }
}
