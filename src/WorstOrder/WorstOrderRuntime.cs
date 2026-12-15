using System.Reflection;
using System.Text;
using System.Text.Json;
using CombatSolver.HotSearch;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using Godot;

namespace CombatSolver.WorstOrder;

/// <summary>
/// 最坏抽牌顺序探针的 mod 接入点：
/// - 每个玩家回合进入 Play 阶段后，若当前抽牌堆已不是上次应用顺序的（有序）子序列（例如发生了洗牌），
///   后台重算一次最坏顺序；
/// - 首次分析会把"当前手牌 + 抽牌堆"当作一个整体排序（IncludeHand），用 CardPileCmd.Add
///   换手牌、并重排抽牌堆；
/// - 结果写 worst-order.json + 日志，并在屏幕角落显示只读面板。
/// </summary>
internal static class WorstOrderRuntime
{
    private static readonly object Gate = new();
    private static bool _running;
    private static CombatState? _lastAppliedState;
    private static string[]? _lastAppliedDraw;

    public static void OnPlayerTurnStarted(CombatState state)
    {
        try
        {
            if (state.CurrentSide != CombatSide.Player)
                return;
            lock (Gate)
            {
                if (_running)
                    return;
                _running = true;
            }
            TaskHelper.RunSafely(RunAsync(state));
        }
        catch (Exception error)
        {
            lock (Gate)
            {
                _running = false;
            }
            Entry.Logger?.Info($"[WorstOrder] start failed: {error.GetType().Name}: {error.Message}");
        }
    }

    private static async Task RunAsync(CombatState state)
    {
        try
        {
            NGame? host = NGame.Instance;
            if (host == null)
                return;

            // 等到手牌发完、行动队列空闲的 Play 阶段再捕获（与自动搜索同一套等待口径）
            for (int frame = 0; frame < 180; frame++)
            {
                await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
                if (frame >= 2 && LocalContext.GetMe(state)?.PlayerCombatState?.Phase == PlayerTurnPhase.Play)
                    break;
            }
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
            if (!ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state))
                return;
            if (LocalContext.GetMe(state)?.PlayerCombatState?.Phase != PlayerTurnPhase.Play)
                return;

            PlayerCombatState? pcs = LocalContext.GetMe(state)?.PlayerCombatState;
            if (pcs == null)
                return;
            List<CardModel>? liveDraw = FindLiveCardList(pcs.DrawPile);
            if (liveDraw == null || liveDraw.Count == 0)
                return;

            // 上次应用的最坏顺序是否还生效（当前抽牌堆是它的有序子序列）？
            // - 是：正常抽牌中，不用重算；
            // - 否：发生了洗牌 / 换过牌 → 重新分析。
            if (ReferenceEquals(_lastAppliedState, state) && _lastAppliedDraw != null)
            {
                string[] currentDraw = liveDraw.Select(card => card.Id.Entry).ToArray();
                if (IsOrderedSubsequence(currentDraw, _lastAppliedDraw))
                    return;
            }

            // 主线程捕获
            CombatRootSnapshot root = CombatRootSnapshot.Capture(state);
            SolverDisplayNames names = SolverDisplayNames.Capture(state);
            BattleDamageSnapshot damage = BattleDamageTracker.Observe(state);
            SolverSettingsSnapshot settings = SolverSettings.Capture();
            SearchPolicySnapshot policy = SolverController.CaptureSearchPolicy(
                settings, state, includeTurnSetup: false,
                theftPolicy: SolverController.ResolveTheftPolicy(state));

            WorstOrderOptions options = new(
                TopK: 8,
                CheapBeamWidth: 24,
                DeterministicNodes: 20_000,
                Parallelism: Math.Clamp(System.Environment.ProcessorCount - 2, 2, 16),
                ClimbSeconds: 5.0,
                MaxSteps: 20,
                SampleSwaps: 0,
                IncludeHand: false);

            // cheap 搜索一结束就先把结果应用（否则 5~20 s 后玩家已经动过手，手牌就换不成了）。
            WorstOrderResult? cheapResult = null;
            WorstOrderResult result = await Task.Run(() => WorstOrderAnalyzer.Run(
                root, names, damage, policy, options,
                cancellationToken: default,
                onCheapComplete: provisional =>
                {
                    cheapResult = provisional;
                    Callable.From(async () =>
                    {
                        await ApplyAndShowAsync(state, provisional, "cheap");
                    }).CallDeferred();
                }));

            string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
            string path = Path.Combine(OS.GetUserDataDir(), "worst-order.json");
            File.WriteAllText(path, json);
            Entry.Logger?.Info(
                $"[WorstOrder] baseline={result.BaselineLoss}{(result.BaselineDefeat ? "D" : "")} " +
                $"worst={result.WorstLoss}{(result.WorstDefeat ? "D" : "")} steps={result.Steps} " +
                $"evals={result.Evaluations} elapsed={result.ElapsedSeconds:0.00}s draw={result.DrawCount} " +
                $"hand={result.HandCount} worstOrder=[{string.Join(",", result.WorstCards)}]");

            // 复核结束后再应用/刷新一次（如果复核选了别的顺序，会用"按名次重排"的降级路径更新牌堆）
            Callable.From(async () =>
            {
                await ApplyAndShowAsync(state, result, "final");
            }).CallDeferred();
        }
        catch (Exception error)
        {
            Entry.Logger?.Info($"[WorstOrder] failed: {error.GetType().Name}: {error.Message}");
        }
        finally
        {
            lock (Gate)
            {
                _running = false;
            }
        }
    }

    private static async Task ApplyAndShowAsync(CombatState state, WorstOrderResult result, string stage)
    {
        string text = BuildHudText(result);
        try
        {
            bool applied = await TryApplyWorstOrderAsync(state, result);
            Entry.Logger?.Info($"[WorstOrder] apply[{stage}]={(applied ? "ok" : "skipped")}");
            text += applied
                ? $"\n已应用（{stage}）：抽牌堆/手牌已按最坏顺序重排"
                : $"\n未应用（{stage}）：抽牌堆已变化或无抽牌堆";
        }
        catch (Exception error)
        {
            Entry.Logger?.Info($"[WorstOrder] apply[{stage}] failed: {error.GetType().Name}: {error.Message}");
            text += $"\n应用失败（{stage}）";
        }

        NGame? host = NGame.Instance;
        if (host != null)
            WorstOrderHud.Show(host, text);
    }

    private static void RememberApplied(CombatState state, List<CardModel> drawList)
    {
        _lastAppliedState = state;
        _lastAppliedDraw = drawList.Select(card => card.Id.Entry).ToArray();
    }

    /// <summary>
    /// 把计算出的最坏顺序写回 live 手牌/抽牌堆（只重排/换牌，不改牌本身）。
    /// - IncludeHand 且"手牌+抽牌堆"仍与捕获时逐张一致：按 WorstPerm 重排整段——
    ///   需要换手牌时用 CardPileCmd.Add 在 手牌↔抽牌堆 之间移动牌（走游戏自己的流程/UI），
    ///   再把抽牌堆排成目标顺序；
    /// - 否则（分析期间玩家已行动/牌堆已变化）：退化为按 WorstCards 名次对当前抽牌堆稳定重排。
    /// </summary>
    private static async Task<bool> TryApplyWorstOrderAsync(CombatState state, WorstOrderResult result)
    {
        try
        {
            if (!ReferenceEquals(CombatManager.Instance.DebugOnlyGetState(), state))
                return false;
            Player? player = LocalContext.GetMe(state);
            PlayerCombatState? pcs = player?.PlayerCombatState;
            if (pcs == null)
                return false;
            List<CardModel>? drawList = FindLiveCardList(pcs.DrawPile);
            if (drawList == null)
                return false;

            if (result.IncludesHand && result.HandCount > 0)
            {
                List<CardModel>? handList = FindLiveCardList(pcs.Hand);
                if (handList != null && handList.Count + drawList.Count == result.BaseCards.Length)
                {
                    string[] combinedNow = new string[handList.Count + drawList.Count];
                    int cursor = 0;
                    foreach (CardModel card in handList) combinedNow[cursor++] = card.Id.Entry;
                    foreach (CardModel card in drawList) combinedNow[cursor++] = card.Id.Entry;
                    if (combinedNow.AsSpan().SequenceEqual(result.BaseCards)
                        && await ApplyCombinedOrderAsync(handList, drawList, result))
                    {
                        RememberApplied(state, drawList);
                        return true;
                    }
                }
                // 手牌或牌堆已经变了：继续走下面"只重排抽牌堆"的降级路径
            }

            if (drawList.Count == 0)
                return false;

            int count = drawList.Count;
            bool identical = count == result.BaseCards.Length;
            for (int i = 0; identical && i < count; i++)
            {
                if (!string.Equals(drawList[i].Id.Entry, result.BaseCards[i], StringComparison.Ordinal))
                    identical = false;
            }

            if (identical)
            {
                CardModel[] copy = drawList.ToArray();
                for (int i = 0; i < count; i++)
                    drawList[i] = copy[result.WorstPerm[i]];
                RememberApplied(state, drawList);
                return true;
            }

            // 抽牌堆已变化：按 WorstCards 名次稳定重排
            Dictionary<string, Queue<int>> ranks = new(StringComparer.Ordinal);
            for (int i = 0; i < result.WorstCards.Length; i++)
            {
                string entry = result.WorstCards[i];
                if (!ranks.TryGetValue(entry, out Queue<int>? queue))
                    ranks[entry] = queue = new Queue<int>();
                queue.Enqueue(i);
            }
            List<(int Rank, CardModel Card)> ordered = new(count);
            for (int i = 0; i < count; i++)
            {
                CardModel card = drawList[i];
                int rank = ranks.TryGetValue(card.Id.Entry, out Queue<int>? queue) && queue.Count > 0
                    ? queue.Dequeue()
                    : int.MaxValue;
                ordered.Add((rank, card));
            }
            List<CardModel> reordered = ordered
                .Select((item, index) => (item.Rank, Index: index, item.Card))
                .OrderBy(item => item.Rank)
                .ThenBy(item => item.Index)
                .Select(item => item.Card)
                .ToList();
            for (int i = 0; i < count; i++)
                drawList[i] = reordered[i];
            RememberApplied(state, drawList);
            return true;
        }
        catch (Exception error)
        {
            Entry.Logger?.Info($"[WorstOrder] apply failed: {error.GetType().Name}: {error.Message}");
            return false;
        }
    }

    private static async Task<bool> ApplyCombinedOrderAsync(
        List<CardModel> handList, List<CardModel> drawList, WorstOrderResult result)
    {
        CardModel[] combined = new CardModel[handList.Count + drawList.Count];
        int cursor = 0;
        foreach (CardModel card in handList) combined[cursor++] = card;
        foreach (CardModel card in drawList) combined[cursor++] = card;

        CardModel[] reordered = new CardModel[combined.Length];
        for (int i = 0; i < reordered.Length; i++)
            reordered[i] = combined[result.WorstPerm[i]];

        int handCount = result.HandCount;
        HashSet<CardModel> desiredHand = new(reordered.Take(handCount), ReferenceEqualityComparer.Instance);

        List<CardModel> handToDraw = handList.Where(card => !desiredHand.Contains(card)).ToList();
        List<CardModel> drawToHand = drawList.Where(card => desiredHand.Contains(card)).ToList();

        foreach (CardModel card in handToDraw)
            await CardPileCmd.Add(card, PileType.Draw, CardPilePosition.Bottom, null, false);
        foreach (CardModel card in drawToHand)
            await CardPileCmd.Add(card, PileType.Hand, CardPilePosition.Top, null, false);

        // 把 live 抽牌堆重排成目标尾部顺序（CardPileCmd.Add 之后 drawList 仍是同一 List 对象）
        List<CardModel> desiredDraw = reordered.Skip(handCount).ToList();
        Dictionary<CardModel, int> positions = new(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < desiredDraw.Count; i++) positions[desiredDraw[i]] = i;
        List<CardModel> sorted = drawList
            .Select((card, index) => (card, index, pos: positions.TryGetValue(card, out int p) ? p : int.MaxValue))
            .OrderBy(item => item.pos)
            .ThenBy(item => item.index)
            .Select(item => item.card)
            .ToList();
        for (int i = 0; i < drawList.Count; i++)
            drawList[i] = sorted[i];
        return true;
    }

    /// <summary>抽牌时用：当前抽牌堆是否仍由求解器排好的最坏顺序（有序子序列）控制。</summary>
    internal static bool IsDrawPileSolverOrdered(ICombatState state, Player? owner)
    {
        try
        {
            if (!ReferenceEquals(_lastAppliedState, state) || _lastAppliedDraw == null)
                return false;
            PlayerCombatState? pcs = owner?.PlayerCombatState;
            if (pcs == null)
                return false;
            List<CardModel>? drawList = FindLiveCardList(pcs.DrawPile);
            if (drawList == null)
                return false;
            string[] current = drawList.Select(card => card.Id.Entry).ToArray();
            return IsOrderedSubsequence(current, _lastAppliedDraw);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsOrderedSubsequence(string[] current, string[] reference)
    {
        if (current.Length > reference.Length)
            return false;
        int j = 0;
        for (int i = 0; i < reference.Length && j < current.Length; i++)
        {
            if (string.Equals(reference[i], current[j], StringComparison.Ordinal))
                j++;
        }
        return j == current.Length;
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

    private static string BuildHudText(WorstOrderResult result)
    {
        StringBuilder sb = new();
        sb.AppendLine($"最坏抽牌顺序 · {result.ElapsedSeconds:0.0}s · {result.Steps} 步 / {result.Evaluations} 次评估");
        sb.AppendLine(result.Summary + (result.Verified ? "（复核）" : "（近似）"));
        sb.Append("顺序: ");
        sb.Append(string.Join(" → ", result.WorstCards));
        return sb.ToString();
    }

    private static string Describe(int loss, bool defeat) => defeat ? $"死亡({loss})" : $"{loss} HP";
}

/// <summary>只读 HUD：可拖动（拖标题行）/ 可收起（标题右侧按钮）的最坏抽牌顺序面板。</summary>
internal static class WorstOrderHud
{
    private static CanvasLayer? _layer;
    private static PanelContainer? _panel;
    private static Label? _title;
    private static Label? _label;
    private static Button? _collapseButton;
    private static bool _collapsed;
    private static bool _dragging;
    private static string _lastText = "";

    /// <summary>按要求隐藏最坏抽牌顺序面板；改成 true 即可恢复显示。</summary>
    private static readonly bool PanelEnabled = false;

    public static void Show(Node host, string text)
    {
        if (!PanelEnabled)
            return;
        _lastText = text;
        if (_layer == null || !GodotObject.IsInstanceValid(_layer) || _panel == null
            || _label == null || _title == null || _collapseButton == null)
            Create(host);
        Refresh();
        _layer!.Visible = true;
    }

    private static void Refresh()
    {
        if (_panel == null || _label == null || _collapseButton == null) return;
        _label.Text = _lastText;
        _label.Visible = !_collapsed;
        _collapseButton.Text = _collapsed ? "展开" : "收起";
        _panel.CustomMinimumSize = new Vector2(_collapsed ? 260 : 560, 0);
    }

    private static void Create(Node host)
    {
        _layer = new CanvasLayer { Name = "WorstOrderHud", Layer = 130 };
        host.AddChild(_layer);

        _panel = new PanelContainer
        {
            Name = "WorstOrderPanel",
            Position = new Vector2(16, 16),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(560, 0),
        };
        _panel.AddThemeStyleboxOverride("panel", SolverUiTokens.CreateBox(
            new Color(0.07f, 0.08f, 0.10f, 0.92f),
            new Color(0.55f, 0.65f, 0.80f, 0.85f),
            SolverUiTokens.Radius.Large,
            SolverUiTokens.Spacing.Md,
            SolverUiTokens.Spacing.Md,
            shadow: true));
        _layer.AddChild(_panel);

        VBoxContainer root = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        _panel.AddChild(root);

        HBoxContainer header = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        root.AddChild(header);

        _title = new Label
        {
            Text = "最坏抽牌顺序（拖动移动 / 右侧收起）",
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.Move,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _title.AddThemeFontSizeOverride("font_size", 13);
        _title.GuiInput += OnHeaderGuiInput;
        header.AddChild(_title);

        _collapseButton = new Button
        {
            Text = "收起",
            Flat = true,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _collapseButton.AddThemeFontSizeOverride("font_size", 13);
        _collapseButton.Pressed += () =>
        {
            _collapsed = !_collapsed;
            Refresh();
        };
        header.AddChild(_collapseButton);

        _label = new Label
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(540, 0),
        };
        _label.AddThemeFontSizeOverride("font_size", 14);
        root.AddChild(_label);
    }

    private static void OnHeaderGuiInput(InputEvent @event)
    {
        if (_panel == null) return;
        switch (@event)
        {
            case InputEventMouseButton button when button.ButtonIndex == MouseButton.Left:
                _dragging = button.Pressed;
                break;
            case InputEventMouseMotion motion when _dragging:
                _panel.Position += motion.Relative;
                break;
        }
    }
}
