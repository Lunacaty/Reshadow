# 后台对战与自动构筑

从 `game` 目录运行。编译需要 .NET 10 SDK，工具目标为 .NET 9。对局直接调用项目的结算内核，可以在没有 Godot 客户端的机器上运行。

## 浏览器实验台

```powershell
dotnet run --project tools/decksearch -c Release -- --web
```

打开 [本地实验台](http://127.0.0.1:3876/)。可在 `--web` 后指定端口。实验台只监听本机，运行所需的 ASP.NET Core 9 运行时随 .NET 9 SDK 安装。关闭网页后搜索继续运行，关闭服务会停止当前搜索。每个服务同时运行一个搜索任务，由任务内的多个线程并行对局。

- **实验台**支持一代和官方标准卡池、独立 AI 分组、卡名搜索、核心投入与搜索预算。应用快速配置可以小规模验证流程。
- **运行记录**显示各阶段实际完成局数、结算异常、日志与停止按钮。草稿保存在浏览器，任务与结果保存在 `game/.decksearch-runs`，可从历史任务恢复配置。
- **结果分析**显示各组排名、复验区间、逐对手成绩、不同入围构筑的卡位差异，以及各轮初筛趋势。可以下载完整 JSON。
- **对局回放**记录最终复验中的一局公开局面，优先选择不同组对战，支持按决策步进和自动播放。

## 命令行入口

```powershell
dotnet run --project tools/decksearch -c Release -- tools/decksearch/example.sv1.json
dotnet run --project tools/decksearch -c Release -- tools/decksearch/example.json
dotnet run --project tools/decksearch -c Release -- --self-test
```

上面依次试跑一代卡池、官方标准卡池与自动测试。搜索的第二个参数可指定结果路径。省略时写入配置旁边的 `*.result.json`，方便同一配置反复试跑。

## 给各个 AI 设定不同的构筑范围

复制示例后，给 `ais` 添加条目。每个组独立保留优胜者，即使它在跨组对局中整体弱于其他组，也能得到本组的最佳候选。

| 字段 | 用途 |
| --- | --- |
| `id`、`leaderClan` | 组名与主战者职业 |
| `includeNeutral` | `false` 排除中立卡。仅指定主职业时可用于纯职业对照 |
| `allowedPacks`、`allowedCardIds`、`excludedCardIds` | 用卡包和卡号划定范围，允许项同时满足，排除项最后扣除 |
| `requiredCopies` | 固定核心投入下限，格式为卡号到张数的对象，例如 `{ "101111010": 2 }` |
| `seedDecks` | 可选的现成构筑，每副同样用卡号到张数的对象。第一个合法种子构筑会保留在对照阵容中 |
| `deckSize`、`additionalClans`、`chosenExtraClans` | 可选张数和副职业范围，仍需通过游戏构筑校验，含构筑卡的特殊职业与张数规则 |
| `pilot`、`faceBias` | 默认使用 `tactical`，也可设 `random` 或 `firstLegal` 用于对照。`faceBias` 默认 1，调高会增加主动压主战者生命的倾向 |

`poolFile` 和 `packsDirectory` 相对于搜索配置所在目录。全局 `enabledPacks` 可覆盖卡池启用列表，保留所选卡包的依赖。每个组的范围只约束局外选卡。战斗中的发现、衍生卡和卡池计数器都由启用的卡池执行。报告中的 `cardId` 是卡池解析后的运行时卡号，卡号冲突时以该值为准。

## 搜索、训练和复验

1. 每组自主生成合法构筑，保留实战得分靠前的牌组。下一代既会少量换卡或成组替换，也会引入新构筑。所有组可以互为对手。
2. `policyTrainingRounds` 大于 0 时，先用后台胜负训练战术策略的五项权重，影响铺场、打脸、交换、进化和资源使用。使用独立牌组与新种子挑战初始策略，复验达到置信要求后全程冻结新策略。报告记录实际使用的权重与复验成绩。
3. 每个对局对使用同一个种子交换先后手。最终将入围者放到同一批冻结对手中，用独立种子重赛。`finalPairs` 是每个对手的复验对数，每对两局。可先增加 `generations`、`populationPerAi` 或 `opponentsPerAi` 扩展搜索，再增加 `finalPairs` 提升精度。`workers` 控制进程内并行，每个工作线程独立加载卡池。

查看报告中的 `finalists`、`finalOpponents` 和 `policyTraining`。每副候选包含卡表、逐对手胜平负、对局数、综合得分及区间。综合得分按胜局 1 分、平局半分计算，区间按先后手对估计。两局中任意一局出现无法解析的衍生卡、引擎错误或决策数耗尽时，整对作废。含无效对局对的构筑不会被推荐，`failures` 记录可复现的错误样本。相同版本、配置和种子可复现对局排程。

战术 AI 使用可见信息处理换牌、打牌、进化、融合和结算中抉择，并尝试规划直接攻击或先清守护的斩杀。策略训练采用基于胜负的权重搜索。它对跨回合连招、长线计划和对手手牌的推断能力有限。报告衡量当前策略与对手阵容下的表现，尤其是小样本试跑只适合确认流程。

<details>
<summary>封面素材来源</summary>

`wwwroot/lab-cover.webp` 由内置 ImageGen 生成，供实验台本地加载。

> Stylized product-mockup hero image for an original strategy card game analytics dashboard. Wide horizontal composition ~3:2. Luxurious midnight aubergine and smoky lavender palette, focused violet-white luminous highlights. On the RIGHT two tall intricately etched dark violet rectangular fantasy playing card backs hover, one tilted behind another, closest card has fine-line concentric engraved geometric rings and a glowing diamond-cut amethyst at center. Tiny restrained orbital traces and particles extend to the right as if being analyzed, against a dim purple mist. The LEFT half remains nearly black purple with no objects and minimal details, to blend into a UI hero background. Tight editorial 3D product shot, tangible beveled metal and glass, elegant sophisticated atmosphere, subtle grain, restrained color, highly readable silhouette, card edges entirely within frame. These are generic invented objects with no recognizable game IP. No typography, numbers, logos, symbols resembling letters, frames around the image, people or characters.

</details>
