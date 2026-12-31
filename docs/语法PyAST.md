# 《影之诗：超凡世界》同人引擎 · PyAST 规范语法手册

PyAST 是引擎内置的 Python 风格抽象语法树领域特定语言（DSL），服务于卡包落盘（`source_format: "py_ast"`）与 DIY 造卡工作区的「② AST 规范语法端」（DIY 现仅保留表单端、AST 端与 AI 辅助，自然语言端与积木端已下线）。该语法与引擎内存中的 `CardDef` 抽象语法树双向严格同构（Round-Trip 无损转换）。

---

## 一、 词法与顶层结构

### 1.1 缩进与注释
* **缩进规则**：采用 Python 风格缩进划分代码块，标准缩进为 **4 个空格**。冒号 `:` 后必须换行并增加缩进；空代码块必须写 `pass`。
* **注释规则**：支持双斜杠 `//` 行内或整行注释；井号 `#` **仅在行首**视为注释，行中出现的 `#` 专用于表示卡号（如 `#90011110`）或随机数槽位（如 `#0`）。

### 1.2 完整卡片定义头（含属性与子卡段）
在完整卡包模式（`PrintCard` / `ParseCard`）下，一张卡由 `card` 顶层头、属性声明行、主卡能力块，以及末尾平级的子卡段（纹章 `crest` / 信仰 `faith` / 激奏 `accelerate` / 结晶 `crystallize`）组成。而在 DIY 编辑器的「② AST 规范语法端」及 AI 辅助生成中，省略最外层的 `card` 头，直接以 **0 缩进** 编写能力块与子卡段。

```python
card 10124110 "示例随从" (Follower, clan=皇家护卫, cost=3, atk=3, life=3, rarity=4):
    traits: [士兵, 雷维翁]
    keywords: [rush, ward, max_attacks_per_turn(2)]
    fuse: self:hand<Follower> All where has trait 财宝
    deck_mod: ModifyDeckSize 20 0 stack group=expand_deck
    innate_counter: X 0

    fanfare:
        draw 1

    crest #10124110 (cost=0):
        countdown(3)
        turn_start:
            deal 1 damage to opponent:leader
```

* **卡种标识**：`Follower`（随从，需填 `atk` 与 `life`）、`Spell`（法术）、`Amulet`（护符）、`Crest`（纹章）、`Faith`（信仰）。衍生卡额外追加 `token` 标记。
* **常驻属性行**：
  * `traits: [...]`：兵种列表（多项用逗号分隔）。
  * `keywords: [...]`：自带关键词列表，支持无参关键词（如 `ward`、`storm`）与带参关键词（如 `max_attacks_per_turn(2)`、`damage_cap(3)`）。
  * `countdown(N)`：护符或纹章的初始吟唱倒计时声明。
  * `fuse: <Target>`：融合材料声明，不限材料写 `fuse: any`。
  * `deck_mod: <Kind> <Value> <Value2> [clan=<Clan>] [stack] [group=<Group>]`：构筑期规则修正（如 `ModifyDeckSize`、`ModifyLeaderStartLife`、`AllowSpecificClan` 等）。

---

## 二、 触发器头部语法（Trigger Header）

每条能力以触发头开头，末尾以冒号 `:` 结束，完整语法结构如下：

```text
<触发词> [or=<副事件>] [zone=<监听区>] [turn=<回合归属>] [max=<每回合上限>] [on(<主语过滤>)] [vs(<副目标过滤>)] [[<代价列表>]] [if <触发条件>]:
```

### 2.1 核心触发词对照表

| PyAST 触发词                           | 引擎事件 (`CoreEvent`)              | 语义说明                                                                               |
| :------------------------------------- | :---------------------------------- | :------------------------------------------------------------------------------------- |
| `fanfare`                              | `OnPlay` (`IsFanfare=true`)         | 随从/护符的【入场曲】（受封印入场曲光环限制）                                          |
| `on_play`                              | `OnPlay` (`IsFanfare=false`)        | 法术打出效应，或旁观「每当打出卡牌时」（配 `on(...)`）                                 |
| `last_words`                           | `OnDestroy`                         | 本卡自身的【谢幕曲】                                                                   |
| `on_destroy`                           | `OnDestroy`                         | 旁观「每当随从/护符被破坏时」（配 `on(...)`）                                          |
| `evolve`                               | `OnEvolve` (`Manual=true`)          | 【进化时】（仅消耗 EP 手动进化触发，且手动超进化也会联动触发）                         |
| `on_evolve`                            | `OnEvolve` (`Manual=false`)         | 当随从进化时（含手动进化与能力效果自动进化）                                           |
| `super_evolve`                         | `OnSuperEvolve` (`Manual=true`)     | 【超进化时】（仅消耗 SEP 手动超进化触发）                                              |
| `on_super_evolve`                      | `OnSuperEvolve` (`Manual=false`)    | 当随从超进化时（含手动与自动）                                                         |
| `strike`                               | `OnAttack`                          | 【攻击时】（配合条件 `if not is CurrentAttackHitLeader($trigger)` 表示【随从攻击时】） |
| `clash`                                | `OnClash`                           | 【交战时】                                                                             |
| `engage`                               | `OnEngage`                          | 护符【启动】（或旁观启动事件）                                                         |
| `aura`                                 | `PassiveAura`                       | 常驻光环能力（在场或纹章区实时生效）                                                   |
| `turn_start`                           | `TurnStart`                         | 回合开始时（常配 `turn=Self` 或 `turn=Opponent`）                                      |
| `turn_end`                             | `TurnEnd`                           | 回合结束时（常配 `turn=Self` 或 `turn=Opponent`）                                      |
| `on_enter`                             | `OnEnterField`                      | 进入战场时（含召唤与打出）                                                             |
| `on_leave`                             | `OnLeaveField`                      | 离开战场时                                                                             |
| `on_draw` / `on_discard` / `on_banish` | `OnDraw` / `OnDiscard` / `OnBanish` | 抽牌时 / 被舍弃时 / 消失时                                                             |
| `on_damaged` / `on_healed`             | `OnDamaged` / `OnHealed`            | 受到伤害时 / 回复生命时                                                                |
| `on_fuse` / `on_spellboost`            | `OnFuse` / `OnSpellboost`           | 融合时 / 【魔力增幅时】（手牌中触发）                                                  |
| `on_earth_rite` / `on_select_mode`     | `OnEarthRite` / `OnSelectMode`      | 发动土之秘术时 / 选择模式时                                                            |
| `on_summon` / `on_return_to_hand`      | `OnSummon` / `OnReturnToHand`       | 随从被召唤进场时 / 卡牌返回手牌时                                                      |
| `on_attacked` / `on_attack_damage` / `on_attack_destroy` | `OnAttacked` / `OnAttackDamage` / `OnAttackDestroy` | 被攻击时 / 攻击造成伤害时 / 攻击破坏随从时 |
| `on_add_to_hand` / `on_add_to_deck`    | `OnAddToHand` / `OnAddToDeck`       | 卡牌加入手牌时 / 卡牌加入牌组时                                                        |
| `on_burial_rite` / `on_crystallize`    | `OnBurialRite` / `OnCrystallize`    | 发动【葬送】时 / 发动【结晶】时                                                        |
| `on_necromancy` / `on_reanimate`       | `OnNecromancy` / `OnReanimate`      | 发动【唤灵】时 / 发动【亡者召还】时                                                    |
| `on_countdown_expire` / `on_resonance` | `OnCountdownExpire` / `OnResonance` | 吟唱倒计时归零时 / 进入【共鸣】状态时                                                  |
| `on_spend_pp` / `on_spend_ep` / `on_deck_out` | `OnSpendPp` / `OnSpendEp` / `OnDeckOut` | 消耗能量点时 / 消耗进化点时 / 抽空牌组时 |

### 2.2 触发修饰参数与代价标签
* **监听区域 `zone=`**：默认 `Board`（省略不写）；手牌触发写 `zone=Hand`，牌组瞬念召唤写 `zone=Deck`。
* **回合限定 `turn=`**：`turn=Self`（我方回合中）、`turn=Opponent`（敌方回合中）。
* **次数限制 `max=`**：如 `max=1` 表示「一回合中限 1 次」。
* **事件主语 `on(...)`**：旁观型触发器必填，定义「谁触发才算数」。例如：`on_enter on(self:board<Follower> other All):`（每当其他友方随从进入战场时）。
* **代价方括号 `[...]`**：
  * `[enhance(N)]`：【爆能强化】N（多档爆能通常在正文中通过 `if ctr:pp_at_play >= N:` 分支表达，代价栏一并登记档位）。
  * `[engage(N)]`：【启动】消耗 N 点能量点。
  * `[combo(N)]`：【连击】N（解析器读入后会自动补齐 `ctr:combo >= N` 条件）。
  * `[rally(N)]`：【协作】N（自动补齐 `ctr:match_play >= N`）。
  * `[necromancy(N)]`：【唤灵】N（检查并扣除 N 点墓场）。
  * `[earth_rite(N)]`：【土之秘术】N（检查并扣除 N 层土之印）。

---

## 三、 目标选择器语法（TargetSpec）

目标选择器用于指定动作的作用对象、触发器的监听对象或计数范围，共有三种形态：

### 3.1 寄存器槽位（Slot）
直接以 `$` 开头引用上下文中的实体：
* `$self`：本卡自身。
* `$selected`：最近一次通过 `select` 选中的目标集合。
* `$choose1`、`$choose2`…：多目标选择中第 1 次、第 2 次选中的独立目标槽位。
* `$created`：最近一次生成、召唤或抽上手的卡牌。
* `$trigger`：诱发当前旁观能力的那个事件主体实体。
* `$opposing`：【交战时】或【攻击时】对面的交战随从。
* `$item`：`where` 过滤子句或 `for_each` 循环中的「当前遍历项」（在 `where` 内部可省略不写）。

### 3.2 区域查询（Zone Query）
标准结构：
```text
<归属>:<区域>[<<卡种>>] [other] [history=<历史池>] [+leader] [distinct] [duplicates] [sort=<键>[-desc]] [topN=<N>] <选取模式> [where <过滤条件>]
```
1. **归属与区域**：
   * 归属：`self`（我方，可写 `ally`）、`opponent`（敌方，可写 `opp` 或 `enemy`）、`any`（双方）。
   * 区域：`board`（战场）、`hand`（手牌）、`deck`（牌组）、`cemetery`（墓场）、`banished`（消失区）、`crestarea`（纹章区）、`exarea`（EX 区）、`leader`（主战者）、`cardpool`（当前卡池）。
   * 尖括号卡种（可选）：`<Follower>`、`<Spell>`、`<Amulet>`。例如：`opponent:board<Follower>`。
2. **修饰词（按顺序排列）**：
   * `other`：排除本卡自身（或在旁观触发器下排除 `$trigger`）。
   * `history=`：切换为历史池查询，可选 `DestroyedThisMatch`（本局已破坏）、`DestroyedThisTurn`（本回合已破坏）、`EnteredThisMatch`（本局已进场）。
   * `+leader`：将对应归属方的主战者一并纳入候选池（即「敌方主战者与全体敌方随从」）。
   * `distinct`：按卡名去重（不同名卡牌）。
   * `duplicates`：只取重复的多余同名卡（宇宙体系剔除重复牌专用）。
   * `sort=<Key>[-desc]`：按属性排序，`Key` 可选 `Attack`、`Life`、`Cost`、`BaseCost`，加 `-desc` 表示从高到低降序。
   * `topN=<Int>`：排序后只截取前 N 项（如 `sort=BaseCost-desc topN=3`）。
3. **选取模式（SelectMode）**：
   * `All`：全体满足条件的目标（注：单独指向 `self:leader` 或 `opponent:leader` 时可省略 `All`）。
   * `Choose(N)`：由玩家手动点选 N 个目标（自动过滤敌方【潜行】与【灵气】）。
   * `Random(N)`：随机抽取 N 个目标。
   * `First(N)` / `Last(N)`：按进场或牌库顺序取前 N 个 / 后 N 个。
4. **具名卡定位**：
   * 语法：`card:#<CardId>@<归属>:<区域> <模式>`（如 `card:#90011110@self:hand All`，指我方手牌中所有的《妖精》）。

---

## 四、 数值与布尔表达式（NumExpr & BoolExpr）

### 4.1 数值表达式（NumExpr）
* **常数与四则运算**：支持整数（如 `3`、`-1`）及带括号的算术运算 `(a + b)`、`((ctr:combo * 2) + 1)`。四则运算支持 `+`、`-`、`*`、`/`、`%`。
* **读取计数器 `ctr:<Name>[@self|@opp]`**：
  * 常用内置计数器：`pp`（当前能量点）、`max_pp`（最大能量点）、`pp_at_play`（打出时能量点，爆能判定专用）、`ep`、`sep`、`shadow`（墓场数）、`combo`（连击数）、`rally` / `match_play`（协作数）、`evolve_count`（本局进化次数）、`earth_sigil`（土之印层数）、`clues`（证据数）、`faith`（信仰值）、`crest`（当前纹章数）、`skybound_gauge`（奥义值）、`wrath`（狂乱受伤次数）、`fuse_count`（融合材料张数）、`fuse_cost`（融合材料总费用）、`fuse_kinds`（融合材料不同卡名数）。
  * 加 `@opp` 可读取对手计数器（如 `ctr:max_pp@opp`）。
* **读取属性 `prop:<StatKey>[(<Target>)]`**：
  * 常用 `StatKey`：`Attack`、`Life`、`MaxLife`、`Cost`、`BaseAttack`、`BaseLife`、`BaseCost`、`Countdown`、`HandCount`、`DeckCount`、`BoardCount`、`CemeteryCount`、`TurnIndex`、`DamageDealtThisTurn`。
  * 括号内省略目标时：在 `where` 内部默认读当前候选卡 `$item`；在 `where` 外部默认读本卡 `$self`。
* **集合统计与高级函数**：
  * `count(<Target>)`：计算目标集合的数量。
  * `distinct(<Target>)`：计算目标集合中不同卡名的数量。
  * `maxgroup(<Target>)`：计算目标集合中同费用卡牌的最大张数。
  * `sum:<StatKey>(<Target>)`：对目标集合的指定属性求和（如 `sum:BaseCost(self:hand sort=BaseCost-desc topN=3 All)`）。
  * `rand(<Min>,<Max>)#<RollId>`：同一次结算内锁定的随机整数（`#0` 对应 X，`#1` 对应 Y，`#2` 对应 Z）。
  * `split:<CounterName>#<Idx>`：将指定计数器随机拆分为 3 份，取第 `0` / `1` / `2` 份。
  * `event_amount`：本次触发事件的数值量（如本次造成的伤害值、回复量或抽牌张数）。
  * `max(a,b)` / `min(a,b)` / `clamp(val,min,max)`：极值与区间钳制。
  * `(if <BoolExpr> then <NumExpr> else <NumExpr>)`：三元条件数值。

### 4.2 布尔条件表达式（BoolExpr）
* **内置游戏术语糖**：
  * `overflow`（等价于 `ctr:max_pp >= 7`【觉醒】）
  * `wrath`（等价于 `ctr:wrath >= 7`【狂乱】）
  * `skybound_art`（等价于 `ctr:skybound_gauge >= 10`【奥义】）
  * `super_skybound_art`（等价于 `ctr:skybound_gauge >= 15`【解放奥义】）
* **数值比较**：`<NumExpr> <Op> <NumExpr>`，算子支持 `=`（或 `==`）、`!=`、`>`、`>=`、`<`、`<=`。
* **状态与卡种判定 `is`**：
  * `is <Follower|Spell|Amulet>[(<Target>)]`
  * `is <UnitState>[(<Target>)]`：状态支持 `Evolved`、`SuperEvolved`、`Damaged`、`Silenced`、`AttackedThisTurn`、`EnteredThisTurn`、`CostModified`、`HasFuse`、`HasLastWords`、`HasOnSpellboost`、`CurrentAttackHitLeader`、`Enhanced`。
  * `is selected`：检查前序 `select` 是否成功选到了至少 1 个目标。
* **词条与归属判定 `has` / `named` / `other`**：
  * `has <Keyword>[(<Target>)]`：如 `has ward`、`has rush($trigger)`。
  * `has trait <TraitName>[(<Target>)]`：如 `has trait 创造物`。
  * `has clan <ClanName|$self>`：支持多职业竖线分隔（如 `has clan 皇家护卫|巫师`）或本职业 `has clan $self`。
  * `named #<CardId>[(<Target>)]` 或 `same name as <Target>`：匹配特定卡号，或与某槽位同名。
  * `other than ($trigger|$opposing|$choose1|itself)`：排除特定槽位中的实体。
* **存在性与牌库规则**：
  * `exists(<Target>)`：目标集合中存在至少 1 个实体（如 `exists($selected where is Amulet)`）。
  * `no duplicates in your deck`（我方牌组无重复卡）、`only even-cost cards in your deck`（全偶数费）、`only odd-cost cards in your deck`（全奇数费）。
* **逻辑组合**：`(<A> and <B>)`、`(<A> or <B>)`、`not <A>`。

---

## 五、 全动作指令字典（EffectNode）

### 5.1 选择、伤害与回复
* **显式选择**：`select <Target> [-> $slot] [+append]`
  * 默认写入 `$selected`；加 `+append` 表示将本次选择结果追加到槽位末尾（用于连选两个不同条件的目标）。同时引擎会自动按序写入 `$choose1`、`$choose2`。
* **造成伤害**：`deal <Num> damage to <Target> [split] [combat]`
  * 加 `split` 表示按进场顺序依次分配伤害（`Deal N damage split`）。
* **回复生命**：
  * `restore <Num> life to <Target>`
  * `fully_restore <Target>`（完全回复生命值）

### 5.2 身材、费用、关键词与能力赋予
> 以下指令均支持在行尾附加持续时间后缀：`[dur=ThisTurn]`（直到本回合结束）、`[dur=UntilEndOfOpponentTurn]`（直到对手回合结束）。省略则为永久生效。

* **修改身材**：
  * `buff <Target> +<Atk>/+<Life> [[dur=...]]`（支持负数如 `-2/-2`；不修改的那一项填 `_`，如 `buff $self +2/_ [dur=ThisTurn]`；仅扣减生命但不加攻击写作 `+0/-3`）。
  * `adjust_max_life <Target> by <Num>`（仅调整生命值上限，如 `adjust_max_life self:leader by 2`）。
  * `multiply_stats <Target> by <Atk>/<Life>`（按倍率缩放攻防，不改的一侧填 `_`）。
  * `set_stats <Target> to <Atk>/<Life> [[dur=...]]`（将攻击/生命设为指定值，不改的一侧填 `_`）。
  * `swap_stats <Target>`（交换攻击力与生命值）。
  * `reset_attack <Target>`（刷新目标随从本回合攻击状态，使其可再次攻击）。
* **修改费用**：
  * `modify_cost <Target> by <Num> [[dur=...]]`（如 `by -1` 减 1 费；解析器同样支持语义糖 `reduce_cost <Target> by 1` 与 `increase_cost <Target> by 1`）。
  * `set_cost <Target> to <Num> [[dur=...]]`
  * `halve_cost <Target> [[dur=...]]`（费用减半，向上取整）。
* **关键词与沉默**：
  * `grant_keyword <Keyword>[(<Num>)] to <Target> [[dur=...]]`（如 `grant_keyword storm to $created`、`grant_keyword max_attacks_per_turn(2) to $self`）。
  * `remove_keyword <Keyword> from <Target>`（如 `remove_keyword last words from $selected`）。
  * `silence <Target>`（剥夺全部能力与关键词，保留当前攻防数值）。
* **赋予子能力（缩进块）**：
  * `grant_ability to <Target> [[dur=...]]:`（换行缩进编写完整的触发器与动作块）。
  * `grant_counter_ability to <CounterName> [owner=Self]:`（给 `faith` 等玩家计数器永久挂载被动能力）。
* **伤害修正与护盾**：
  * `damage_modifier <TakenDelta|TakenCap|DealtDelta|DealtCap> amount=<Num> mask=<All|Combat|Ability> (reduce|increase) on <Target> [[dur=...]]`

### 5.3 移区、抽牌与生成（召唤 / 衍生 / 发现 / 亡者召还）
* **抽牌与检索**：
  * `draw <Num> [[owner=Opponent]] [-> $slot]`（从牌组顶常规抽牌）。
  * `tutor <Target(in deck)> [-> $slot]`（从牌组按条件定向检索入手牌，如 `tutor self:deck<Follower> Random(1) where has trait 士兵`）。
* **破坏、消失、弃牌、回手、回牌库**：
  * `destroy <Target>`（破坏并送入墓场，触发谢幕曲且墓场 +1）。
  * `banish <Target>`（消失，不触发谢幕曲且不加墓场）。
  * `discard <Target>`（从手牌舍弃进墓场，触发被舍弃时能力且墓场 +1）。
  * `bounce <Target>`（从战场返回手牌并恢复初始印刷状态）。
  * `return_to_deck <Target>`（洗回牌组，手牌洗回时保留已受减费与增幅状态）。
  * `invoke_self`（瞬念召唤：将本卡从牌组直接移入战场）。
* **召唤与加入手牌**：
  * `summon <Num> #<CardId> [[owner=Opponent]] [+departed] [-> $slot]`（召唤指定卡号的卡牌到战场）。
  * `add_to_hand <Num> #<CardId> [[owner=Opponent]] [-> $slot]`（将指定卡号的卡牌加入手牌）。
  * `spawn <Num> #<CardId> to <Zone> [[owner=Opponent]]`（生成到其他指定区域，如 `to Deck`）。
  * `spawn_exact_copy <Num> of <Target> to <Zone> [[owner=Opponent]]`（生成完整复制，继承当前攻防、进化状态与附加能力）。
  * `spawn_copy <Num> of <Target> to <Zone> [[owner=Opponent]]`（生成初始白板复制）。
  * `reanimate(<Num>) [+departed]`（【亡者召还】N：从本局已破坏随从池中挑基础费用 $\le N$ 的最高费随从随机召唤，并附加亡者兵种）。
  * `gain_crest #<CardId> [[owner=Opponent]]`（使主战者获得指定纹章）。
  * `discover <Num>[<<Kind>>] [offer=<Int>] [to=<Zone>] [where <BoolExpr>]`（从当前卡池发现卡牌，默认 3 选 1 加入手牌）。
  * `pool_spawn <Num> from <Target> [to=<Zone>]`（从卡池随机生成卡牌）。

### 5.4 进化、变身、计数器与特殊动作
* **进化**：`evolve <Target>` / `super_evolve <Target>`（能力引起的自动进化，不耗 EP/SEP，不触发冒号 `evolve:` 头，但触发 `on_evolve`）。
* **变身**：`transform <Target> into #<CardId>` 或 `transform <Target> into copy of <Target>`。
* **资源计数器一等动词（作用于我方主战者）**：
  * 能量与进化点：`recover_pp <Int>`、`spend_pp <Int>`、`gain_max_pp <Int>`、`recover_ep <Int>`、`recover_sep <Int>`
  * 职业专属资源：`gain_earth_sigil <Int>`、`gain_clues <Int>`、`gain_shadows <Int>`、`gain_faith <Int>`、`spend_faith <Int>`
* **实体计数器糖与通用指令**：
  * `spellboost <Target> by <Num>`（魔力增幅 N 次，全体手牌增幅写 `spellboost self:hand All by 1`）。
  * `advance_countdown <Target> by <Num>`（吟唱推进/加速 N 回合） / `delay_countdown <Target> by <Num>`（吟唱延长 N 回合）。
  * `counter <Name> [on <Target>] (by|=|fill) <Num> [[owner=Opponent]]`（通用计数器修改，如 `counter skybound_gauge on self:hand All by 1`）。
* **其他特殊指令**：
  * `reveal <Target>`（公开手牌）
  * `burial_rite <Num> -> $slot`（【葬送】N 张手牌随从，结果存入 `$slot`）
  * `extra_turn <Num> owner=Self`（获得额外回合）
  * `grant_trait <TraitName> to <Target>`（赋予目标指定兵种）
  * `copy_abilities <Event> from <Target> to <Target>` / `steal_last_words`（复制能力或夺取谢幕曲）
  * `lose_this_ability`（使本卡永久失去当前这条能力）
  * `replace_deck "<DeckName>"`（替换整副牌组，如 `"Apocalypse Deck"`）
  * `mark_victory_card owner=Self`（将牌组底部的死神卡变为胜利卡）
  * `invoke_ability <Event> on <Target>`（复刻发动目标的某时机能力，如 `invoke_ability OnPlay on $self`）

### 5.5 结构化控制流（全部采用冒号 + 4 空格缩进）
1. **条件分支 `if / elif / else`**：
   ```python
   if overflow:
       draw 2
   elif ctr:combo >= 3:
       draw 1
   else:
       recover_pp 1
   ```
2. **资源支付块 `pay <CounterName>(<Int>):`**（先检查计数器 $\ge N$，满足则扣除 $N$ 并执行块内动作；不足则整块跳过，绝不白嫖）：
   ```python
   pay faith(10):
       deal 5 damage to opponent:board<Follower> All
   ```
3. **循环块 `repeat` / `for_each` / `repeat_until`**：
   ```python
   repeat 3 times:
       deal 1 damage to opponent:board<Follower> +leader Random(1)
   ```
4. **模式抉择与随机/顺序分支 `modes`**：
   * 分派类型：`Choose`（玩家手选）、`Random`（随机发动）、`Sequence`（按顺序发动）、`RandomUnused`（随机发动未激活过的项）、`SequenceUnused`（按序发动未激活过的项）。
   ```python
   modes Choose(pick=1):
       option 1:
           draw 2
       option 2:
           recover_ep 1
   ```

---

## 六、 实战完整案例集

### 案例 1：多档【爆能强化】+ 手选目标前置 + 替代效果
**卡面语义**：【入场曲】选择 1 个敌方随从，对其造成 2 点伤害。【爆能强化】5；改为对其造成 5 点伤害，并抽取 1 张卡牌。
```python
fanfare [enhance(5)]:
    select opponent:board<Follower> Choose(1)
    if ctr:pp_at_play >= 5:
        deal 5 damage to $selected
        draw 1
    else:
        deal 2 damage to $selected
```

### 案例 2：双目标依序选择（`$choose1` / `$choose2`）与属性读取
**卡面语义**：选择 1 个我方随从与 1 个敌方随从，对该敌方随从造成等同于所选我方随从攻击力的伤害，然后破坏所选我方随从。
```python
on_play:
    select self:board<Follower> Choose(1)
    select opponent:board<Follower> Choose(1) +append
    deal prop:Attack($choose1) damage to $choose2
    destroy $choose1
```

### 案例 3：【进化时】召唤衍生卡 + 【超进化时】延续强化（`$created` 跨时机回指）
**卡面语义**：【进化时】召唤 2 个《妖精》（`#90011110`），给予它们【突进】效果。【超进化时】再给予它们 +2/+2 与【疾驰】效果。
```python
evolve:
    summon 2 #90011110
    grant_keyword rush to $created
super_evolve:
    buff $created +2/+2
    grant_keyword storm to $created
```

### 案例 4：【模式】抉择 + 【解放奥义】全模式顺序发动
**卡面语义**：【入场曲】选择 1 个【模式】发动（若满足【解放奥义】15 条件，则改为按顺序发动以下全部能力）：① 亡者召还 4；② 破坏敌方攻击力最高的 1 个随从；③ 为我方主战者回复 4 点生命值。
```python
fanfare:
    if super_skybound_art:
        modes Sequence(pick=3):
            option 1:
                reanimate(4) +departed
            option 2:
                destroy opponent:board<Follower> sort=Attack-desc Random(1)
            option 3:
                restore 4 life to self:leader
    else:
        modes Choose(pick=1):
            option 1:
                reanimate(4) +departed
            option 2:
                destroy opponent:board<Follower> sort=Attack-desc Random(1)
            option 3:
                restore 4 life to self:leader
```

### 案例 5：赋予纹章 + 纹章内旁观触发与回合限次
**卡面语义**：【入场曲】使我方获得【纹章】。【关联纹章】具有【吟唱 3】；每当其他我方妖精兵种的随从进入战场时（一回合中限 1 次），给予该随从 +1/+1，并对随机 1 个敌方随从造成 1 点伤害。
```python
fanfare:
    gain_crest #10114110

crest #10114110 (cost=0):
    countdown(3)
    on_enter max=1 on(self:board<Follower> other All where has trait 妖精):
        buff $trigger +1/+1
        deal 1 damage to opponent:board<Follower> Random(1)
```

### 案例 6：手牌【融合】变身表 + 【激奏】分栏
**卡面语义**：【融合】创造物卡牌。当本卡进行融合时，若已融合不同名的创造物达 2 种以上，使本卡手牌费用 -2。【激奏】1；从当前卡池中【发现】1 张费用不超过 3 的创造物随从加入手牌。
```python
fuse: self:hand All where has trait 创造物

on_fuse zone=Hand if ctr:fuse_kinds >= 2:
    modify_cost $self by -2

accelerate #10184120 (cost=1):
    discover 1<Follower> where (prop:Cost <= 3 and has trait 创造物)
```

### 案例 7：【结晶】子卡段 + 【葬送】
**卡面语义**：【结晶】2；【吟唱】2，【谢幕曲】抽取 2 张卡牌。本体【入场曲】【葬送】1 张手牌随从，抽取 1 张卡牌。
```python
fanfare:
    burial_rite 1 -> $selected
    draw 1

crystallize #10154110 (cost=2):
    countdown(2)
    last_words:
        draw 2
```