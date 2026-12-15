# TheBestTimeline

> 《杀戮尖塔 2》的"最坏抽牌顺序"模组：基于 CombatSolver 战斗求解器，在抽牌 / 换牌时自动把抽牌顺序导向**战损最大**的方向。
>
> 模组显示名：**TheBestTimeline**（内部 id 仍为 `CombatSolver`，因为它是 CombatSolver 的定制分支）
>
> 适用版本：Slay the Spire 2 **v0.115.0**（Steam / Windows x64）

---

## 是什么

正常游戏里，抽牌是随机的；这个模组把"运气"变成对手——**尽可能让玩家抽到最糟的牌序**。

它复用 CombatSolver 的战斗求解器（精确战斗模拟 + 束搜索）作为"玩家会怎么打"的评估器，
反向搜索一个让**求解器预测战损最大**的抽牌顺序，并把它写回当前抽牌堆。

- **粗筛（即时）**：每次抽牌 / 洗牌时，按一套基于敌人意图的快速规则选牌（模仿 GoodLuck 模组思路并针对群怪修正），不用等求解器；
- **精排（后台）**：进入玩家回合的 Play 阶段后，后台用求解器对当前抽牌堆做"最坏顺序"搜索，算完写回抽牌堆；
- **洗牌后重来**：检测到抽牌堆被洗牌打乱，就重新粗筛 / 重新精排。

全过程只改抽牌顺序，不改牌面、不改规则、不改存档。

---

## 功能细节

### 1. 抽牌粗筛（`WorstOrderDrawPatch` / `WorstOrderShufflePatch`）

抽牌那一刻（以及洗牌后）按敌人意图决定优先抽什么牌：

| 回合性质 | 优先抽的牌 |
|---|---|
| 攻击回合 | `Attack` / `Status` / `Curse` / Event 稀有度（"非防御牌"，让玩家挡不住） |
| 非攻击回合 | 真正给格挡的防御牌（`CardModel.GainsBlock`）（"浪费玩家回合"） |
| 意图不明 / 分歧 | 无偏好（只有 `Power` 永远垫底） |

**攻击回合判定（`TurnAttackSignal`）**：
- 全部存活敌人攻击 → 攻击回合
- 全部不攻击 → 非攻击回合
- 攻击者 < 一半（少数攻击）→ 非攻击回合（例如 4 只怪里只有 1 只攻击 5 点）
- 攻击者 > 一半（多数攻击）→ 攻击回合
- 正好一半 / 意图未知 → 该回合无法判定，**往后看 1~2 回合**（沿怪物意图状态机预判，不消耗游戏 RNG；随机分支按当前权重取最大，条件分支按条件求值）
- 都不确定 → 无偏好

### 2. 求解器精排（`WorstOrderAnalyzer`）

在玩家回合进入 `Play` 阶段（手牌发完、行动队列空闲）后后台运行：

1. **基线评估**（当前顺序）
2. **顶牌探测**：每种不同的牌放顶各评一次（cheap 搜索）→ "最坏顶牌"排名（替代静态牌型偏好）
3. **种子**：斩杀窗口（能斩杀时先给非伤害牌）、探测排名、完全反转
4. **前缀束搜索**：`BeamWidth=4`、`BeamDepth=5`、`BeamBranch=12`（cheap 评估）
5. **爬山**：邻域 = swap + insert；候选 >72 时按位置权重 `1/(p+1)` 加权采样；每步 cheap 粗筛 → TopK=8 精评；受 5 s 墙钟预算约束
6. **精算复核**：取 5 个候选，用与求解器面板相同的 `HotSearchCoordinator.Solve`（6 s 上限）复核
7. **写回抽牌堆**：把最坏顺序写回 live 抽牌堆（只重排牌序）

**指标**：`ProjectedBattleHpLost`（预测战损）最大为主；同战损时"死亡"更糟；再同才用求解器 `Score`（越低越糟）细分。
**cheap 搜索**：`SolveSingleBeam` + 确定性节点预算 20000 + beam 24。

### 3. 洗牌后自动重算（`WorstOrderRuntime`）

- 每个玩家回合 Play 阶段都会检查：上次写回的抽牌堆顺序是否仍是当前抽牌堆的有序子序列（即还没被洗乱）；
- 是 → 跳过；否（发生洗牌 / 牌堆被改）→ 重新粗筛 + 重新求解 + 写回。

### 4. 输出与状态

- 面板（求解器面板与最坏顺序 HUD）**默认全部隐藏**，不遮挡画面；
- 结果写到 `%APPDATA%\SlayTheSpire2\worst-order.json`（基线/最坏战损、最坏顺序、评估次数、耗时等）；
- 运行日志：`%APPDATA%\SlayTheSpire2\logs\CombatSolver\<会话>\*.jsonl` 中的 `[WorstOrder]` 行
  （`lookahead s0=… s1=… s2=…`、`apply[cheap|final]=ok` 等）。

---

## 安装

### 方式 A：用 release 压缩包（推荐）

下载 [`release/TheBestTimeline-v1.1.1.zip`](release/TheBestTimeline-v1.1.1.zip)，解压后把里面的 `mods` 文件夹
合并进游戏根目录（与 `SlayTheSpire2.exe` 同级）：

```
<游戏>\mods\CombatSolver\CombatSolver.dll
<游戏>\mods\CombatSolver\CombatSolver.json
<游戏>\mods\STS2-RitsuLib\...          （依赖，已随包附带）
```

启动游戏 → 设置 → Mods，确认 **TheBestTimeline**（内部 id `CombatSolver`）与 **STS2-RitsuLib** 已启用；
提示重启就重启。

### 方式 B：手动

需要：
- 游戏 **v0.115.0**（Windows x64）
- [STS2-RitsuLib](https://github.com/BAKAOLC/STS2-RitsuLib) **0.6.22**（或其 `compat/0.114.0` 版本）
- 本仓库 `src/` 编译出的 `CombatSolver.dll` + `CombatSolver.json`，放进 `<游戏>\mods\CombatSolver\`

### 注意

- ⚠️ **GoodLuck 模组必须禁用 / 取消订阅**：两者都 transpile `CardPileCmd.DrawInternal`，同时启用会冲突。
- 其它改战斗语义的 mod（修改器、自定义角色等）可能影响求解器模拟结果，不保证效果。
- 游戏更新到其它版本后需要匹配的构建（当前仅 `v0.115.0`）。

---

## 兼容性与已知限制

- 求解器是启发式的，不是全局最优；"最坏顺序"是求解器口径下的最坏，强复核可能把战损估计小幅修正；
- 精排只作用于**当前抽牌堆**；初始手牌与刚洗牌后的抽牌由粗筛即时决定（之后 Play 阶段再精排剩余牌堆）；
- 粗筛是手写规则（意图→牌型），不是求解器；意图状态机遇到无法预判的分支时会退化为无偏好；
- 克隆根/uid 规范化后与真捕获存在少量差异（已接受），但可能造成 ±几 HP 的评估噪声；
- 与求解器自身同源（代码在 CombatSolver 内）；把求解器面板关闭（"求解器: 开"）后最坏顺序功能仍会运行；
- 只改抽牌顺序，不修改存档 / 规则 / RNG 状态（预判不消耗 RNG）。

算法细节见 [`docs/worst-order/算法-最坏抽牌顺序.md`](docs/worst-order/算法-最坏抽牌顺序.md)，
实测数据与迭代记录见 [`docs/worst-order/探针结果-最坏抽牌顺序.md`](docs/worst-order/探针结果-最坏抽牌顺序.md)。

---

## 仓库结构

| 路径 | 内容 |
|---|---|
| `src/` | 模组源码（在 CombatSolver 基础上新增 `src/WorstOrder/` 等） |
| `src/WorstOrder/WorstOrderRuntime.cs` | 每回合触发 / 保存应用状态 / 写回抽牌堆 / HUD（默认隐藏） |
| `src/WorstOrder/WorstOrderAnalysis.cs` | 求解器搜索（顶牌探测、束搜索、爬山、复核） |
| `src/WorstOrder/WorstOrderShufflePatch.cs` | 洗牌后粗筛排序 + 意图预判（含群怪修正） |
| `src/WorstOrder/WorstOrderDrawPatch.cs` | 抽牌时选牌（transpile `CardPileCmd.DrawInternal`） |
| `release/` | 可直接安装的压缩包（含 RitsuLib 依赖） |
| `docs/worst-order/` | 算法说明与实测记录（中文） |
| `docs/`、`tools/` | 上游 CombatSolver 的文档与开发工具（原样保留） |
| `README_CombatSolver.md` | 上游 CombatSolver 原版 README |

## 从源码构建

依赖：.NET 9 SDK、游戏参考 DLL（`sts2.dll`、`0Harmony.dll`、`GodotSharp.dll`）、
[STS2-RitsuLib](https://github.com/BAKAOLC/STS2-RitsuLib) 的 `compat/0.114.0` 引用。

```powershell
dotnet build CombatSolver.csproj -c Release -m:2 -p:CopyModOnBuild=false `
  -p:SteamRoot="<Steam 根目录>" `
  -p:RitsuWorkshopRoot="<RitsuLib 目录>" `
  -p:RitsuLibReferenceTarget=0.114.0
```

产物在 `.godot/mono/temp/bin/Release/CombatSolver.dll`（mod 的 id 仍为 `CombatSolver`）。

---

## 致谢与许可

- [Torch1230/CombatSolver](https://github.com/Torch1230/CombatSolver)（MIT）：战斗求解器与模拟内核，本项目基于其源码（`src/` 中的大片内容为其原样）。
- [BAKAOLC/STS2-RitsuLib](https://github.com/BAKAOLC/STS2-RitsuLib)：模组框架依赖。
- GoodLuck 模组的"意图→牌型"思路给了粗筛规则启发。
- 许可：[MIT](LICENSE)（见 `LICENSE` 与 `THIRD_PARTY_NOTICES.md`）。
