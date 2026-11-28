using System;
using System.Collections.Generic;

namespace ShadowverseFan.Ui.Diy;

/// <summary>
/// 积木编辑器用的中文词汇表。
///
/// 存在的理由：玩家不该对着 `OnPlay`、`Ge`、`ZoneScope.Opponent` 手敲英文。
/// 这些枚举原本直接裸露在检视器的文本/数字框里，等于把内存结构体当表单。
/// 这里只做「枚举值 ⇄ 中文标签」的映射，不碰业务逻辑。
/// </summary>
public static class DiyZh
{
    /// <summary>
    /// 事件（触发时机）词表。
    ///
    /// **以卡面为准**（ChineseCardPrinter 的触发头写法）。积木端不另立一套叫法 ——
    /// 同一个人在积木里选的词和最后印到卡面上的词必须是同一个，
    /// 否则玩家选「【入场曲】打出时」而卡面印「【入场曲】」，纯属冗余。
    /// </summary>
    public static readonly (string Key, string Zh)[] Events =
    {
        ("OnPlay", "【入场曲】"),
        ("OnEnterField", "【进入战场时】"),
        ("OnDestroy", "【谢幕曲】"),
        ("OnLeaveField", "【离场时】"),
        ("OnBanish", "【消失时】"),
        ("OnSummon", "【召唤时】"),
        ("OnDraw", "【抽牌时】"),
        ("OnDiscard", "【被舍弃时】"),
        ("OnReturnToHand", "【返回手牌时】"),
        ("OnAddToHand", "【加入手牌时】"),
        ("OnAttack", "【攻击时】"),
        ("OnAfterAttack", "【攻击结束后】"),
        ("OnAttacked", "【受到攻击时】"),
        ("OnAttackDestroy", "【攻击并破坏敌方随从后】"),
        ("OnAttackDamage", "【攻击造成伤害时】"),
        ("OnKeywordModified", "【关键词改变时】"),
        ("OnClash", "【交战时】"),
        ("OnDamaged", "【受到伤害时】"),
        ("OnHealed", "【回复时】"),
        ("OnHealGroup", "【群体回复时】"),
        ("OnBuff", "【因能力获得攻防增益时】"),
        ("OnStatsModified", "【攻防被能力改变时】"),
        ("OnEvolve", "【进化时】"),
        ("OnSuperEvolve", "【超进化时】"),
        ("OnTransform", "【变身时】"),
        ("OnEngage", "【启动】"),
        ("OnFuse", "【融合时】"),
        ("OnFusedMaterial", "【作为融合素材时】"),
        ("OnSpellboost", "【魔力增幅时】"),
        ("OnCountdownExpire", "【吟唱归零时】"),
        ("OnCountdownChange", "【吟唱倒数改变时】"),
        ("OnSelectMode", "【选择模式时】"),
        ("OnEarthRite", "【土之秘术时】"),
        ("OnBurialRite", "【葬送时】"),
        ("OnNecromancy", "【唤灵时】"),
        ("OnReanimate", "【因亡者召还入场时】"),
        ("OnInvoke", "【被瞬念召唤时】"),
        ("OnResonance", "【共鸣状态切换时】"),
        ("OnDiscardAbility", "【发动弃牌能力时】"),
        ("OnSpendPp", "【消费能量点时】"),
        ("OnSpendEp", "【消费进化点时】"),
        ("OnAccelerate", "【激奏结算后】"),
        ("OnCrystallize", "【结晶结算后】"),
        ("OnEnhance", "【爆能强化结算后】"),
        ("OnDeckToHand", "【牌组卡片加入手牌时】"),
        ("OnAddToDeck", "【加入牌组时】"),
        ("OnManeuver", "【开始操控时】"),
        ("OnDismount", "【脱离操控回场时】"),
        ("OnBoardMerge", "【合成战场卡牌时】"),
        ("OnCounterChange", "【计数器变化时】"),
        ("OnDeckOut", "【牌组抽空时】"),
        ("OnCardRevealed", "【卡牌公开时】"),
        ("OnAbilityActivated", "【能力发动时】"),
        ("OnCardBurned", "【手牌爆牌时】"),
        ("OnRallyCount", "【协作计数变化时】"),
        ("TurnStart", "【回合开始时】"),
        ("TurnEnd", "【回合结束时】"),
        ("BattleStart", "【对战开始时】"),
        ("PassiveAura", "【常驻光环】"),
        ("OnWatchEvent", "【旁观监听】"),
    };

    /// <summary>目标槽位（tgt_slot 的 Text 字段）。</summary>
    public static readonly (string Key, string Zh)[] Slots =
    {
        ("$self", "本卡牌"),
        ("$selected", "刚选中的目标"),
        ("$created", "刚生成的卡牌"),
        ("$trigger", "触发源卡牌"),
        ("$opposing", "交战敌方随从"),
    };

    /// <summary>
    /// 区域词表。**顺序必须与 ZoneCode 完全一致**。
    ///
    /// 早先这里按「战场/手牌/牌组/墓场/放逐/额外区/纹章区/主战者」排，
    /// 而 ZoneCode 是 Leader=5 / CrestArea=6 / ExArea=7 ——
    /// 玩家选「额外区」实际编译成「主战者」，选「主战者」编成「额外区」，
    /// 而且界面上看不出任何异常。改这里之前先看 ZoneCode。
    /// </summary>
    public static readonly (string Key, string Zh)[] Zones =
    {
        ("Board", "战场"),
        ("Hand", "手牌"),
        ("Deck", "牌组"),
        ("Cemetery", "墓场"),
        ("Banished", "消失区"),
        ("Leader", "主战者"),
        ("CrestArea", "纹章区"),
        ("ExArea", "额外区"),
        ("CardPool", "当前卡池"),
        ("GlobalPool", "全部卡池"),
    };

    public static readonly (string Key, string Zh)[] Owners =
    {
        ("Self", "我方"),
        ("Opponent", "敌方"),
        ("Any", "双方"),
    };

    public static readonly (string Key, string Zh)[] SelectModes =
    {
        ("All", "全部"),
        ("Choose", "手动选择"),
        ("Random", "随机"),
        ("RandomDistinctCost", "随机选取且费用互异"),
        ("Distinct", "按卡名去重"),
        ("First", "第一个"),
    };

    public static readonly (string Key, string Zh)[] HistoryScopes =
    {
        ("", "当前区域实时"),
        ("DestroyedThisMatch", "本局已破坏"),
        ("DestroyedThisTurn", "本回合已破坏"),
        ("DestroyedLastOpponentTurn", "上个敌方回合被破坏"),
        ("EnteredThisMatch", "本局已进场"),
        ("LeftThisMatch", "本局已离场"),
        ("PlayedThisTurn", "本回合已打出"),
        ("PlayedLastOwnTurn", "上个己方回合已打出"),
        ("PlayedThisMatch", "本局已打出"),
        ("FusedThisMatch", "本局已作为融合素材"),
        ("FusedToSelf", "已融合给本卡的素材"),
        ("DiscardedThisTurn", "本回合已舍弃"),
        ("AddedToDeckThisMatch", "本局加入牌组"),
        ("AffectedByThisAbility", "被本能力影响的卡牌"),
    };

    public static readonly (string Key, string Zh)[] SortKeys =
    {
        ("", "不排序"),
        ("Attack", "攻击力"),
        ("Life", "生命值"),
        ("Cost", "费用"),
        ("BaseCost", "基础费用"),
        ("EnterOrder", "入场顺序"),
        ("AttackDiff", "攻击力差值"),
    };

    public static readonly (string Key, string Zh)[] DeckRules =
    {
        ("NoDuplicates", "牌组中无重复卡牌（宇宙）"),
        ("EvenCostOnly", "牌组中全为偶数费用卡牌"),
        ("OddCostOnly", "牌组中全为奇数费用卡牌"),
    };

    public static readonly (string Key, string Zh)[] Kinds =
    {
        ("Follower", "随从"),
        ("Spell", "法术"),
        ("Amulet", "护符"),
        ("Crest", "纹章"),
        ("Faith", "信仰"),
    };

    public static readonly (string Key, string Zh)[] Keywords =
    {
        ("ward", "守护"),
        ("bane", "毁灭"),
        ("drain", "虹吸"),
        ("rush", "突进"),
        ("storm", "疾驰"),
        ("ambush", "潜行"),
        ("aura", "灵气（无法被能力指定）"),
        ("barrier", "屏障"),
        ("cannot_attack", "无法攻击"),
        ("cannot_destroy", "无法被能力破坏"),
        ("cannot_be_played", "无法打出"),
        ("cannot_attack_leaders", "无法攻击主战者"),
        ("cannot_attack_followers", "无法攻击随从"),
        ("ignores ward", "无视守护"),
        ("attack_limit", "攻击次数限制"),
        ("targeting_restriction", "指定目标限制"),
        ("suppress_fanfare", "入场曲无法发动"),
        ("suppress_enhance", "爆能强化无法发动"),
        ("suppress_invoke", "瞬念召唤无法发动"),
        ("heal_cap_one", "回复上限为 1"),
        ("immune_damage", "不受任何伤害"),
        ("immune_combat_damage", "不受战斗伤害"),
        ("immune_ability_damage", "不受能力伤害"),
        ("immune_effects", "不受能力影响"),
        ("immune_effects_except_stats", "不受能力影响（攻防变化除外）"),
        ("free_evolve", "无需进化点即可进化"),
        ("free_super_evolve", "无需超进化点即可超进化"),
        // 引擎侧的规范名是 max_attacks_per_turn（见 GameSchema.BuiltinKeywords
        // 与 CombatResolver.CanAttack）。写 multi_attack 会注册一个引擎不认识的关键词，
        // 卡面显示「多次攻击」但实战仍然只能攻击 1 次。
        ("max_attacks_per_turn", "1回合可攻击"),
        ("damage_cap", "受到伤害上限"),
        ("damage_taken_bonus", "受到伤害增加"),
        ("combat_damage_by_life", "战斗伤害等于当前生命值"),
        ("destroy_instead_of_banish", "被消失时改为被破坏"),
        ("suppress_turn_start_pp_growth", "回合开始时能量点上限不自动增长"),
        ("cannot_be_attacked_by_attack", "无法被指定攻击力的随从攻击"),
        ("cannot_attack_followers_without_ward", "只能攻击有守护的随从或敌方主战者"),
        ("taunt_only_me", "敌方能力必须优先指定此随从"),
        ("enable_vengeance", "强制进入复仇状态"),
        ("enable_avarice", "强制进入渴望状态"),
        ("enable_wrath", "强制进入狂乱状态"),
        ("cannot_evolve_with_ep", "不能使用 EP 进化"),
        ("cannot_reduce_pp", "PP 上限不会减少"),
        ("suppress_spell", "不能使用法术"),
        ("suppress_amulet", "不能使用护符"),
        ("double_fanfare_once", "下次合格随从入场曲再发动一次"),
        ("double_last_words_once", "下次己方随从谢幕曲再发动一次"),
        ("redirect_damage_to_enemy_leader", "将受到的伤害转移给对方主战者"),
        ("maneuver", "操控"),
        ("intimidate", "威慑"),
    };

    /// <summary>
    /// 内置计数器词表。
    ///
    /// 这份表只是「常用项」，真正的全集在 GameSchema.Counters.All ——
    /// 检视器会把两者合并，所以玩家在卡池里自定义的计数器也能选到。
    /// 漏项的表现是「想选某个计数器，下拉框里根本没有」。
    /// </summary>
    public static readonly (string Key, string Zh)[] Counters =
    {
        ("pp", "能量点"),
        ("pp_at_play", "打出时能量点"),
        ("max_pp", "最大能量点"),
        ("ep", "进化点"),
        ("sep", "超进化点"),
        ("combo", "连击"),
        ("rally", "协作"),
        ("shadow", "墓场"),
        ("evolve_count", "进化次数"),
        ("faith", "信仰"),
        ("earth_sigil", "土之印"),
        ("clues", "证据"),
        ("wrath", "狂乱"),
        ("deck_cards_added_to_hand_this_turn", "本回合从牌库加入手牌的张数"),
        ("crest", "纹章"),
        ("countdown", "吟唱"),
        ("spellboost", "魔力增幅"),
        ("skybound_gauge", "奥义值"),
        ("union_burst_gauge", "连结爆发提前回合数"),
        ("mode_count", "可选模式数"),
        ("cards_returned_to_hand", "本回合返回手牌数"),
        ("fuse_kinds", "融合材料种类数"),
        ("burial_rite", "本局已葬送的随从数"),
        ("burial_rite_this_turn", "本回合已葬送的随从数"),
        ("leader_damage_this_turn", "本回合主战者累计受伤"),
        ("leader_damage_last_opponent_turn", "上个敌方回合主战者累计受伤"),
        ("evolutions_this_turn", "本回合己方随从进化次数"),
        ("evolutions_last_own_turn", "上个己方回合随从进化次数"),
        ("earth_rite_count", "本局土之秘术发动次数"),
        ("earth_sigil_consumed", "本局消耗蓄积总数"),
        ("spent_ep_this_match", "本局消耗进化点总数"),
        ("artifacts_added_to_deck", "本局加入牌库的创造物随从数"),
        ("discard_ability_count", "本局发动弃牌能力次数"),
        ("bounce_count", "本局回手能力次数"),
        ("bounce_this_turn", "本回合战场回手张数"),
        ("reanimate_this_turn", "本回合亡者召还次数"),
        ("transform_count", "本局变身次数"),
        ("resonance_count", "本局共鸣生效次数"),
        ("cards_burned_by_draw", "本局爆牌张数"),
        ("cards_banished_by_ability", "本次能力消失张数"),
    };

    /// <summary>可读属性。顺序与 StatKey 的重要程度对齐；
    /// 编译器用 Enum.TryParse 覆盖全部 StatKey，这里缺项就等于玩家选不到。</summary>
    public static readonly (string Key, string Zh)[] Stats =
    {
        ("EntryOrder", "进入战场的顺序"),
        ("Attack", "攻击力"),
        ("Life", "生命值"),
        ("Cost", "费用"),
        ("BaseAttack", "基础攻击力"),
        ("BaseLife", "基础生命值"),
        ("BaseCost", "基础费用"),
        ("BaseCardId", "原始卡牌编号"),
        ("BoardSpace", "战场剩余空位"),
        ("MaxLife", "生命值上限"),
        ("LastLife", "被破坏前的生命值"),
        ("Countdown", "吟唱计数"),
        ("ChantCount", "吟唱总计"),
        ("HandCount", "手牌张数"),
        ("DeckCount", "牌组剩余张数"),
        ("BoardCount", "战场卡牌数"),
        ("CemeteryCount", "墓场卡牌数"),
        ("BanishedCount", "消失区卡牌数"),
        ("PlayPoint", "当前能量点"),
        ("MaxPlayPoint", "最大能量点"),
        ("EvolvePoint", "当前进化点"),
        ("MaxEvolvePoint", "最大进化点"),
        ("TurnIndex", "当前回合数"),
        ("DamageDealtThisTurn", "本回合累计造成伤害"),
        ("CardsPlayedThisTurn", "本回合已打出卡牌数"),
        ("CardsPlayedThisMatch", "本局已打出卡牌数"),
    };

    public static readonly (string Key, string Zh)[] Compares =
    {
        ("Ge", "≥ 大于等于"),
        ("Gt", "＞ 大于"),
        ("Le", "≤ 小于等于"),
        ("Lt", "＜ 小于"),
        ("Eq", "= 等于"),
        ("Ne", "≠ 不等于"),
    };

    public static readonly (string Key, string Zh)[] StatOps =
    {
        ("Add", "增减"),
        ("Set", "设为"),
    };

    public static readonly (string Key, string Zh)[] CostOps =
    {
        ("Add", "增减"),
        ("Set", "设为"),
        ("Halve", "减半"),
    };

    public static readonly (string Key, string Zh)[] KeywordOps =
    {
        ("Grant", "给予"),
        ("Remove", "移除"),
    };

    /// <summary>
    /// 持续时间。键必须与 DurationKind 枚举逐字一致 ——
    /// 早先写的是 NextTurn，而枚举里叫 UntilEndOfOpponentTurn，
    /// Enum.TryParse 失败后静默回落成 Permanent，
    /// 于是「本回合 +2/+2」变成「永久 +2/+2」。
    /// </summary>
    public static readonly (string Key, string Zh)[] Durations =
    {
        ("Permanent", "永久"),
        ("ThisTurn", "本回合"),
        ("UntilEndOfOpponentTurn", "直到敌方回合结束"),
        ("UntilStartOfOwnTurn", "直到己方下个回合开始"),
        ("UntilEndOfNextOwnTurn", "直到己方下个回合结束"),
        ("NextOwnTurnOnly", "仅在己方下个回合中"),
        ("ThisMatch", "本局对战"),
    };

    public static readonly (string Key, string Zh)[] DamageAuraKinds =
    {
        ("TakenDelta", "受到的伤害增减"),
        ("TakenCap", "受到的伤害不能超过"),
        ("DealtDelta", "造成的伤害增减"),
        ("DealtCap", "造成的伤害不能超过"),
    };

    public static readonly (string Key, string Zh)[] SourceMasks =
    {
        ("All", "全部伤害"),
        ("Combat", "仅战斗伤害"),
        ("Ability", "仅能力伤害"),
    };

    public static readonly (string Key, string Zh)[] ModeKinds =
    {
        ("Choose", "玩家抉择"),
        ("Random", "随机选"),
        ("Sequence", "依次执行"),
        ("RandomUnused", "随机未使用"),
        ("SequenceUnused", "依次未使用"),
    };

    public static readonly (string Key, string Zh)[] ArithOps =
    {
        ("Add", "＋ 加"),
        ("Sub", "－ 减"),
        ("Mul", "× 乘"),
        ("Div", "÷ 除"),
        ("Mod", "％ 取余"),
    };

    public static readonly (string Key, string Zh)[] LoopKinds =
    {
        ("Times", "重复 N 次"),
        ("ForEach", "对每个目标"),
        ("RepeatUntil", "重复直到"),
    };

    /// <summary>可选状态。必须与 DiyBlockCompiler 的 bool_has_state 分支一一对应，
    /// 漏一项就意味着那个状态在积木端永远选不到（编译器支持 6 种，这里也必须是 6 种）。</summary>
    public static readonly (string Key, string Zh)[] States =
    {
        ("HasCrystallize", "有结晶效果"),
        ("Evolved", "已进化"),
        ("SuperEvolved", "已超进化"),
        ("Damaged", "已受伤"),
        ("Silenced", "已被沉默"),
        ("Destroyed", "已被破坏"),
        ("AttackedThisTurn", "本回合已攻击"),
        ("EnteredThisTurn", "本回合刚进场"),
        ("CostModified", "费用已被改变"),
        ("CurrentAttackHitLeader", "本次攻击命中主战者"),
        ("Enhanced", "以爆能强化打出"),
        ("Buffed", "处于能力攻防增益状态"),
        ("EvolveUnlocked", "已到达可进化回合"),
        ("SuperEvolveUnlocked", "已到达可超进化回合"),
        ("HasFuse", "带有融合"),
        ("HasLastWords", "带有谢幕曲"),
        ("HasOnSpellboost", "带有魔力增幅"),
        ("HasNecromancy", "带有唤灵/死灵术"),
        ("HasEarthRite", "带有土之秘术"),
        ("HasEnhance", "带有爆能强化"),
        ("HasSkyboundArt", "带有奥义"),
        ("HasSuperSkyboundArt", "带有解放奥义"),
        ("HasPrintedAbility", "带有卡面印刷能力"),
        ("HasAnyTrait", "持有任意兵种/类型"),
        ("Vengeance", "处于复仇状态"),
        ("Wrath", "处于狂乱状态"),
        ("Avarice", "处于渴望状态"),
        ("HasCountdown", "带有吟唱"),
    };


    /// <summary>目标孔位的三种来源。</summary>
    public static readonly (string Key, string Zh)[] TargetOps =
    {
        ("tgt_slot", "从槽位取（本卡 / 已选 / 生成物）"),
        ("tgt_leader", "主战者"),
        ("tgt_query", "从区域筛选（战场 / 手牌 / 牌组…）"),
    };

    /// <summary>数值孔位的可用形态。</summary>
    public static readonly (string Key, string Zh)[] NumOps =
    {
        ("num_const", "固定数值"),
        ("num_rand", "锁定随机数"),
        ("num_split", "计数器随机拆分"),
        ("num_counter", "计数器 / 能量点"),
        ("num_event_amount", "本次触发事件的数值"),
        ("num_event_secondary_amount", "本次触发事件的第二数值"),
        ("num_prop", "属性读取（攻击力 / 生命值 / 费用）"),
        ("num_count", "统计目标数量"),
        ("num_max_group", "同费卡牌最大张数"),
        ("num_arith", "四则运算"),
        // 179 号文档 C1：这四项 DiyBlockModel 早已支持编译与反编译，
        // 但调色盘与数值孔位没挂，玩家根本选不到。
        ("num_sum", "统计目标属性之和"),
        ("num_max_of", "取目标集合的属性最大值"),
        ("num_min_of", "取目标集合的属性最小值"),
        ("num_distinct", "统计不同卡名的种类数"),
        ("num_cond", "条件取值（满足取 A，否则取 B）"),
        ("num_extreme", "两值中的最大 / 最小"),
        ("num_clamp", "数值上下限钳制 (Clamp)"),
    };

    /// <summary>条件孔位的可用形态。</summary>
    public static readonly (string Key, string Zh)[] CondOps =
    {
        ("bool_compare", "数值比较（≥ ≤ = …）"),
        ("bool_exists", "存在满足条件的单位"),
        ("bool_other_than", "比较是否为同一目标"),
        ("bool_is_previous", "是否为前一步选中目标"),
        ("bool_has_kw", "拥有某关键词"),
        ("bool_has_trait", "拥有某兵种"),
        ("bool_shares_trait", "与参照目标共享兵种"),
        ("bool_has_accelerate", "有激奏效果"),
        ("bool_keyword_gained", "本次获得某关键词"),
        ("bool_has_fanfare", "有入场曲效果"),
        ("bool_has_clan", "属于某职业"),
        ("bool_has_state", "处于某状态（已进化…）"),
        ("bool_has_card_name", "卡名为指定名称/同名"),
        ("bool_has_pack", "属于指定卡包"),
        ("bool_deck_rule", "牌库构筑条件（宇宙/全偶/全奇）"),
        ("bool_and", "同时满足全部"),
        ("bool_or", "满足任意一个"),
        ("bool_not", "不满足"),
        ("bool_false", "永远不成立"),
    };
    /// <summary>把内部值翻成中文标签；没登记的返回原值，不印空白。</summary>
    public static string Zh((string Key, string Zh)[] table, string key)
    {
        if (table == null || key == null) return key ?? "";
        foreach (var (k, z) in table)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return z;
        return key;
    }

    /// <summary>反查：中文标签 → 内部值（下拉框回写用）。</summary>
    public static int IndexOf((string Key, string Zh)[] table, string key)
    {
        if (table == null || key == null) return -1;
        for (int i = 0; i < table.Length; i++)
            if (string.Equals(table[i].Key, key, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
