using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.KernelV3.Battle;

// ============================================================================
// 战斗状态 —— IVmWorld 的真实实现
//
// 它持有两个绝对对等的 PlayerState，是唯一的规则权威。
// MemoryWorld 只是自测用的假世界，这个才是真正跑对局的世界。
//
// 三条不变量（写死在代码里，不是文档）：
//   1. 任何操作只影响 PlayerId 指定的那个玩家，绝不「顺带」改对手
//   2. 区域容量在进入时检查，超限直接去墓地/消失，不触发入场事件
//   3. 只有被「破坏」才触发 OnDestroy 并让 shadow+1；放逐/回手/变形都不算
// ============================================================================

public sealed partial class BattleState : IVmWorld
{
    public PlayerState[] Players { get; } = new PlayerState[2];

    /// <summary>当前回合玩家（0 或 1）。</summary>
    public int ActivePlayer { get; set; }

    /// <summary>
    /// 当前交战对：超进化溢出 1 点伤害必须抢在谢幕曲之前结算
    /// （76-c 3.2 第 4 / 10 步）。
    ///
    /// 由 CombatResolver 在战斗开始时写入、结束时清空。置上之后，
    /// DestroyEntity / DestroyByState 一旦破坏这个防守方，就在发出
    /// OnDestroy **之前**立即结算那 1 点飞脸伤害并锁存胜负 ——
    /// 否则 Strike:/Clash: 的能力击杀会让谢幕曲先把主战者奶回来，
    /// 斩杀就逃走了（179 号文档 P0-4）。
    /// </summary>
    public RuntimeEntity CurrentCombatAttacker { get; set; }
    public RuntimeEntity CurrentCombatDefender { get; set; }

    /// <summary>
    /// 当前交战使用的 CombatResolver。
    ///
    /// 超进化溢出 1 点必须走**统一伤害管线**（屏障 / 减伤 / 伤害上限 /
    /// OnDamaged / Wrath 计数 / 本回合伤害累计），而不是在 BattleState 里
    /// 裸扣 Life。裸扣会直接穿透主战者身上的屏障与减伤护盾
    /// （180 号文档 A1）。
    /// </summary>
    public CombatResolver CurrentCombat { get; set; }

    /// <summary>回合数，先手第 1 回合开始计。</summary>
    public int TurnNumber { get; set; }

    public int PlayerTurnNumber(int playerId) => TurnNumber + Players[playerId].ExtraTurnsStarted;

    /// <summary>
    /// 计算随从进入战场时的召唤失调时间戳。
    /// 若在对手回合进场（ActivePlayer != owner），返回 PlayerTurnNumber(owner) - 1，
    /// 确保无论先手还是后手，轮到拥有者下一回合时均无召唤失调、可直接攻击。
    /// </summary>
    internal int EnteredTurnFor(int owner)
        => (ActivePlayer >= 0 && owner != ActivePlayer) ? PlayerTurnNumber(owner) - 1 : PlayerTurnNumber(owner);

    private int _winnerByEffect = -1;

    public void WinMatch(int playerId)
    {
        if (playerId is (0 or 1) && Winner() == -1)
            _winnerByEffect = playerId;
    }

    public int Winner()
    {
        if (_winnerByEffect != -1) return _winnerByEffect;

        var p0 = Players[0];
        var p1 = Players[1];
        bool p0Lose = IsLoser(p0) || p1.WonByVictoryCard;
        bool p1Lose = IsLoser(p1) || p0.WonByVictoryCard;
        if (p0Lose && p1Lose) return -2;
        if (p1Lose) return 0;
        if (p0Lose) return 1;
        return -1;
    }

    private static bool IsLoser(PlayerState p)
        => p.LostByLifeOut || p.Leader is { Life: <= 0 } || p.LostByDeckOut;

    public void GrantExtraTurns(int playerId, int count)
    {
        if (playerId is not (0 or 1) || count <= 0) return;
        var player = Players[playerId];
        player.PendingExtraTurns = (int)Math.Min(int.MaxValue, (long)player.PendingExtraTurns + count);
    }

    internal void ResetTurnProgress()
    {
        TurnNumber = 0;
        _winnerByEffect = -1;
        foreach (var player in Players)
        {
            player.PendingExtraTurns = 0;
            player.ExtraTurnsStarted = 0;
            player.ReplacedDeckName = null;
            player.ReplacedDeckMinEntityId = 0;
            player.ReplacedDeckEpoch = 0;
            player.ReplacedDeckBaseCardIds.Clear();
        }
    }

    public GameSchema Schema { get; }
    public DeckDefTable DeckDefs { get; internal set; } = DeckDefTable.CreateDefault();
    public Random Rng { get; }

    /// <summary>
    /// 卡池级主战者计数器定义（含回合生命周期）。
    /// 由 CardPoolRuntime 在创建 BattleState 时注入；
    /// TurnRunner.StartTurn 按 Lifecycle 驱动它们。
    /// </summary>
    public IReadOnlyList<ShadowverseFan.KernelV3.Packs.PoolCounterDef> PoolCounterDefs { get; set; }
        = Array.Empty<ShadowverseFan.KernelV3.Packs.PoolCounterDef>();

    private readonly Dictionary<int, CardDef> _cardPool = new();
    private readonly List<RuntimeEntity> _all = new();
    private readonly Dictionary<int, (RuntimeEntity Pilot, bool PreserveState)> _maneuvers = new();
    // 第三个字段是期限：授予能力也支持「直到回合结束」，
    // 没有它，本回合授予的能力到了下回合依然生效。
    private readonly List<(RuntimeEntity e, AbilityDef ab, DurationKind dur, int casterPid)> _granted = new();
    private readonly List<(int playerId, SymbolId<CounterTag> ctr, AbilityDef ab)> _grantedCounters = new();
    private int _nextEntityId = 1;
    private long _nextBoardEntryOrder = 1;

    private readonly bool _loadInstalledContent;
    public bool CaptureBattleLogs { get; init; } = true;

    public BattleState(GameSchema schema = null, int seed = 0, MatchRules rules = null,
        bool loadInstalledContent = true)
    {
        _loadInstalledContent = loadInstalledContent;
        Schema = schema ?? GameSchema.CreateDefault();
        // 默认标准规则：所有现有测试不传 rules，行为与改造前完全一致。
        Rules = rules ?? MatchRules.CreateStandard();
        // 编译器要读阈值，而它只拿得到 Schema —— 这里把规则同步过去。
        Schema.Rules = Rules;
        Rng = seed == 0 ? new Random() : new Random(seed);
        Players[0] = new PlayerState { PlayerId = 0 };
        Players[1] = new PlayerState { PlayerId = 1 };

        // 规则里声明的上限必须落到 Schema.CounterLimits，
        // 否则 WriteCounter 的钳制仍按内置值走 —— 改了规则却不生效。
        Schema.CounterLimits["pp"] = (0, Math.Max(Rules.MaxPpCap, Rules.InitialMaxPp));
        Schema.CounterLimits["max_pp"] = (0, Math.Max(Rules.MaxPpCap, Rules.InitialMaxPp));
        Schema.CounterLimits["ep"] = (0, Rules.MaxEpCap);
        Schema.CounterLimits["sep"] = (0, Rules.MaxSepCap);

        // 具名牌组优先从 data/packs 加载（与内置回落表合并：同名时卡包覆盖）。
        // 少了这一步，卡包里定义的「自定义牌组」在换牌库时仍然查不到。
        try
        {
            var packsRoot = _loadInstalledContent ? Packs.CardPackLoader.ResolvePacksRoot() : null;
            if (packsRoot != null)
            {
                var all = Packs.CardPackLoader.LoadAll(packsRoot);

                // 牌组成员通常按**卡名**写（跨包引用必须如此），
                // 所以要先建一张「卡名 → 卡号」表再解析。
                // 只认 CardId 会让按名写的牌组整个丢掉，表现为
                // 「未定义的具名牌组: [a deck of 40 cards]」。
                var nameToId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var pk in all)
                    foreach (var c in pk.Cards)
                        if (c.CardId > 0 && !string.IsNullOrEmpty(c.NameEng))
                            nameToId[c.NameEng] = c.CardId;

                var packed = new DeckDefTable();
                foreach (var pk in all)
                {
                    foreach (var nd in pk.NamedDecks)
                    {
                        var entries = new List<DeckEntry>();
                        foreach (var e in nd.Entries)
                        {
                            int id = e.CardId;
                            if (id <= 0 && !string.IsNullOrEmpty(e.CardName)
                                && nameToId.TryGetValue(e.CardName, out var resolved))
                                id = resolved;
                            if (id > 0) entries.Add(new DeckEntry(id, e.Copies));
                        }
                        if (entries.Count > 0) packed.Register(nd.DeckName, entries);
                    }
                }
                // 卡包里的定义合并进回落表：卡包优先，但回落里独有的（如占位牌组）保留。
                var merged = DeckDefTable.CreateDefault();
                foreach (var name in packed.Names())
                    merged.Register(name, packed.TryGet(name));
                DeckDefs = merged;
            }
        }
        catch
        {
            // 读不到卡包就用回落表：卡包是可选内容，不是运行前提。
        }

        // 可堆叠资源规格在**构造时就注册**，不等到 RegisterBuiltinTokens。
        // 规格描述的是「计数器怎么绑定护符」，属于规则而非卡；
        // 放在注册卡时才做，会让只用 SpawnCard 布置的测试拿不到规格，
        // 表现为「土之印不合并、也不受保护」。
        RegisterCoreStackSpecs();
    }

    /// <summary>
    /// 本局的规则集。
    ///
    /// 20 血、5 格、7 觉醒、10 费上限、第 5 回合解锁进化……
    /// 这些常数过去散落在引擎各处写死；现在统一从这里读，
    /// DIY 卡池才能真正做到「不改引擎就改规则」。
    /// </summary>
    public MatchRules Rules { get; }

    /// <summary>
    /// 本局的先手玩家（0/1）。
    /// TurnNumber 的递增靠它判断「这是不是本局第一个回合」——
    /// 写死 playerId == 0 会让「玩家 1 先手」的开局把 TurnNumber 卡在 0。
    /// </summary>
    public int FirstPlayer { get; set; } = 0;

    /// <summary>
    /// 本局所属的卡池视图（发现与随机生成要查它）。
    ///
    /// 可以为 null —— 那时发现类效果会直接报「本局未绑定卡池」，
    /// 而不是静默生成一张白卡。宁可炸得清楚，也不要悄悄错。
    /// </summary>
    public Packs.CardPool Pool { get; set; }

    /// <summary>本局可发现的候选卡（标准发现查 Pool，混沌发现查 Catalog）。</summary>
    /// <summary>
    /// 某区域的容量上限。
    ///
    /// 之前到处直接调静态的 PlayerState.Capacity(zone)/MaxBoard/MaxHand，
    /// 那些是写死的 5/9/5 —— MatchRules 里改了参数毫无作用。
    /// </summary>
    public int CapacityOf(ZoneRef z) => z switch
    {
        ZoneRef.Board => Rules.MaxBoardSize,
        ZoneRef.Hand => Rules.MaxHandSize,
        ZoneRef.CrestArea => Rules.MaxCrestSize,
        _ => PlayerState.Capacity(z),
    };

    /// <summary>
    /// 发现候选池。
    ///
    /// 126 轮起**放弃跨卡池「混沌发现」**：无论 chaos 参数为何，
    /// 一律只从当前对局启用的卡池取候选。
    /// 理由：混沌发现会引入未启用卡包的外部卡，既难维护，又会在联机中
    /// 破坏赛制纯净性（对手没有这张卡，防作弊快照也对不上）。
    /// chaos 参数保留以兼容既有调用点，但不再产生任何分支差异。
    /// </summary>
    public IEnumerable<Ast.CardDef> EnumerateDiscoverPool(bool chaos, bool includeTokens = false)
    {
        if (Pool == null) yield break;
        foreach (var c in Pool.EnumerateCurrentPoolDiscover(includeTokens)) yield return c;
    }

    /// <summary>
    /// 开局扫描信仰（R-1.2 / c-2.1 第 2 步）。
    /// 牌组里每张「带信仰能力」的卡，在开局就在纹章区生成一个对应信仰实体，
    /// 初始信仰值 = 0。同名信仰只生成一个。
    /// 只有开局就在牌组里的卡才会生成信仰，对战中途加入的不算。
    /// </summary>
    public void SetupFaith()
    {
        var faithKey = Schema.Counter("faith");
        for (int pid = 0; pid < 2; pid++)
        {
            var p = Players[pid];
            var seen = new HashSet<int>();
            foreach (var card in p.Deck)
            {
                if (card.Def == null) continue;
                if (!DefinesFaith(card.Def)) continue;
                if (!seen.Add(card.Def.CardId)) continue;

                // 信仰实体用 Faith 卡种（不是 Crest），
                // 这样「纹章相关效果」会自然排除它。
                int fid = FaithEntityIdBase + card.Def.CardId;
                if (!_cardPool.ContainsKey(fid))
                {
                    // 优先用主人卡内嵌的定义（带 Abilities）：
                    // 卡面正文只写「信仰」，它的效果文本在主人卡的 alt_modes 里。
                    // 不接这条，开局生成的信仰就是个没有能力的空壳。
                    var fd = card.Def.FaithDef;
                    int artId = card.Def.ArtCardId > 0 ? card.Def.ArtCardId : card.Def.CardId;
                    _cardPool[fid] = fd != null
                        ? new CardDef
                        {
                            CardId = fid,
                            ArtCardId = artId,
                            Name = fd.Name ?? card.Def.Name,
                            Kind = CardKind.Faith,
                            BaseCost = fd.BaseCost,
                            Abilities = fd.Abilities,
                            InnateKeywords = fd.InnateKeywords,
                            InnateCounters = fd.InnateCounters,
                            SourceText = fd.SourceText,
                        }
                        : new CardDef
                        {
                            CardId = fid,
                            ArtCardId = artId,
                            Name = card.Def.Name,
                            Kind = CardKind.Faith,
                            BaseCost = 0,
                        };
                }
                var fe = CreateEntity(fid, ZoneRef.CrestArea, pid);
                if (fe == null) continue;
                fe.IsFaith = true;
                fe.FaithOwner = pid;
                // 信仰是整局永驻面板资源，没有吟唱倒计时。
                // MountInnateProperties 可能按 FaithDef 的 CostSpec 挂上 countdown，
                // 那会让它在 StepCrestArea 里逐回合递减并最终消失。先剔掉。
                fe.Counters.Remove(Schema.Counter("countdown"));
                fe.Counters[faithKey] = 0;
            }
        }
    }

    /// <summary>该卡是否定义了信仰（卡面提到 faith）。</summary>
    /// <remarks>internal 而非 private：决定化克隆需要复用同一判定来约束信仰卡采样，
    /// 复制一份等价逻辑会造成两处判定漂移。</remarks>
    internal static bool DefinesFaith(CardDef def)
    {
        if (def == null) return false;

        // 铁律：只要卡片挂了 FaithDef（来自 alt_modes 或 DIY 关联信仰），就定义了信仰。
        // 《古旧天晶》的正文一个 faith 都没提——信仰完整写在它的 alt_modes 里，
        // 只扫 Abilities 会漏掉它，开局连信仰图标都不生成。
        if (def.FaithDef != null) return true;

        if (def.Abilities == null) return false;
        foreach (var ab in def.Abilities)
        {
            if (ab == null) continue;
            if (MentionsFaith(ab.Condition)) return true;
            foreach (var n in ab.Body ?? Array.Empty<EffectNode>())
                if (MentionsFaithNode(n)) return true;
        }
        return false;
    }

    private static bool MentionsFaithNode(EffectNode n)
    {
        if (n == null) return false;
        if (MentionsFaithNum(ReflectNum(n))) return true;
        // 必须递归进复合节点：「Reduce your faith's value by 10 to ...」
        // 现在整段被包在 ConditionalNode 里（资源不足时不许白嫖），
        // 只看顶层节点会把这张卡判成「不用信仰」，SetupFaith 于是不生成信仰实体。
        if (n is ConditionalNode c)
            return MentionsFaithBool(c.Condition)
                || (c.Then ?? Array.Empty<EffectNode>()).Any(MentionsFaithNode)
                || (c.Else ?? Array.Empty<EffectNode>()).Any(MentionsFaithNode);
        return false;
    }

    /// <summary>条件表达式里是否引用了 faith 计数器。</summary>
    private static bool MentionsFaithBool(BoolExpr b) => b switch
    {
        null => false,
        CompareExpr cmp => MentionsFaithNum(cmp.Left) || MentionsFaithNum(cmp.Right),
        AndExpr and => (and.Items ?? Array.Empty<BoolExpr>()).Any(MentionsFaithBool),
        OrExpr or => (or.Items ?? Array.Empty<BoolExpr>()).Any(MentionsFaithBool),
        _ => false,
    };

    private static NumExpr ReflectNum(EffectNode n) => n switch
    {
        // ModifyCounterNode 的 Counter 就是目标计数器：指向 faith 就说明该卡用到信仰。
        // 不能去 Delta 里找 —— "Reduce your faith's value by 10" 的 Delta 是算术式。
        ModifyCounterNode mc => mc.Counter.Name == "faith"
            ? NumExpr.Ctr(mc.Counter)
            : mc.Delta,
        RestoreLifeNode r => r.Amount,
        AdjustLifeNode a => a.Value,
        _ => null,
    };

    private static bool MentionsFaithNum(NumExpr e)
    {
        if (e == null) return false;
        if (e.Op == NumOp.Counter && e.Counter.Name == "faith") return true;
        if (e.Args != null) foreach (var a in e.Args) if (MentionsFaithNum(a)) return true;
        return false;
    }

    private static bool MentionsFaith(BoolExpr b)
    {
        if (b is CompareExpr c) return MentionsFaithNum(c.Left) || MentionsFaithNum(c.Right);
        if (b is AndExpr a) return a.Items.Any(MentionsFaith);
        if (b is OrExpr o) return o.Items.Any(MentionsFaith);
        return false;
    }

    // ---------- 卡池 ----------    // ---------- 卡池 ----------

    /// <summary>
    /// 效果召唤时「卡池里找不到定义」的次数。
    ///
    /// 正常对局必须恒为 0。它非零说明有衍生卡没注册 ——
    /// 这类失败本身不会抛异常，只会静默生成空壳实体，
    /// 所以必须有一个可断言的计数把它暴露出来。
    /// </summary>
    public int UnresolvedSpawnCount { get; private set; }

    public void RegisterCard(CardDef def)
    {
        if (def != null) _cardPool[def.CardId] = def;
    }

    /// <summary>
    /// 注册引擎内置的衍生卡与官方具名牌组卡。
    ///
    /// 这些都是「效果会生成、但玩家牌组里没有」的卡：
    /// 召唤出来的 Fairy / Bat / 神器分档卡、土之印与线索护符、
    /// 以及 Apocalypse Deck 的四张。不注册的话：
    ///   · SpawnCard 拿不到 CardDef，造出 Def == null 的空壳实体
    ///   · 换牌库后抽上来的卡打不出去
    ///   · 召唤出的 Fairy 没有 Pixie 兵种，纹章监听不到
    ///
    /// 幂等：重复调用只会覆盖成同一份定义。
    /// </summary>
    /// <summary>
    /// 衍生卡的真实卡面文本。为空表示它本来就没有效果。
    ///
    /// 不挂这些文本，衍生法术就是白板：打出去什么都不发生，
    /// 而「什么都没发生」与「效果生效了但没观测到」在测试里长得一模一样，
    /// 是最容易蒙混过关的一类空白。
    /// </summary>

    public void RegisterBuiltinTokens(Lang.Lexicon lex = null)
    {
        if (!_loadInstalledContent) return;

        void Token(int id, string name, CardKind kind, int cost, int atk, int life,
                   string[] traits, string packText, params string[] keywords)
        {
            if (_cardPool.ContainsKey(id)) return;
            var trs = new List<SymbolId<TraitTag>>();
            foreach (var t in traits ?? Array.Empty<string>()) trs.Add(Schema.Trait(t));
            var kws = new List<SymbolId<KeywordTag>>();
            foreach (var k in keywords ?? Array.Empty<string>()) kws.Add(Schema.Keyword(k));

            // 有卡面文本的衍生卡必须真的编译出能力 —— 否则它是个白板，
            // 而「白板」与「效果已生效但没观测到」在测试里无法区分。
            //
            // 文本只取卡包里写的：衍生卡与普通卡同源，没有内置回落表。
            IReadOnlyList<Ast.AbilityDef> abilities = Array.Empty<Ast.AbilityDef>();
            string text = null;
            // 文本只从卡包取：衍生卡与普通卡同源，没有内置回落表。
            string src = string.IsNullOrWhiteSpace(packText) ? null : packText;
            if (lex != null && !string.IsNullOrWhiteSpace(src))
            {
                text = src;
                var r = new Lang.EnglishCompiler(lex).Compile(src, null, name, id);
                if (r.Errors.Count == 0) abilities = r.Abilities;
            }

            RegisterCard(new CardDef
            {
                CardId = id, Name = name, Kind = kind,
                BaseCost = cost, BaseAttack = atk, BaseLife = life,
                Traits = trs, InnateKeywords = kws,
                Abilities = abilities, SourceText = text,
            });
        }

        // 从 packs/*/pack.json 加载衍生卡（引擎零硬编码卡牌）。
        // 读不到就是没有卡：衍生卡与普通卡同源，不存在内置定义。
        var tokens = LoadTokenEntriesFromPacks();
        foreach (var t in tokens)
        {
            // params string[] 必须用展开语法传，直接丢数组会被当成单个参数。
            Token(t.id, t.name, t.kind, t.cost, t.atk, t.life, t.traits,
                  t.text, t.keywords ?? Array.Empty<string>());
        }
    }

    /// <summary>
    /// 从 packs 目录读取全部卡包，取出衍生卡条目。
    ///
    /// 读不到就回落到内置表 —— 但回落不是「无所谓」：
    /// 它意味着「引擎又退回硬编码」，只是不至于让测试挂掉。
    /// </summary>
    private List<(int id, string name, CardKind kind, int cost, int atk, int life,
                  string[] traits, string[] keywords, string text)> LoadTokenEntriesFromPacks()
    {
        var list = new List<(int, string, CardKind, int, int, int, string[], string[], string)>();
        try
        {
            var root = Packs.CardPackLoader.ResolvePacksRoot();
            if (root != null)
            {
                foreach (var pack in Packs.CardPackLoader.LoadAll(root))
                {
                    // 卡包里的可堆叠资源规格一并注册（核心包声明 earth_sigil / clues）。
                    foreach (var spec in pack.StackableAmulets)
                        Schema.StackableAmulets[spec.CounterName] = spec;

                    foreach (var c in pack.Cards)
                    {
                        if (!c.IsToken) continue;
                        // 关键词必须从卡包读出来。之前这里是一个空列表 + 一句
                        // 「关键词字段单独存在」的注释，结果守护魔像丢了【守护】、
                        // 寂静骑士丢了【疾驰】—— 卡面中文完全正常，查不出来。
                        list.Add((c.CardId, c.NameEng, c.Kind, c.Cost, c.Attack, c.Life,
                                  c.Traits.ToArray(), c.Keywords.ToArray(), c.Text));
                    }
                }
            }
        }
        catch
        {
            // 读卡包失败时静默回落到内置表：卡包是可选内容，不是运行前提。
        }

        // 没有任何回落表：衍生卡与其他卡一样，只能来自卡包。
        // 读不到 data/packs 就是真的没有卡，而不是「退回一套内置定义」。
        return list;
    }

    /// <summary>注册核心包的两条可堆叠护符规格（幂等）。</summary>
    private void RegisterCoreStackSpecs()
    {
        if (Schema.StackableAmulets.ContainsKey("earth_sigil")) return;

        Schema.StackableAmulets["earth_sigil"] = new StackableAmuletSpec(
            CounterName: "earth_sigil",
            DefaultTokenCardId: MagicSedimentCardId,
            MatchTraitName: "土之印",          // 补齐土之印兵种匹配（178 号文档 8.2）
            MergePolicy: StackMergePolicy.AbsorbQuietly,
            ProtectedFromAbilities: true);

        Schema.StackableAmulets["clues"] = new StackableAmuletSpec(
            CounterName: "clues",
            DefaultTokenCardId: ClueDefaultCardId,
            MatchTraitName: "证据",            // 线索按兵种认同类（换过卡面也算）
            MergePolicy: StackMergePolicy.BanishOld,
            ProtectedFromAbilities: true);
    }

    public CardDef CardDefOf(int cardId)
    {
        if (_cardPool.TryGetValue(cardId, out var d)) return d;

        // 回退到全量宇宙总表：混沌发现可能选中「未启用卡包」里的卡，
        // 那只查本局的 _cardPool 会拿到 null —— 于是造出 Def == null 的白板空壳
        // 并让 UnresolvedSpawnCount 递增。
        var fromCatalog = Pool?.Catalog?.TryGetCard(cardId);
        if (fromCatalog != null)
        {
            _cardPool[cardId] = fromCatalog;      // 顺手登记，后续不再回退
            return fromCatalog;
        }
        return null;
    }

    // ---------- 计数器：一律按绝对玩家编号 ----------

    /// <summary>
    /// 检查并触发该玩家的进化 / 超进化解锁。
    ///
    /// 解锁前 EP / SEP 恒为 0，且任何能力都无法给予或回复 ——
    /// 否则「若已解锁超进化」这类条件在第 1 回合就判真，
    /// 而「回复 1 点进化点」也能提前把豆加上去。
    ///
    /// 在 StartTurn 里主动调一次；ReadCounter / WriteCounter 里再惰性调一次，
    /// 兼容单元测试直接改 TurnNumber 而不走 StartTurn 的场景。
    /// </summary>
    public void CheckAndUnlockEvolution(int playerId)
    {
        if (playerId is < 0 or > 1) return;
        var p = Players[playerId];

        int playerTurn = PlayerTurnNumber(playerId);
        int epTurn = Rules.EvolveUnlockTurn(playerId, FirstPlayer);
        if (!p.EpUnlocked && (playerTurn > epTurn
            || (playerTurn == epTurn && ActivePlayer == playerId)))
        {
            p.EpUnlocked = true;
            var epKey = Schema.Counter("ep");
            p.Counters[epKey.Id] = Schema.ClampCounter(epKey, p.InitialEpToGrant);
        }

        int sepTurn = Rules.SuperEvolveUnlockTurn(playerId, FirstPlayer);
        if (Rules.SuperEvolutionEnabled && !p.SepUnlocked && (playerTurn > sepTurn
            || (playerTurn == sepTurn && ActivePlayer == playerId)))
        {
            p.SepUnlocked = true;
            var sepKey = Schema.Counter("sep");
            p.Counters[sepKey.Id] = Schema.ClampCounter(sepKey, p.InitialSepToGrant);
        }
    }

    /// <summary>该玩家本局是否已到达进化解禁时点（与当前剩余 EP 无关）。</summary>
    public bool IsEvolveUnlocked(int playerId)
    {
        if (playerId is < 0 or > 1) return false;
        CheckAndUnlockEvolution(playerId);
        return Players[playerId].EpUnlocked;
    }

    /// <summary>该玩家本局是否已到达超进化解禁时点（与当前剩余 SEP 无关）。</summary>
    public bool IsSuperEvolveUnlocked(int playerId)
    {
        if (playerId is < 0 or > 1 || !Rules.SuperEvolutionEnabled) return false;
        CheckAndUnlockEvolution(playerId);
        return Players[playerId].SepUnlocked;
    }

    public int ReadCounter(int playerId, SymbolId<CounterTag> counter)
    {
        if (playerId < 0 || playerId > 1) return 0;

        // Rally (N) 的计数器名在两侧不一致：
        //   编译期（EnglishCompiler）写的是 "match_play"
        //   运行期（TurnRunner / MatchRunner / 本类）累加的是 "rally"
        // 于是全卡池所有 Rally (N) 条件在运行时永远读到 0、永不满足。
        // 这里做别名转发，而不是去改 AST 打印字符串（那会打翻一批文档验收断言）。
        if (counter.IsValid && string.Equals(counter.Name, "match_play", StringComparison.Ordinal))
            counter = Schema.Counter("rally");

        // 解锁前一律读成 0：条件判定不该看到未解锁的点数。
        if (counter.IsValid && counter.Name == "ep")
        {
            CheckAndUnlockEvolution(playerId);
            if (!Players[playerId].EpUnlocked) return 0;
        }
        else if (counter.IsValid && counter.Name == "sep")
        {
            if (!Rules.SuperEvolutionEnabled) return 0;
            CheckAndUnlockEvolution(playerId);
            if (!Players[playerId].SepUnlocked) return 0;
        }

        // 信仰值住在信仰实体身上，不在玩家身上。
        // 这样做的好处：信仰占纹章区一格、同名唯一、而且可以单独被授予能力，
        // 同时不会被「纹章造成伤害」这类效果误伤。
        var faith = FindFaith(playerId);
        if (faith != null && counter.Name == "faith")
            return faith.Counters.TryGetValue(counter, out var fv) ? fv : 0;

        if (counter.Name == "earth_sigil")
        {
            var sigil = FindEarthSigil(playerId);
            return sigil != null && sigil.Counters.TryGetValue(counter, out var sv) ? sv : 0;
        }
        if (counter.Name == "clues")
        {
            var clue = FindClue(playerId);
            return clue != null && clue.Counters.TryGetValue(counter, out var cv) ? cv : 0;
        }
        // crest 作为玩家级读取时，语义是「你有几个纹章」——
        // 以纹章区里的实体个数为准，不读那个镜像计数器。
        //
        // **必须排除信仰**：信仰与纹章共用纹章区（两者都占一格、都同名唯一），
        // 但 76-c 第一章明写「在卡牌文本判定中，纹章不包括信仰」。
        // 不排除的话，3 纹章 + 1 信仰会读成 4，所有「你有 N 个纹章」都偏大。
        if (counter.Name == "crest")
            return Players[playerId].CrestArea.Count(e => e != null && !e.IsFaith);

        return Players[playerId].Counters.TryGetValue(counter.Id, out var v) ? v : 0;
    }

    public void WriteCounter(int playerId, SymbolId<CounterTag> counter, int value)
    {
        if (playerId < 0 || playerId > 1) return;

        if (counter.Name == "max_pp" && value < ReadCounter(playerId, counter)
            && HasEffectiveKeyword(Players[playerId].Leader, Schema.Keyword("cannot_reduce_pp"))) return;

        // 解锁前无论谁想加 EP / SEP 都拦下并清零 ——
        // 只把开局点数设成 0 是不够的，「回复 1 点进化点」照样能加上去。
        if (counter.IsValid && counter.Name == "ep")
        {
            CheckAndUnlockEvolution(playerId);
            if (!Players[playerId].EpUnlocked)
            {
                Players[playerId].Counters[counter.Id] = 0;
                return;
            }
        }
        else if (counter.IsValid && counter.Name == "sep")
        {
            CheckAndUnlockEvolution(playerId);
            if (!Rules.SuperEvolutionEnabled || !Players[playerId].SepUnlocked)
            {
                Players[playerId].Counters[counter.Id] = 0;
                return;
            }
        }
        var faith = FindFaith(playerId);
        if (faith != null && counter.Name == "faith")
        {
            faith.Counters[counter] = Schema.ClampCounter(counter, value);
            return;
        }

        // 土之印 / 线索的层数都住在场上的护符实体上（R-6.2）。
        // 写入时若没有护符且值 > 0，先召唤一个。
        if (counter.Name == "earth_sigil" || counter.Name == "clues")
        {
            bool isSigil = counter.Name == "earth_sigil";
            var holder = isSigil ? FindEarthSigil(playerId) : FindClue(playerId);
            int clamped = Schema.ClampCounter(counter, value);

            if (holder == null)
            {
                if (clamped <= 0) { Players[playerId].Counters[counter.Id] = 0; return; }
                holder = isSigil ? SummonEarthSigil(playerId) : SummonClue(playerId);
                if (holder == null || holder.Zone != ZoneRef.Board)
                {
                    Players[playerId].Counters[counter.Id] = 0;
                    return;
                }
            }

            holder.Counters[counter] = clamped;
            Players[playerId].Counters[counter.Id] = clamped;

            // 层数归 0：护符立即破坏
            if (clamped <= 0) DestroyEntity(holder, byRule: true);
            return;
        }

        // 钳制到该计数器自己的范围（pp 0..10 / ep 0..2 …）
        Players[playerId].Counters[counter.Id] = Schema.ClampCounter(counter, value);
    }

    /// <summary>Magic Sediment（土之印衍生护符，90031210）。
    /// 场上最多只存在 1 个；Gain N earth sigils 若场上已有，直接给它加层；
    /// 若没有，召唤一个层数为 N 的 Magic Sediment。</summary>
    public const int MagicSedimentCardId = 90031210;

    /// <summary>默认 Clue 护符：Divine Evidence（90001210）。</summary>
    public const int ClueDefaultCardId = 90001210;

    /// <summary>信仰实体的卡 ID 偏移量，避免与真实卡冲突。</summary>
    public const int FaithEntityIdBase = 900000;

    /// <summary>
    /// <summary>
    /// 用给定的 CardDef 直接造一个纹章实体（不查卡池）。
    ///
    /// 纹章与主人卡共用卡号时，卡池里存的是主人卡的随从定义；
    /// 走 CreateEntity(cardId) 会把随从当纹章。这里显式用传入的 def。
    /// </summary>
    private RuntimeEntity CreateCrestEntity(int cardId, CardDef def, ZoneRef zone, int playerId)
    {
        if (def == null) return null;
        var e = new RuntimeEntity
        {
            EntityId = AllocateEntityId(),
            EntrySerial = 1,
            Def = def,
            PlayerId = playerId,
            Zone = zone,
            Attack = def.BaseAttack,
            Life = def.BaseLife,
            Cost = def.BaseCost,
        };
        e.MaxLife = e.Life;
        // 与 CreateEntity 保持一致：装配卡面常驻属性（兵种/关键词/初始计数器/
        // PassiveAura/Countdown），并登记进 _all 活体。
        // 漏了 MountInnateProperties 纹章就没有自己的兵种与关键词；
        // 漏了 _all.Add 则 GetLive 找不到它，按区域解析全部落空。
        MountInnateProperties(e);
        _all.Add(e);
        PlaceInZone(e, zone, playerId);
        if (zone == ZoneRef.Deck && _deckBatchDepth[playerId] == 0)
            SyncResonanceBaseline(playerId);
        return e;
    }

    /// <summary>
    /// 获得一个纹章（R-6.2）。
    /// 纹章不是普通召唤：它自有同名唯一与区域上限两道门槛，
    /// 而且两道都是「安静失败」——不进墓地、不触发任何事件。
    /// </summary>
    public RuntimeEntity GainCrest(int cardId, string cardName, int playerId, CardDef crestDef = null)
    {
        if (playerId is < 0 or > 1) return null;

        CardDef def = null;

        // 优先用主人卡内嵌的定义：那是唯一带 Abilities 的来源。
        // 没有它才会退到卡池按名字查 —— 而那一步有两个已知陷阱：
        //   1. 查到的多半是空壳，纹章拿得到但没有能力；
        //   2. 若卡池里存在**同名随从**（Aria, Lady of the Woods 就是），
        //      会把随从本体当成纹章塞进纹章区，卡种、身材全错。
        if (crestDef != null)
        {
            // 树章必须有自己的号段 id，**绝不能沿用主人卡的 CardId**：
            // Aria 的随从卡与她的纹章同名不同物，共用 id 会让 CreateEntity
            // 从卡池取到随从定义 —— 纹章的 Abilities 直接变成空。
            // 一律走 ResolveCrestCardId 合成（它在同一卡名下是幂等的）。
            // 纹章与主人卡**同 ID**：两者本就同名，且纹章定义只存在于
            // 主人卡的 CrestDef 里，不参与卡池编号，因此不存在号冲突。
            // 卡号是唯一真相，不再拿名字做哈希反推。
            //
            // 前提：绝不能用 _cardPool[主人的号] = 纹章定义 去覆盖随从定义，
            // 否则之后召唤该随从会拿到纹章。实体在这里直接构造，不查卡池。
            int synth = crestDef.CardId > 0 ? crestDef.CardId : cardId;
            if (synth <= 0)
                synth = ResolveCrestCardId(crestDef.Name ?? cardName ?? CrestFallbackName);
            if (synth <= 0) return null;
            def = crestDef.CardId == synth
                ? crestDef
                : new CardDef
                {
                    CardId = synth,
                    Name = crestDef.Name,
                    Kind = crestDef.Kind,
                    BaseCost = crestDef.BaseCost,
                    BaseAttack = crestDef.BaseAttack,
                    BaseLife = crestDef.BaseLife,
                    Abilities = crestDef.Abilities,
                    InnateKeywords = crestDef.InnateKeywords,
                    InnateCounters = crestDef.InnateCounters,
                    // 兵种必须一并搬过来：重建 CardDef 时漏掉它，
                    // 纹章自己的兵种判定（以及任何按兵种筛选的效果）全部失明。
                    Traits = crestDef.Traits,
                    Clan = crestDef.Clan,
                    HasFuse = crestDef.HasFuse,
                    FuseMaterialFilter = crestDef.FuseMaterialFilter,
                    SourceText = crestDef.SourceText,
                    // 纹章是合成号段，没有自己的立绘文件；
                    // 溯源面板要回到主人卡的图，否则条目全是空底色。
                    ArtCardId = crestDef.ArtCardId > 0
                        ? crestDef.ArtCardId
                        : (crestDef.CardId > 0 && crestDef.CardId < CrestSynthCardIdBase ? crestDef.CardId : cardId),
                };
            cardId = synth;
            // 注意：这里**不能**写 _cardPool[cardId] = def。
            // 纹章与主人卡共用卡号时，那会把随从定义覆盖成纹章定义。
            // 实体在下方直接构造（见 CreateCrestEntityFromDef）。
        }

        if (def == null && cardId > 0) _cardPool.TryGetValue(cardId, out def);
        if (def == null && !string.IsNullOrEmpty(cardName))
        {
            // 按名字兜底时**只认 Crest 卡种**：绝不能把同名随从当纹章。
            foreach (var kv in _cardPool)
            {
                if (kv.Value == null || kv.Value.Name != cardName) continue;
                if (kv.Value.Kind != CardKind.Crest && kv.Value.Kind != CardKind.Faith) continue;
                def = kv.Value; cardId = kv.Key; break;
            }
        }
        if (def == null)
        {
            // 卡池里没有这张纹章：按卡名合成一个 cardId，保证同名唯一能生效。
            // 绝不能用 string.GetHashCode()：.NET 默认开启字符串哈希随机化
            // （UseRandomizedStringHashAlgorithm），同一个卡名在两个进程里会得到
            // 不同的值，于是「同名唯一」「存档 / 回放 / 网络同步」全部失配。
            //
            // 旧实现另有两处隐患，这里一并收口：
            //   · '%' 在 C# 里可以为负，取负号之后基址丢失，id 会掉出保留号段；
            //   · 撞车时 if (!ContainsKey) 静默跳过写入，两个不同卡名共用同一 cardId。
            int synthId = ResolveCrestCardId(cardName ?? CrestFallbackName);
            if (synthId <= 0) return null;   // 号段耗尽：安静失败，绝不覆盖已有卡
            cardId = synthId;
            _cardPool.TryGetValue(cardId, out def);
        }
        if (def == null) return null;

        // 纹章必须以 Crest 卡种进入纹章区。
        //
        // 这里**直接构造实体**，不走 CreateEntity(cardId) —— 纹章与主人卡共用
        // 卡号时，CreateEntity 会从 _cardPool 取到主人卡的随从定义，
        // 造出来的「纹章」卡种、身材、能力全错。def 已经在上面备好。
        var e = CreateCrestEntity(cardId, def, ZoneRef.CrestArea, playerId);
        if (e == null) return null;
        if (e.Zone != ZoneRef.CrestArea) return null;   // 同名或满员：安静失败

        // 纹章带自己的计数器（初始 1）。
        // "Delay the counts of all your crests by 1" 改的就是它，
        // 而不是玩家级的 crest 计数器（那个是「你有几个纹章」）。
        var crestKey = Schema.Counter("crest");
        e.Counters[crestKey] = 1;

        // 「When you gain this crest」的触发点：纹章进入纹章区就算获得。
        // 不能走 NotifySummoned —— 它第一行就是 `if (e.Zone != Board) return;`，
        // 而纹章的 Zone 是 CrestArea，会被直接退回，事件永远发不出去。
        EmitEvent(new VmEvent { Kind = CoreEvent.OnEnterField, Subject = EntityRef.From(e) });
        return e;
    }

    /// <summary>纹章实体的卡 ID 偏移量（旧号段，已废弃：只覆盖 1e5 个槽位，且原实现
    /// 依赖随机化的 string.GetHashCode）。仅为兼容既有引用保留；
    /// 新的合成走 <see cref="CrestSynthCardIdBase"/>。</summary>
    public const int CrestEntityIdBase = 970000;

    /// <summary>按卡名合成纹章 cardId 的保留号段起点，区间 [400000000, 499999999]。
    ///
    /// 号段选择依据（实测）：真实 card_id 只落在 [10001110, 90074320]；
    /// 既有保留常量是 FaithEntityIdBase = 900000、LeaderCardIdBase = 990000、
    /// MagicSedimentCardId = 90031210、ClueDefaultCardId = 90001210 —— 全都远低于 4 亿。
    /// 因此这个区间既不与真实卡号重叠，也不与任何既有保留号段重叠。</summary>
    public const int CrestSynthCardIdBase = 400000000;

    /// <summary>合成号段容量。1e8 个槽位下 FNV-1a 的碰撞概率可忽略，
    /// 但仍必须线性探测兜底（见 <see cref="ResolveCrestCardId"/>）。</summary>
    public const int CrestSynthSlots = 100000000;

    private const string CrestFallbackName = "Crest";

    /// <summary>卡名 → 纹章 cardId 的**确定性**映射。
    ///
    /// 哈希是自实现的 FNV-1a-64（按 UTF-16 码元逐字节），只依赖卡名本身，
    /// 与进程、平台、.NET 的字符串哈希随机化无关 —— 同一卡名在任何进程、
    /// 任何调用顺序下都得到同一个 id。
    ///
    /// 防碰撞：算出的槽位若已被**另一个**卡名占用，按 probe = 1, 2, … 换偏移基
    /// 重算，直到找到空槽或命中同名。全程绝不覆盖卡池里已有的定义，
    /// 也不会静默返回一个撞车的 id。
    ///
    /// 返回 0 表示号段探尽，调用方按安静失败处理。</summary>
    private int ResolveCrestCardId(string cardName)
    {
        if (string.IsNullOrEmpty(cardName)) cardName = CrestFallbackName;

        // 同一个卡名在本进程内已分配过：直接复用。
        if (_crestNameToCardId.TryGetValue(cardName, out int known)) return known;

        string ownerName = null;
        for (int probe = 0; probe < CrestSynthSlots; probe++)
        {
            int id = CrestSynthCardIdBase + (int)(CrestNameHash(cardName, probe) % (ulong)CrestSynthSlots);

            if (!_cardPool.TryGetValue(id, out var occupant))
            {
                _cardPool[id] = new CardDef { CardId = id, Name = cardName, Kind = CardKind.Crest };
                _crestNameToCardId[cardName] = id;
                return id;
            }

            // 槽位被占：同名则复用（可能是别处注册进来的定义），异名则继续探测。
            if (occupant != null && occupant.Name == cardName)
            {
                _crestNameToCardId[cardName] = id;
                return id;
            }
            ownerName = occupant?.Name;
        }

        // 号段探尽：不覆盖任何已有卡，交给调用方安静失败。
        LastCrestIdCollision = ownerName;
        return 0;
    }

    /// <summary>FNV-1a-64，按 UTF-16 码元（低字节在前）逐字节喂入。
    /// probe &gt; 0 时换一个偏移基，用于碰撞后的线性探测。
    /// 全程 ulong 运算，不依赖 string.GetHashCode()，因此跨进程稳定。</summary>
    private static ulong CrestNameHash(string name, int probe)
    {
        const ulong FnvOffsetBasis = 14695981039346656037UL;
        const ulong FnvPrime = 1099511628211UL;
        const ulong GoldenGamma = 0x9E3779B97F4A7C15UL;

        ulong h = FnvOffsetBasis ^ (unchecked((ulong)(uint)probe) * GoldenGamma);
        foreach (char c in name)
        {
            h = (h ^ (byte)(c & 0xFF)) * FnvPrime;
            h = (h ^ (byte)((c >> 8) & 0xFF)) * FnvPrime;
        }
        return h;
    }

    /// <summary>卡名 → 合成 cardId 的记忆（同一进程内复用，避免重复探测）。
    /// 跨进程不复用：跨进程靠的仍然是上面的确定性哈希。</summary>
    private readonly Dictionary<string, int> _crestNameToCardId = new();

    /// <summary>最近一次号段探尽时占住槽位的卡名，仅用于诊断。</summary>
    public string LastCrestIdCollision { get; private set; }

    /// <summary>
    /// 这张卡是不是某个「可堆叠资源」的护符。
    ///
    /// 判定依据来自 Schema.StackableAmulets —— 引擎不再写死任何具体卡号；
    /// 核心卡包注册 earth_sigil / clues 两条规格，
    /// DIY 卡包可以注册自己的（例如「血之契约」这种自定义资源）。
    /// </summary>
    public StackableAmuletSpec FindStackSpec(RuntimeEntity e)
    {
        if (e?.Def == null) return null;
        foreach (var spec in Schema.StackableAmulets.Values)
        {
            if (e.Def.CardId == spec.DefaultTokenCardId) return spec;
            if (!string.IsNullOrEmpty(spec.MatchTraitName))
            {
                var tr = Schema.Trait(spec.MatchTraitName);
                if (e.Traits.Contains(tr) || (e.Def.Traits != null && e.Def.Traits.Contains(tr)))
                    return spec;
            }
        }
        return null;
    }

    /// <summary>
    /// 可堆叠护符的保护（R-6.2）：不能被能力选中，也不能被能力破坏。
    /// 只有层数归 0 的规则性破坏能结束它们。
    /// </summary>
    public bool IsProtectedAmulet(RuntimeEntity e)
    {
        var spec = FindStackSpec(e);
        return spec != null && spec.ProtectedFromAbilities;
    }

    /// <summary>取该玩家场上的 Clue 护符（最多 1 个）。</summary>
    public RuntimeEntity FindClue(int playerId)
    {
        if (playerId < 0 || playerId > 1) return null;
        var clueTrait = Schema.Trait("证据");
        foreach (var e in Players[playerId].Board)
            if (e.Def != null && (e.Traits.Contains(clueTrait)
                                  || (e.Def.Traits != null && e.Def.Traits.Contains(clueTrait))))
                return e;
        return null;
    }

    /// <summary>
    /// 召唤一个 Clue 护符（默认 Divine Evidence）。
    /// 若场上已有 Clue：旧的那张被【消失 Banish】（会触发它自己的
    /// "When this card is banished from the field" 能力），层数累加到新的上面。
    /// </summary>
    private RuntimeEntity SummonClue(int playerId)
    {
        var oldClue = FindClue(playerId);
        int carried = 0;
        if (oldClue != null)
        {
            var key = Schema.Counter("clues");
            oldClue.Counters.TryGetValue(key, out carried);

            // Clue 的旧护符是被 Banish，不是被破坏 —— 必须走权威管线 BanishEntity。
            //
            // 早先这里手写「改 Zone + 塞进 Banished 列表」而**忘了 Detach**：
            // 旧护符于是同时留在 Board 列表里，白占一个战场格子，
            // 而且活在两个区域（区域唯一不变量当场被打破）。
            // BanishEntity 内部会 Detach + 移区 + 发 OnBanish，一步不缺。
            BanishEntity(oldClue);
        }

        int tokenId = Schema.StackableAmulets.TryGetValue("clues", out var clueSpec)
            ? clueSpec.DefaultTokenCardId : ClueDefaultCardId;
        var e = SpawnCard(tokenId, ZoneRef.Board, playerId);
        if (e != null && carried > 0)
        {
            var key = Schema.Counter("clues");
            e.Counters[key] = carried;
        }
        return e;
    }

    /// <summary>取该玩家场上的土之印护符（最多 1 个）。</summary>
    public RuntimeEntity FindEarthSigil(int playerId)
    {
        if (playerId < 0 || playerId > 1) return null;
        foreach (var e in Players[playerId].Board)
        {
            var spec = FindStackSpec(e);
            if (spec != null && string.Equals(spec.CounterName, "earth_sigil", StringComparison.OrdinalIgnoreCase))
                return e;
        }
        return null;
    }

    /// <summary>
    /// 召唤一个 Magic Sediment。
    /// 若场上已有另一个土之印，把它的层数合并过来后破坏它（场上始终只留 1 个）。
    /// </summary>
    private RuntimeEntity SummonEarthSigil(int playerId)
    {
        var oldSigil = FindEarthSigil(playerId);
        int carried = 0;
        if (oldSigil != null)
        {
            var key = Schema.Counter("earth_sigil");
            oldSigil.Counters.TryGetValue(key, out carried);
            RemoveQuietly(oldSigil);
        }

        int tokenId = Schema.StackableAmulets.TryGetValue("earth_sigil", out var sigSpec)
            ? sigSpec.DefaultTokenCardId : MagicSedimentCardId;
        var e = SpawnCard(tokenId, ZoneRef.Board, playerId);
        if (e != null && carried > 0)
        {
            var key = Schema.Counter("earth_sigil");
            e.Counters[key] = carried;
        }
        return e;
    }

    /// <summary>
    /// 可堆叠护符进场时的合并：土之印与 Clue 场上只保留 1 个，
    /// 新进场的那个继承旧的全部层数，旧的无声明移除。
    /// </summary>
    private void MergeStackableAmulet(RuntimeEntity fresh)
    {
        if (fresh?.Def == null) return;

        // 全部判定查 Schema.StackableAmulets：引擎不再认识任何具体卡号。
        // 一个计数器对应一条规格，规格里写明「怎么认同类」与「旧护符怎么处理」。
        var spec = FindStackSpec(fresh);
        if (spec == null) return;

        var key = Schema.Counter(spec.CounterName);
        int carried = 0;
        foreach (var old in Players[fresh.PlayerId].Board.ToList())
        {
            if (ReferenceEquals(old, fresh) || old.Def == null) continue;

            // 同类判定同样走规格：卡号相同，或兵种相同（兵种来自规格的 MatchTraitName）。
            var oldSpec = FindStackSpec(old);
            if (oldSpec == null
                || !string.Equals(oldSpec.CounterName, spec.CounterName, StringComparison.OrdinalIgnoreCase))
                continue;

            int oldValue = ReadEntityCounter(old, key);
            // 一代的土之印由新护符使旧护符消失，因此会触发离场时能力。
            if (Rules.EarthSigilStackBanishes && key.Name == "earth_sigil")
            {
                BanishEntity(old);
                if (old.Zone == ZoneRef.Banished) carried += Math.Max(1, oldValue);
                continue;
            }

            carried += oldValue;
            if (spec.MergePolicy == StackMergePolicy.BanishOld) BanishEntity(old);
            else RemoveQuietly(old);
        }
        // 192 号文档 问题 2：护符进场必须自带 1 层。
        //
        // 走 PlaceInZone → MergeStackableAmulet 进来的护符（从手牌打出、
        // 或效果直接 summon），卡面只有 Traits=[土之印/证据]，
        // InnateCounters 里没有初始值 —— 于是 fresh.Counters[key] 根本没被初始化。
        // 结果：第一张打出的土之印层数是 0，UI 角标不显示，
        // 打第二张时 old 读出来也是 0，合并完还是 0，【土之秘术】永远发不动。
        if (!fresh.Counters.TryGetValue(key, out int own) || own <= 0)
            own = 1;

        int total = Schema.ClampCounter(key, own + carried);
        fresh.Counters[key] = total;
        // 玩家级计数器同步：土之秘术按玩家持有的 earth_sigil 扣除，
        // 只写实体的那份会让代价检查始终认为「一层都没有」。
        Players[fresh.PlayerId].Counters[key.Id] = total;
    }

    /// <summary>无声移除：不触发谢幕曲、不加墓场（用于合并）。</summary>
    private void RemoveQuietly(RuntimeEntity e)
    {
        foreach (var p in Players) { }
        Detach(e);
        e.EntrySerial++;
        e.Zone = ZoneRef.None;
        _all.Remove(e);
    }

    /// <summary>取该玩家的信仰实体（纹章区里带 IsFaith 的那个）。</summary>
    public RuntimeEntity FindFaith(int playerId)
    {
        if (playerId < 0 || playerId > 1) return null;
        foreach (var e in Players[playerId].CrestArea)
            if (e.IsFaith) return e;
        return null;
    }

    public int ReadEntityCounter(RuntimeEntity e, SymbolId<CounterTag> counter)
        => e != null && e.Counters.TryGetValue(counter, out var v) ? v : 0;

    public void WriteEntityCounter(RuntimeEntity e, SymbolId<CounterTag> counter, int value)
    {
        if (e != null) e.Counters[counter] = value;
    }

    // ---------- 区域查询 ----------

    public IEnumerable<RuntimeEntity> EnumerateZone(ZoneRef zone, int playerId)
    {
        if (zone == ZoneRef.Leader)
        {
            if (playerId < 0) return Players.Select(p => p.Leader).Where(x => x != null);
            return playerId is 0 or 1 && Players[playerId].Leader != null
                ? new[] { Players[playerId].Leader }
                : Array.Empty<RuntimeEntity>();
        }

        if (playerId < 0)
            return Players.SelectMany(p => p.Zone(zone) ?? new List<RuntimeEntity>()).ToList();

        if (playerId > 1) return Array.Empty<RuntimeEntity>();
        return Players[playerId].Zone(zone) ?? (IEnumerable<RuntimeEntity>)Array.Empty<RuntimeEntity>();
    }

    /// <summary>
    /// 历史池查询。BattleState 维护的是快照列表（PlayerState 里的 DestroyedThisMatch 等），
    /// 不是当前的 Cemetery —— 被复活或消失的卡不应该再算进去。
    /// </summary>
    public IEnumerable<EntitySnapshot> EnumerateHistory(HistoryScope scope, int playerId)
    {
        IEnumerable<PlayerState> ps = playerId < 0 ? Players : new[] { Players[playerId] };
        return scope switch
        {
            HistoryScope.DestroyedThisTurn => ps.SelectMany(p => p.DestroyedThisTurn).ToList(),
            HistoryScope.DestroyedThisMatch => ps.SelectMany(p => p.DestroyedThisMatch).ToList(),
            HistoryScope.EnteredThisMatch => ps.SelectMany(p => p.EnteredThisMatch).ToList(),
            HistoryScope.LeftThisMatch => ps.SelectMany(p => p.LeftThisMatch).ToList(),
            HistoryScope.DestroyedLastOpponentTurn => ps.SelectMany(p => p.DestroyedLastOpponentTurn).ToList(),
            HistoryScope.PlayedThisTurn => ps.SelectMany(p => p.PlayedSnapshotsThisTurn).ToList(),
            HistoryScope.PlayedLastOwnTurn => ps.SelectMany(p => p.PlayedSnapshotsLastOwnTurn).ToList(),
            HistoryScope.PlayedThisMatch => ps.SelectMany(p => p.PlayedSnapshotsThisMatch).ToList(),
            HistoryScope.FusedThisMatch => ps.SelectMany(p => p.FusedSnapshotsThisMatch).ToList(),
            HistoryScope.DiscardedThisTurn => ps.SelectMany(p => p.DiscardedThisTurn).ToList(),
            HistoryScope.AddedToDeckThisMatch => ps.SelectMany(p => p.AddedToDeckThisMatch).ToList(),
            _ => Array.Empty<EntitySnapshot>(),
        };
    }

    private void NotifyAddedToDeck(RuntimeEntity e, int toPlayerId)
    {
        if (e == null || e.Zone != ZoneRef.Deck || TurnNumber <= 0) return;
        if (toPlayerId is 0 or 1)
        {
            Players[toPlayerId].AddedToDeckThisMatch.Add(e.TakeSnapshot());
            if (e.Def?.Kind == Ast.CardKind.Follower && e.Traits.Contains(Schema.Trait("创造物")))
            {
                var artDeckKey = Schema.Counter("artifacts_added_to_deck");
                WriteCounter(toPlayerId, artDeckKey, ReadCounter(toPlayerId, artDeckKey) + 1);
            }
        }
        EmitEvent(new VmEvent { Kind = CoreEvent.OnAddToDeck, Subject = EntityRef.From(e), PlayerId = toPlayerId, Amount = 1 });
    }

    /// <summary>
    /// 按卡号找实体。纹章在生成时 CardId 会被改写成 400xxxxxx 的合成哈希，
    /// 原卡号存进 ArtCardId —— 只比 CardId 的话「named #10444110」永远找不到（174 号文档 五.1.2）。
    /// </summary>
    public IEnumerable<RuntimeEntity> FindByCardId(ZoneRef zone, int playerId, int cardId)
        => EnumerateZone(zone, playerId).Where(e =>
            (e.Def?.CardId ?? 0) == cardId || (e.Def?.ArtCardId ?? 0) == cardId);

    public RuntimeEntity GetLive(int entityId, int entrySerial)
    {
        var e = _all.FirstOrDefault(x => x.EntityId == entityId);
        if (e == null) return null;
        if (e.EntrySerial != entrySerial) return null;   // 换过区，旧引用失效
        return e;
    }

    public int AllocateEntityId() => _nextEntityId++;

    public bool CheckDeckRule(int playerId, DeckRule rule)
    {
        if (playerId is < 0 or > 1) return true;
        var deck = Players[playerId].Deck;
        return rule switch
        {
            DeckRule.NoDuplicates => deck.Select(e => e.Def?.CardId ?? 0).Distinct().Count() == deck.Count,
            DeckRule.EvenCostOnly => deck.All(e => e.Cost % 2 == 0),
            DeckRule.OddCostOnly => deck.All(e => e.Cost % 2 == 1),
            _ => true,
        };
    }

    // ---------- 事件 ----------

    /// <summary>事件出口。VM 会把事件转成触发器，真正的入队由 CardVm 负责。</summary>
    public List<VmEvent> EventLog { get; } = new();

    /// <summary>
    /// 事件转发出口（IVmWorld.TriggerSink），由 CardVm 构造时注册。
    ///
    /// 之前这里只写 EventLog，VM 侧完全收不到 ——
    /// 回合初抽牌的 OnDraw、能力伤害的 OnDamaged、能力破坏的 OnDestroy
    /// 全都止步于日志，触发器一次都不会响应。
    /// 转发只负责入队，结算顺序仍由 CardVm.StepUntilBlocked 独占。
    /// </summary>
    public Action<VmEvent> TriggerSink { get; set; }

    public void EmitEvent(VmEvent ev)
    {
        if (ev == null) return;
        if (ev.Kind is CoreEvent.OnEvolve or CoreEvent.OnSuperEvolve
            && ev.Subject?.Snapshot?.PlayerId is 0 or 1)
        {
            int player = ev.Subject.Value.Snapshot.PlayerId;
            var count = Schema.Counter("evolutions_this_turn");
            WriteCounter(player, count, ReadCounter(player, count) + 1);
        }
        EventLog.Add(ev);
        if (CaptureBattleLogs) AppendBattleLog(ev);

        // OnAbilityActivated / OnCardBurned 是**纯演出与日志事件**：
        // 只进 EventLog 给前端消费，绝不转发给 TriggerSink ——
        // 否则「每当一个能力发动时」这类监听会被自己的记录行为再触发一次，
        // 形成无限递归。
        if (ev.Kind is CoreEvent.OnAbilityActivated or CoreEvent.OnCardBurned or CoreEvent.OnDeckReplaced or CoreEvent.OnDeckShuffled)
            return;

        TriggerSink?.Invoke(ev);
    }

    public void ClearEvents() => EventLog.Clear();

    /// <summary>本局对局日志（中文可读），书页统计的「日志」页签直接读它。</summary>
    public List<string> BattleLogs { get; } = new();

    public void AppendBattleLog(VmEvent ev)
    {
        if (ev == null) return;
        string Side(int pid) => pid == 0 ? "【我方】" : pid == 1 ? "【敌方】" : "";
        string NameOf(EntityRef? r)
        {
            if (r?.Snapshot == null) return "目标";
            if (r.Value.Snapshot.Zone == ZoneRef.Leader)
                return r.Value.Snapshot.PlayerId == 0 ? "我方主战者" : "敌方主战者";
            var d = r.Value.Snapshot.Def ?? CardDefOf(r.Value.Snapshot.CardId);
            string nm = d != null && !string.IsNullOrWhiteSpace(d.NameChs) ? d.NameChs : r.Value.Snapshot.Name;
            return "《" + nm + "》";
        }
        int pid = ev.PlayerId >= 0 ? ev.PlayerId : (ev.Subject?.Snapshot?.PlayerId ?? ActivePlayer);

        switch (ev.Kind)
        {
            case CoreEvent.TurnStart:
                BattleLogs.Add("\u2014\u2014 第 " + PlayerTurnNumber(pid) + " 回合 " + Side(pid) + " 开始 \u2014\u2014");
                break;
            case CoreEvent.OnDraw:
                BattleLogs.Add(Side(pid) + " 抽取了 " + (pid == 0 ? NameOf(ev.Subject) : "1 张卡牌"));
                break;
            case CoreEvent.OnCardBurned:
                BattleLogs.Add(Side(pid) + " 手牌已满，烧毁了 " + (pid == 0 ? NameOf(ev.Subject) : "1 张卡牌"));
                break;
            case CoreEvent.OnDiscard:
                BattleLogs.Add(Side(pid) + " 舍弃了 " + NameOf(ev.Subject));
                break;
            case CoreEvent.OnPlay:
                BattleLogs.Add(Side(pid) + " 使用了 " + NameOf(ev.Subject));
                break;
            case CoreEvent.OnAttack:
                BattleLogs.Add(Side(pid) + " " + NameOf(ev.Subject) + " 攻击了 " + NameOf(ev.Object));
                break;
            case CoreEvent.OnResonance:
                BattleLogs.Add(Side(pid) + " 进入共鸣状态");
                break;
            case CoreEvent.OnAbilityActivated:
            {
                if (IsHiddenPrivateZone(ev.Subject)) break;
                string line = ev.ActivatedAbility != null
                    ? new Lang.ChineseCardPrinter().PrintAbility(ev.ActivatedAbility) : "";
                BattleLogs.Add(Side(pid) + " " + NameOf(ev.Subject) + " 发动效果：" + line);
                break;
            }
            case CoreEvent.OnDamaged:
                BattleLogs.Add(NameOf(ev.Subject) + " 受到 " + ev.Amount + " 点伤害");
                break;
            case CoreEvent.OnHealed:
                BattleLogs.Add(NameOf(ev.Subject) + " 回复了 " + ev.Amount + " 点生命值");
                break;
            case CoreEvent.OnStatsModified:
            {
                if (IsHiddenPrivateZone(ev.Subject)) break;
                string sa = (ev.Amount >= 0 ? "+" : "") + ev.Amount;
                string sl2 = (ev.SecondaryAmount >= 0 ? "+" : "") + ev.SecondaryAmount;
                BattleLogs.Add(NameOf(ev.Subject) + " 身材变更：" + sa + "/" + sl2);
                break;
            }
            case CoreEvent.OnKeywordModified:
            {
                if (IsHiddenPrivateZone(ev.Subject)) break;
                // 关键词要显示中文：ev.CounterName 是内部词条名（ward / bane），
                // 直接印进对局日志玩家看不懂。走 Glossary 翻译，
                // 没登记的也原样回落，不会印出空白。
                string kwZh = new Lang.ChineseCardPrinter(Pool?.Catalog?.Glossary)
                    .KeywordZh(ev.CounterName);
                BattleLogs.Add(ev.Amount == -99
                    ? NameOf(ev.Subject) + " 受到沉默（失去全部能力）"
                    : NameOf(ev.Subject) + (ev.Amount > 0 ? " 获得" : " 失去")
                      + "关键词【" + kwZh + "】");
                break;
            }
            case CoreEvent.OnEvolve:
                BattleLogs.Add(Side(pid) + " " + NameOf(ev.Subject) + " 进行了【进化】");
                break;
            case CoreEvent.OnSuperEvolve:
                BattleLogs.Add(Side(pid) + " " + NameOf(ev.Subject) + " 进行了【超进化】");
                break;
            case CoreEvent.OnDestroy:
                BattleLogs.Add(Side(pid) + " " + NameOf(ev.Subject) + " 被破坏");
                break;
            case CoreEvent.OnBanish:
                BattleLogs.Add(Side(pid) + " " + NameOf(ev.Subject) + " 消失");
                break;
            case CoreEvent.OnInvoke:
                BattleLogs.Add(Side(pid) + " 【瞬念召唤】了 " + NameOf(ev.Subject));
                break;
        }
    }

    private bool IsHiddenPrivateZone(EntityRef? er)
    {
        if (er == null) return false;
        var snap = er.Value.Snapshot;
        if (snap == null) return false;
        if (snap.Zone is not (ZoneRef.Hand or ZoneRef.Deck or ZoneRef.ExArea)) return false;
        var live = GetLive(er.Value.EntityId, er.Value.EntrySerial);
        return live == null || !live.IsRevealed;
    }

    // ---------- 实体生命周期 ----------

    /// <summary>造一个实体放进指定区域。这是所有实体的唯一出生点。</summary>
    public RuntimeEntity CreateEntity(int cardId, ZoneRef zone, int playerId, int atk = 0, int life = 0, int cost = -1)
    {
        if (playerId is < 0 or > 1) throw new ArgumentException("playerId 必须是 0 或 1");

        // 走 CardDefOf 而不是直接查字典：换牌库 / 复制 / 变身都会经过这里，
        // 跨包卡只查本局的 _cardPool 会拿到 null，造出白板空壳。
        var def = CardDefOf(cardId);


        var e = new RuntimeEntity
        {
            EntityId = AllocateEntityId(),
            EntrySerial = 1,
            Def = def,
            PlayerId = playerId,
            Zone = zone,
            Attack = atk != 0 ? atk : (def?.BaseAttack ?? 0),
            Life = life != 0 ? life : (def?.BaseLife ?? 0),
            Cost = cost >= 0 ? cost : (def?.BaseCost ?? 0),
        };
        e.MaxLife = e.Life;

        MountInnateProperties(e);

        _all.Add(e);
        PlaceInZone(e, zone, playerId);
        if (zone == ZoneRef.Deck && _deckBatchDepth[playerId] == 0)
            SyncResonanceBaseline(playerId);
        return e;
    }

    private readonly int[] _deckBatchDepth = new int[2];

    /// <summary>将当前牌库张数的奇偶性静默同步为共鸣基线（不计数、不发事件）。</summary>
    public void SyncResonanceBaseline(int playerId)
    {
        if (playerId is < 0 or > 1) return;
        Players[playerId].WasInResonance = Players[playerId].Deck.Count % 2 == 0;
    }

    /// <summary>开启一次原子牌库变更批处理（例如 draw 2、一次洗入多张卡、整副换牌库）。</summary>
    public void BeginDeckBatch(int playerId)
    {
        if (playerId is < 0 or > 1) return;
        _deckBatchDepth[playerId]++;
    }

    /// <summary>结束一次原子牌库变更批处理；仅在最外层批结束时检查是否由非共鸣转为共鸣。</summary>
    public void EndDeckBatch(int playerId)
    {
        if (playerId is < 0 or > 1) return;
        if (_deckBatchDepth[playerId] > 0) _deckBatchDepth[playerId]--;
        if (_deckBatchDepth[playerId] == 0) CheckResonanceTransition(playerId);
    }

    private void CheckResonanceTransition(int playerId)
    {
        if (playerId is < 0 or > 1) return;
        var p = Players[playerId];
        bool nowInResonance = p.Deck.Count % 2 == 0;
        bool wasInResonance = p.WasInResonance;
        p.WasInResonance = nowInResonance;
        if (TurnNumber <= 0 || wasInResonance || !nowInResonance) return;

        var key = Schema.Counter("resonance_count");
        int next = ReadCounter(playerId, key) + 1;
        WriteCounter(playerId, key, next);
        EmitEvent(new VmEvent
        {
            Kind = CoreEvent.OnResonance,
            Subject = p.Leader != null ? EntityRef.From(p.Leader) : null,
            PlayerId = playerId,
            Amount = next,
        });
    }

    /// <summary>
    /// 把卡面自带的常驻属性装配到实体上：兵种、裸关键词、初始计数器、
    /// PassiveAura 里的关键词 / 计数器 / 常驻攻防、Countdown (N)。
    ///
    /// 必须是**唯一**装配点：CreateEntity 与 TransformEntity 都要调。
    /// 早先只有 CreateEntity 里内联了一份，于是 Transform 变身之后新卡的
    /// Rush / Storm / Ward / Countdown 全丢 —— 变成一张纯白板。
    /// </summary>
    public void MountInnateProperties(RuntimeEntity e)
    {
        e.ClanOverride = SymbolId<ClanTag>.Invalid;
        var def = e?.Def;
        if (def == null) return;

        // 兵种：CardDef.Traits 之前从未被拷贝，印在卡面上的兵种全部失效。
        if (def.Traits != null)
            foreach (var tr in def.Traits) e.Traits.Add(tr);

        foreach (var ab in def.Abilities ?? Array.Empty<Ast.AbilityDef>())
        {
            if (ab?.Trigger == null) continue;
            if (ab.Trigger.Event != Core.CoreEvent.PassiveAura) continue;

            foreach (var n in ab.Body ?? Array.Empty<Ast.EffectNode>())
            {
                switch (n)
                {
                    case Ast.ModifyKeywordNode mk when mk.Op == Ast.KeywordOp.Grant
                        && mk.Target is { SourceKind: Ast.TargetSourceKind.Slot, Slot: Ast.TargetSpec.SlotSelf }
                        && (mk.Target.Where == null || mk.Target.Where is ConstBoolExpr { Value: true })
                        && (ab.Condition == null || ab.Condition is ConstBoolExpr { Value: true })
                        && (mk.If == null || mk.If is ConstBoolExpr { Value: true })
                        && ab.Trigger.DuringTurn == TurnOwnerScope.Any:
                        if (!e.Keywords.Contains(mk.Keyword)) e.Keywords.Add(mk.Keyword);
                        if (mk.Value?.Op == Ast.NumOp.Const) e.KeywordValues[mk.Keyword] = mk.Value.Value;
                        break;

                    case Ast.ModifyCounterNode mc
                        when mc.Op == Ast.CounterOp.Set && mc.Delta?.Op == Ast.NumOp.Const:
                        e.Counters[mc.Counter] = mc.Delta.Value;
                        break;

                }
            }

            foreach (var c in ab.Costs ?? Array.Empty<Ast.CostSpec>())
            {
                if (c.Kind != Ast.CostKind.Countdown) continue;
                if (c.Amount?.Op != Ast.NumOp.Const) continue;
                e.Counters[Schema.Counter("countdown")] = c.Amount.Value;
            }
        }

        if (def.InnateKeywords != null)
            foreach (var k in def.InnateKeywords) if (!e.Keywords.Contains(k)) e.Keywords.Add(k);
        if (def.InnateCounters != null)
            foreach (var kv in def.InnateCounters) e.Counters[kv.Key] = kv.Value;
    }

    /// <summary>把实体放进区域，并执行容量铁律。</summary>
    private void PlaceInZone(RuntimeEntity e, ZoneRef zone, int playerId)
    {
        var p = Players[playerId];
        var list = p.Zone(zone);
        if (list == null)
        {
            e.Zone = zone;
            e.PlayerId = playerId;
            return;
        }

        // 纹章唯一铁律：同名纹章不可重复持有。
        // 已有纹章 A 时再获得 A，直接忽略（连倒计时也不刷新）。
        if (zone == ZoneRef.CrestArea && e.Def != null && !e.IsFaith)
        {
            bool exists = p.CrestArea.Any(c => c.Def != null && !c.IsFaith && c.Def.CardId == e.Def.CardId);
            if (exists) { e.Zone = ZoneRef.None; _all.Remove(e); return; }
        }

        int cap = CapacityOf(zone);
        if (cap >= 0 && list.Count >= cap)
        {
            // 两条溢出铁律完全不同，不能合并处理：
            //
            // · 满场（Board ≥ 5）：新卡**直接凭空消失**。
            //   不进墓地、shadow 不变、不进 DestroyedThisMatch、
            //   不触发入场与消失时能力，也不能被亡者召还。
            //
            // · 爆牌（Hand ≥ 9）：第 10 张**进墓地**，shadow +1，
            //   但不触发谢幕曲、不触发 OnDiscard、不进 DestroyedThisMatch。
            //   之前把爆牌也当成凭空消失，墓场数就少加了。
            if (zone == ZoneRef.Board)
            {
                e.Zone = ZoneRef.None;
                _all.Remove(e);
                return;
            }
            if (zone == ZoneRef.Hand)
            {
                // 抽牌爆牌已在 Draw 中提前发出 OnCardBurned；若是衍生加入手牌/回手爆牌，补发一次纯表现+日志事件（不触发任何能力）
                bool alreadyLogged = EventLog.Count > 0
                    && EventLog[^1].Kind == CoreEvent.OnCardBurned
                    && EventLog[^1].Subject?.EntityId == e.EntityId;
                if (!alreadyLogged)
                {
                    EmitEvent(new VmEvent
                    {
                        Kind = CoreEvent.OnCardBurned,
                        Subject = EntityRef.From(e),
                        PlayerId = playerId,
                    });
                }
                e.Zone = ZoneRef.Cemetery;
                e.EntrySerial++;
                p.Cemetery.Add(e);
                var shadowKey = Schema.Counter("shadow");
                var pid = playerId;
                Players[pid].Counters[shadowKey.Id] =
                    Schema.ClampCounter(shadowKey, ReadCounter(pid, shadowKey) + 1);
                return;
            }

            // 纹章区满 5 个：新纹章直接失效忽略，
            // 不顶替旧纹章、不进墓地、不触发任何事件（R-6.2）。
            // 之前这里没有 CrestArea 分支，两个 if 都不匹配，
            // 代码直接往下走执行 list.Add(e)，纹章可以无限塞入。
            if (zone == ZoneRef.CrestArea)
            {
                e.Zone = ZoneRef.None;
                _all.Remove(e);
                return;
            }
        }

        e.Zone = zone;
        e.PlayerId = playerId;
        list.Add(e);

        // 土之印 / Clue 进场即合并：场上永远只留 1 个，层数累加。
        // 合并逻辑原先只写在 SummonEarthSigil 里，于是「从手牌打出」
        // 与「能力直接 SpawnCard」这两条路径都绕过了它，场上堆出多个同类护符。
        // 放在这里是因为它是**所有**进场路径的唯一汇合点。
        if (zone == ZoneRef.Board) MergeStackableAmulet(e);

        if (zone == ZoneRef.Board)
        {
            // 召唤失调的唯一写入点。
            //
            // 此前只有 TurnRunner.PlayCard 会写 EnteredTurn，于是 Summon / Reanimate /
            // Invoke / 复制等**所有能力召唤路径**造出来的实体 EnteredTurn 恒为 0，
            // 而 TurnNumber 已经涨到 5+，CombatResolver.CanAttack 的
            // 「EnteredTurn >= TurnNumber」恒假 —— 召唤出来的随从当回合就能打脸。
            //
            // 进战场的路径不止一条（MoveEntity / CreateEntity 都经过这里），
            // 额外回合只推进该玩家的入场时钟。
            e.EnteredTurn = EnteredTurnFor(e.PlayerId);
            e.BoardEntryOrder = _nextBoardEntryOrder++;
            p.EnteredThisMatch.Add(e.TakeSnapshot());
        }
    }

    /// <summary>
    /// 清空某张卡名下停放的融合材料实体。
    /// 只清实体，卡上的 fuse_count / fuse_cost / fuse_kinds 全部保留。
    /// </summary>
    internal void ClearFuseMaterials(RuntimeEntity baseCard)
    {
        if (baseCard == null) return;
        foreach (var p in Players)
        {
            for (int i = p.FuseMaterial.Count - 1; i >= 0; i--)
            {
                var m = p.FuseMaterial[i];
                if (m == null) { p.FuseMaterial.RemoveAt(i); continue; }
                if (m.FusedIntoId != baseCard.EntityId) continue;
                p.FuseMaterial.RemoveAt(i);
                m.Zone = ZoneRef.None;
                _all.Remove(m);
            }
        }
    }

    /// <summary>把实体从当前区域移除。</summary>
    private void Detach(RuntimeEntity e)
    {
        foreach (var p in Players)
        {
            if (p.Zone(e.Zone)?.Remove(e) == true) return;
            if (p.Leader == e) { p.Leader = null; return; }
        }
    }

    /// <summary>
    /// 换区。EntrySerial++ 让旧引用失效（回手再打出的识别依据）。
    /// 离开场上只发 OnLeaveField；是否发 OnDestroy 由 DestroyEntity 决定。
    /// </summary>
    public void MoveEntity(RuntimeEntity e, ZoneRef toZone, int toPlayerId)
        => MoveEntity(e, toZone, toPlayerId, null);

    internal void MoveEntity(RuntimeEntity e, ZoneRef toZone, int toPlayerId, ICollection<RuntimeEntity> extraCards,
        bool played = false)
    {
        if (e == null) return;
        if (e.Zone == toZone && e.PlayerId == toPlayerId) return;

        // 满场拦截必须是「移动之前」的判定：
        // 卡片效果召唤（"summon a X" / "move this card to the board"）都走这里，
        // 一旦交给 PlaceInZone 去处理，牌库/手牌里的那张已经被 Detach 出来了，
        // PlaceInZone 只能把它置 None —— 卡就从牌库消失了。
        if (toZone == ZoneRef.Board && RejectBoardMoveIfFull(e, toPlayerId)) return;

        // 「离场时改为放逐」对**一切离场路径**生效，不只是破坏。
        // 回手、回牌库、弃牌这些非破坏移动同样算「离场」——
        // 之前只有 DestroyEntity 判这一条，于是场上的 Ghost 被能力弹回手牌时
        // 会老老实实进手牌，与它自己的卡面矛盾。
        if (e.Zone == ZoneRef.Board && toZone != ZoneRef.Board && toZone != ZoneRef.Banished
            && ShouldBanishOnLeave(e))
        {
            BanishEntity(e);
            return;
        }

        var fromZone = e.Zone;                                  // 移出前记下来源区域
        int fromPlayerId = e.PlayerId;
        bool leftBoard = fromZone == ZoneRef.Board && toZone != ZoneRef.Board;
        var departure = leftBoard ? e.TakeSnapshot() : null;
        bool fromDeck = fromZone == ZoneRef.Deck;
        bool toDeck = toZone == ZoneRef.Deck;
        bool fromCemetery = fromZone == ZoneRef.Cemetery;
        bool fromExArea = fromZone == ZoneRef.ExArea;
        bool fromBanished = fromZone == ZoneRef.Banished;

        bool trackFrom = fromDeck;
        bool trackTo = toDeck && (!fromDeck || toPlayerId != fromPlayerId);
        if (trackFrom) BeginDeckBatch(fromPlayerId);
        if (trackTo) BeginDeckBatch(toPlayerId);
        try
        {
            Detach(e);
            e.EntrySerial++;
            PlaceInZone(e, toZone, toPlayerId);

            if (leftBoard)
            {
                Players[fromPlayerId].LeftThisMatch.Add(departure);
                EmitEvent(new VmEvent { Kind = CoreEvent.OnLeaveField, Subject = EntityRef.From(e) });
                RestoreOriginalDef(e);
            }

            if ((leftBoard && toZone == ZoneRef.Hand)
                || (toZone == ZoneRef.Deck && Rules.ResetCardsReturnedToDeck))
            {
                e.ResetToPrintedValues();
                ClearGrantedAbilities(e);
                MountInnateProperties(e);
            }

            if (toZone == ZoneRef.Deck)
            {
                e.DrawnFromReplacedDeckEpoch = 0;
                ShuffleZone(ZoneRef.Deck, toPlayerId);
                if (fromZone != ZoneRef.Deck && TurnNumber > 0)
                    NotifyAddedToDeck(e, toPlayerId);
            }
            if (leftBoard) ReleasePilot(TakePilot(e));

            // 迁入战场的路径不止 SpawnCard：能力把牌库/手牌/墓地的卡搬上场也走这里。
            // 不在这里通知，「进入战场时」与连携对这条路径一律失明。
            if (!leftBoard && toZone == ZoneRef.Board) NotifySummoned(e, played);

            if (fromDeck && toZone == ZoneRef.Hand && fromPlayerId is 0 or 1)
                e.DrawnFromReplacedDeckEpoch = Players[fromPlayerId].ReplacedDeckEpoch;

            // 渴望沿用牌库取牌批次的计数，其中也包括超出手牌上限而入墓的牌。
            if (fromDeck && toZone == ZoneRef.Hand && TurnNumber > 0)
            {
                var deckToHand = Schema.Counter("deck_cards_added_to_hand_this_turn");
                WriteCounter(toPlayerId, deckToHand, ReadCounter(toPlayerId, deckToHand) + 1);
                var deckToHandMatch = Schema.Counter("deck_cards_added_to_hand_this_match");
                WriteCounter(toPlayerId, deckToHandMatch, ReadCounter(toPlayerId, deckToHandMatch) + 1);
                if (e.Zone == ZoneRef.Hand)
                    EmitEvent(new VmEvent { Kind = CoreEvent.OnDeckToHand, Subject = EntityRef.From(e), PlayerId = toPlayerId, Amount = 1 });
            }
            if (toZone == ZoneRef.Hand)
            {
                // 回手也产生加手牌事件，另保留专门监听回手的时机。爆牌由实际落点过滤。
                bool mayDuplicate = leftBoard || fromCemetery || fromExArea || fromBanished;
                NotifyHandAddition(e, toPlayerId, extraCards, mayDuplicate
                    ? () => SpawnCard(e.Def.CardId, ZoneRef.Hand, toPlayerId, null, false) : null);
                if (leftBoard && e.Zone == ZoneRef.Hand)
                    EmitEvent(new VmEvent { Kind = CoreEvent.OnReturnToHand, Subject = EntityRef.From(e), PlayerId = toPlayerId });
            }

            // 融合素材区在卡离开手牌（打出 / 被变化 / 被烧毁 / 被弃牌）时清空。
            // 清的是**实体**，fuse_count / fuse_cost / fuse_kinds 三个计数器留在卡上 ——
            // 否则 Sinciro 打出时 Fanfare 读到 fuse_kinds = 0，整条逻辑断掉。
            if (toZone != ZoneRef.FuseMaterial && (toZone == ZoneRef.Board
                || toZone == ZoneRef.Cemetery || toZone == ZoneRef.Banished
                || toZone == ZoneRef.None || toZone == ZoneRef.Deck))
                ClearFuseMaterials(e);
        }
        finally
        {
            if (trackTo) EndDeckBatch(toPlayerId);
            if (trackFrom) EndDeckBatch(fromPlayerId);
        }
    }

    /// <summary>
    /// 满场（Board ≥ 5）时的召唤铁律：**新卡凭空消失** ——
    /// 不进墓地、shadow 不变、不进 DestroyedThisMatch、不触发入场与消失时能力。
    ///
    /// 唯一的例外是「牌库 → 战场」：卡面写「回合开始时从牌组上场」的 Invoke（瞬念召唤）
    /// 在 R-6.2-8 是「满场时不发动」，也就是**留在牌库**，而不是消失。
    /// 把这条留在这里而不是调用方，是因为召唤路径太多（能力 / 直接召唤 / 复制），
    /// 每漏一条就是一张卡永久失踪。
    /// </summary>
    /// <returns>true 表示这次移动已被拦下，调用方不得再执行移动。</returns>
    private bool RejectBoardMoveIfFull(RuntimeEntity e, int toPlayerId)
    {
        var board = Players[toPlayerId].Board;
        if (board.Count < Rules.MaxBoardSize) return false;

        // 从牌库来的：不移动，原地不动（保留自己的区域与流水号）。
        if (e.Zone == ZoneRef.Deck) return true;

        // 从其它区域（无来源的 token / 手牌 / 墓地复活）：凭空消失。
        Detach(e);
        e.EntrySerial++;
        e.Zone = ZoneRef.None;
        _all.Remove(e);
        return true;
    }

    // For offline replay only. A companion world can replace one genuine
    // chance outcome while replaying the exact earlier public/private views.
    // No card identity, menu, event or caller-selected permutation is exposed.
    private int _offlineDeckChanceCount = -1;
    private int _offlineDeckChanceTarget;
    private int _offlineDeckChanceSeed;
    internal int OfflineDeckChanceCount => _offlineDeckChanceCount;
    internal void EnableOfflineDeckChance(int boundary,int seed)
    {
        if (_offlineDeckChanceCount != -1 || boundary < 0 || (boundary == 0) != (seed == 0))
            throw new ArgumentException("Invalid offline deck chance request.");
        _offlineDeckChanceCount=0;
        _offlineDeckChanceTarget=boundary;
        _offlineDeckChanceSeed=seed;
    }

    private void ApplyOfflineDeckChance(List<RuntimeEntity> deck)
    {
        if (_offlineDeckChanceCount < 0 || deck.Count < 2) return;
        if (++_offlineDeckChanceCount == _offlineDeckChanceTarget)
            ShuffleZoneInPlace(deck, new Random(_offlineDeckChanceSeed));
    }

    /// <summary>
    /// 洗某玩家的一个区域（Fisher-Yates，用世界随机源）。
    /// 与 MatchRunner.ShuffleDeck 同一算法；洗牌点不止开局与换牌，所以放在这里。
    /// </summary>
    public void ShuffleZone(ZoneRef zone, int playerId)
    {
        var list = Players[playerId].Zone(zone);
        if (list == null || list.Count < 2) return;
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = Rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        if (zone == ZoneRef.Deck)
        {
            ApplyOfflineDeckChance(list);
            if (TurnNumber > 0)
                EmitEvent(new VmEvent { Kind = CoreEvent.OnDeckShuffled, PlayerId = playerId, Amount = list.Count });
        }
    }

    /// <summary>
    /// 破坏（Destroy）：进墓地 + 触发 OnDestroy + shadow+1。
    /// 只有真正的「被破坏」才调用它；放逐 / 回手 / 变形一律不要用。
    /// </summary>
    /// <summary>
    /// 统一伤害管线。能力伤害必须走这里，
    /// 否则屏障、超进化免伤、伤害上限全部被绕过。
    /// </summary>
    /// <summary>
    /// 该实体是否免疫「来自某个来源的能力效果」。
    ///
    /// 统一判定入口，取代各处手写的 Keywords.Contains：
    ///   · 走 HasEffectiveKeyword，光环授予的免疫词条同样生效
    ///   · sourceRef 与 target 相同时放行 —— 自身能力改自己的攻防
    ///     不该被自己的「不受能力影响」挡住，否则卡面自相矛盾
    ///   · isStatMod = true 时，immune_effects_except_stats 放行
    /// </summary>
    public bool IsImmuneToEffectFrom(RuntimeEntity target, Vm.EntityRef? sourceRef = null,
                                     bool isStatMod = false)
    {
        if (target == null) return false;

        var kwAll = Schema.Keyword("immune_effects");
        var kwXs = Schema.Keyword("immune_effects_except_stats");

        bool immune = HasEffectiveKeyword(target, kwAll)
                   || (!isStatMod && HasEffectiveKeyword(target, kwXs));
        // 这是**只读查询**函数，绝不能改状态。
        // 致死锁存放在真正的扣血点（CombatResolver.ApplyDamage / DoModifyStats）——
        // 塞在这里既不会被调用，又污染语义（175 号第二部分 1）。
        if (!immune) return false;

        // 自身能力作用于自身：放行。
        if (sourceRef != null && sourceRef.Value.EntityId == target.EntityId) return false;
        return true;
    }

    /// <summary>
    /// 该实体此刻是否**有效持有**某个关键词。
    ///
    /// 三个来源按顺序判定：
    ///   1. 自身印制/已授予的词条
    ///   2. 场上或纹章区的 PassiveAura 里 ModifyKeywordNode(Grant) 给他的
    ///      —— 「当本卡在场时，我方其他随从获得【守护】」必须实时生效，
    ///         光环源离场或被沉默后立刻失效
    /// <summary>读取当前费用，手牌的常驻修正按查询时的局面计算。</summary>
    public int EffectiveCost(RuntimeEntity card)
    {
        if (card == null) return 0;
        int storedCost = Math.Max(0, card.Cost);
        if (card.Zone != ZoneRef.Hand) return storedCost;
        if (card.NetHandCost is int synced) return synced;
        if (card.IsSilenced || card.Def == null) return storedCost;

        var abilities = (card.Def.Abilities ?? Array.Empty<AbilityDef>())
            .Concat(ActiveGrants().Where(x => x.e == card).Select(x => x.ab));
        Vm.VmEval eval = null;
        Vm.VmScope scope = null;
        long cost = storedCost;
        foreach (var ability in abilities)
        {
            if (ability?.Trigger is not { Event: CoreEvent.PassiveAura, ActiveZone: ActiveZoneScope.Hand } trigger
                || (trigger.DuringTurn == TurnOwnerScope.Self && card.PlayerId != ActivePlayer)
                || (trigger.DuringTurn == TurnOwnerScope.Opponent && card.PlayerId == ActivePlayer)
                || ability.Body?.Any(ModifyCostNode.IsHandCostRule) != true) continue;

            // 条件中的费用属性读取现存费用，避免常驻公式递归引用报价。
            eval ??= new Vm.VmEval(this, useStoredCosts: true);
            scope ??= new Vm.VmScope { Controller = card.PlayerId, Owner = ZoneScope.Self, Source = Vm.EntityRef.From(card) };
            scope.SourceAbility = ability;
            try
            {
                if (eval.EvalBool(ability.Condition, scope)) cost += HandCostDelta(ability.Body, eval, scope);
            }
            catch (Vm.VmFaultException)
            {
                // 无法确定的公式不参与这次报价，也不改变对局随机序列。
            }
        }
        return (int)Math.Clamp(cost, 0L, int.MaxValue);
    }

    private static long HandCostDelta(IReadOnlyList<EffectNode> body, Vm.VmEval eval, Vm.VmScope scope)
    {
        if (body == null) return 0;
        long delta = 0;
        foreach (var node in body)
        {
            if (!ModifyCostNode.IsHandCostRule(node) || !eval.EvalBool(node.If, scope)) continue;
            if (node is ModifyCostNode modifier) delta += eval.EvalNum(modifier.Value, scope);
            else if (node is ConditionalNode condition)
                delta += HandCostDelta(eval.EvalBool(condition.Condition, scope) ? condition.Then : condition.Else, eval, scope);
        }
        return delta;
    }

    /// <summary>
    /// 该实体当前享有的常驻光环攻防修正。按当时局面求值条件、回合限定与目标范围。
    /// </summary>
    /// <summary>
    /// 展开常驻光环体中的条件节点（ConditionalNode / node.If），只产出当前条件成立的叶子动作节点。
    /// 这样 `aura: if overflow: ...` 与 `aura if overflow: ...` 在攻防 / 关键词 / 伤害修正 / 授予能力 / 双倍入手五条路径上完全等价。
    /// </summary>
    private static IEnumerable<Ast.EffectNode> ExpandAuraNodes(
        IReadOnlyList<Ast.EffectNode> body, Vm.VmEval eval, Vm.VmScope scope)
    {
        if (body == null) yield break;
        foreach (var n in body)
        {
            if (n == null) continue;
            bool ifOk;
            try { ifOk = n.If == null || eval.EvalBool(n.If, scope); }
            catch { ifOk = false; }
            if (!ifOk) continue;

            if (n is Ast.ConditionalNode cn)
            {
                bool condOk;
                try { condOk = cn.Condition == null || eval.EvalBool(cn.Condition, scope); }
                catch { condOk = false; }
                var branch = condOk ? cn.Then : cn.Else;
                if (branch != null)
                    foreach (var child in ExpandAuraNodes(branch, eval, scope))
                        yield return child;
                continue;
            }
            yield return n;
        }
    }

    public (int Atk, int Life) AuraStatBonus(RuntimeEntity target)
    {
        int atk = 0, life = 0;
        if (target == null) return (0, 0);
        var eval = new Vm.VmEval(this);
        for (int pid = 0; pid < 2; pid++)
        {
            var sources = new List<RuntimeEntity>();
            sources.AddRange(Players[pid].Board);
            sources.AddRange(Players[pid].CrestArea);

            foreach (var src in sources)
            {
                if (src?.Def?.Abilities == null || src.IsSilenced) continue;

                Vm.VmScope scope = null;

                foreach (var ab in src.Def.Abilities)
                {
                    if (ab?.Trigger == null || ab.Trigger.Event != CoreEvent.PassiveAura) continue;
                    if (ab.Body == null) continue;
                    // EntityRef.From takes a full snapshot. Ordinary cards have no
                    // passive aura, so do not materialize one before finding an aura.
                    scope ??= new Vm.VmScope
                    {
                        Owner = ZoneScope.Self,
                        Controller = src.PlayerId,
                        Source = Vm.EntityRef.From(src),
                    };
                    scope.SourceAbility = ab;

                    bool condOk;
                    try { condOk = ab.Condition == null || eval.EvalBool(ab.Condition, scope); }
                    catch { condOk = true; }
                    if (!condOk) continue;

                    // 回合限定（"在你的回合中，本随从 +2/+0"）
                    if (ab.Trigger.DuringTurn == Core.TurnOwnerScope.Self && src.PlayerId != ActivePlayer) continue;
                    if (ab.Trigger.DuringTurn == Core.TurnOwnerScope.Opponent && src.PlayerId == ActivePlayer) continue;

                    foreach (var n in ExpandAuraNodes(ab.Body, eval, scope))
                    {
                        if (n is not Ast.ModifyStatsNode ms || ms.Op != Ast.StatModOp.Add) continue;
                        if (ms.Attack == null && ms.Life == null) continue;
                        if (!AuraTargets(eval, ms.Target, scope, target)) continue;
                        // 必须用 EvalNum 而不是只认 Const：
                        // 「本随从获得 +X/+0，X 为我方墓场数」这类动态光环
                        // 在只认常量时加成恒为 0（175 号第二部分 3-2）。
                        if (ms.Attack != null)
                        {
                            try { atk += eval.EvalNum(ms.Attack, scope); } catch { }
                        }
                        if (ms.Life != null)
                        {
                            try { life += eval.EvalNum(ms.Life, scope); } catch { }
                        }
                    }
                }
            }
        }

        // ── 运行时授予的常驻攻防光环（181 号文档 2）──
        //
        // HasEffectiveKeyword 与 QueryDamageModifiers 都在末尾扫了 _granted，
        // 唯独这里只扫 src.Def.Abilities。于是「赋予随从：在你的回合中 +2/+0」
        // 这类通过 GrantAbilityNode 授予的光环完全不生效。
        foreach (var (ge, gab, _, _) in ActiveGrants().ToList())
        {
            // 与 HasEffectiveKeyword / QueryDamageModifiers 口径完全一致：
            // 纹章区里的实体同样能承载授予的常驻光环（182 号文档问题 1）。
            if (ge == null || ge.IsSilenced) continue;
            if (ge.Zone is not (ZoneRef.Board or ZoneRef.CrestArea or ZoneRef.Leader)) continue;
            if (gab?.Trigger == null || gab.Trigger.Event != CoreEvent.PassiveAura || gab.Body == null) continue;
            if (gab.Trigger.DuringTurn == Core.TurnOwnerScope.Self && ge.PlayerId != ActivePlayer) continue;
            if (gab.Trigger.DuringTurn == Core.TurnOwnerScope.Opponent && ge.PlayerId == ActivePlayer) continue;

            var gscope = new Vm.VmScope
            {
                Owner = ZoneScope.Self,
                Controller = ge.PlayerId,
                Source = Vm.EntityRef.From(ge),
                SourceAbility = gab,
            };
            bool gcondOk;
            try { gcondOk = gab.Condition == null || eval.EvalBool(gab.Condition, gscope); }
            catch { gcondOk = true; }
            if (!gcondOk) continue;

            foreach (var n in ExpandAuraNodes(gab.Body, eval, gscope))
            {
                if (n is not Ast.ModifyStatsNode ms || ms.Op != Ast.StatModOp.Add) continue;
                if (!AuraTargets(eval, ms.Target, gscope, target)) continue;
                if (ms.Attack != null) { try { atk += eval.EvalNum(ms.Attack, gscope); } catch { } }
                if (ms.Life != null) { try { life += eval.EvalNum(ms.Life, gscope); } catch { } }
            }
        }

        return (atk, life);
    }

    ///
    /// 不能只信 MountInnateProperties：它只在出生那一刻跑一次，
    /// 既不会随光环源离场而撤销，也不会随光环源入场而补上。
    /// </summary>
    private readonly HashSet<(int EntityId, int KeywordId)> _keywordQueries = new();

    internal bool IsFanfareSuppressed(RuntimeEntity card, CardKind kind)
    {
        if (card == null || kind is not (CardKind.Follower or CardKind.Amulet)) return false;
        var keyword = Schema.Keyword("suppress_fanfare");
        return (kind == CardKind.Follower && HasEffectiveKeyword(card, keyword))
            || HasEffectiveKeyword(Players[card.PlayerId].Leader, keyword);
    }

    public bool HasEffectiveKeyword(RuntimeEntity target, SymbolId<KeywordTag> kw)
        => MatchesEffectiveKeyword(target, kw, null);

    internal bool HasEffectiveKeywordValue(RuntimeEntity target, SymbolId<KeywordTag> kw, int expected, int fallback)
        => MatchesEffectiveKeyword(target, kw, value => (value ?? fallback) == expected);

    private bool MatchesEffectiveKeyword(RuntimeEntity target, SymbolId<KeywordTag> kw, Func<int?, bool> matchesValue)
    {
        if (target == null || !kw.IsValid) return false;
        if (target.Keywords.Contains(kw)
            && (matchesValue == null || matchesValue(target.KeywordValues.TryGetValue(kw, out var value) ? value : null)))
            return true;
        if (target.IsSilenced) return false;
        var key = (target.EntityId, kw.Id);
        if (!_keywordQueries.Add(key)) return false;
        try { return HasKeywordAura(target, kw, matchesValue); }
        finally { _keywordQueries.Remove(key); }
    }

    internal List<RuntimeEntity> FilterEffectChoiceTargets(IEnumerable<RuntimeEntity> candidates, int controller)
    {
        var ambush = Schema.Keyword("ambush");
        var aura = Schema.Keyword("aura");
        var legal = candidates.Where(target => target != null && (target.Zone != ZoneRef.Board
            || (!IsProtectedAmulet(target) && (target.PlayerId == controller
                || (!HasEffectiveKeyword(target, ambush) && !HasEffectiveKeyword(target, aura)))))).ToList();

        var forceTarget = Schema.Keyword("taunt_only_me");
        var forced = legal.Where(target => target.Zone == ZoneRef.Board && target.PlayerId != controller
            && HasEffectiveKeyword(target, forceTarget)).ToList();
        return forced.Count > 0 ? forced : legal;
    }

    private bool HasKeywordAura(RuntimeEntity target, SymbolId<KeywordTag> kw, Func<int?, bool> matchesValue)
    {
        var eval = new Vm.VmEval(this);
        for (int pid = 0; pid < 2; pid++)
        {
            var sources = new List<RuntimeEntity>();
            sources.AddRange(Players[pid].Board);
            sources.AddRange(Players[pid].CrestArea);

            foreach (var src in sources)
            {
                if (src?.Def?.Abilities == null || src.IsSilenced) continue;
                Vm.VmScope scope = null;

                foreach (var ab in src.Def.Abilities)
                {
                    if (ab?.Trigger == null || ab.Trigger.Event != CoreEvent.PassiveAura) continue;
                    if (ab.Body == null) continue;
                    // 带上来源能力：左上角点开这条光环时要能高亮对应的那句话。
                    // EntityRef.From takes a full snapshot. Ordinary cards have no
                    // passive aura, so do not materialize one before finding an aura.
                    scope ??= new Vm.VmScope
                    {
                        Owner = ZoneScope.Self,
                        Controller = src.PlayerId,
                        Source = Vm.EntityRef.From(src),
                    };
                    scope.SourceAbility = ab;

                    if (ab.Trigger.DuringTurn == TurnOwnerScope.Self && src.PlayerId != ActivePlayer) continue;
                    if (ab.Trigger.DuringTurn == TurnOwnerScope.Opponent && src.PlayerId == ActivePlayer) continue;

                    if (ab.Condition != null && !eval.EvalBool(ab.Condition, scope)) continue;
                    foreach (var n in ExpandAuraNodes(ab.Body, eval, scope))
                    {
                        if (n is not Ast.ModifyKeywordNode mk) continue;
                        if (mk.Op != Ast.KeywordOp.Grant || !mk.Keyword.Equals(kw)) continue;
                        if (AuraTargets(eval, mk.Target, scope, target, allowHandFollowerFallback: kw.Name != "cannot_be_played")
                            && (matchesValue == null || matchesValue(mk.Value != null ? eval.EvalNum(mk.Value, scope) : null)))
                            return true;
                    }
                }
            }
        }

        // 运行时被授予的常驻关键词光环。
        //
        // 口径与 AuraStatBonus / QueryDamageModifiers 完全统一（182 号文档问题 1）：
        //   · 宿主必须存活、未被沉默、且在战场或纹章区；
        //   · 必须满足 DuringTurn 回合限制与 gab.Condition；
        //   · 目标是否受光环影响交给 AuraTargets 判定，
        //     **不能**写死「只能作用于宿主自己」—— 否则
        //     「赋予 A 一条：使你的其他随从获得守护」永远不生效。
        foreach (var (ge, gab, _, _) in ActiveGrants().ToList())
        {
            if (ge == null || ge.IsSilenced) continue;
            if (ge.Zone is not (ZoneRef.Board or ZoneRef.CrestArea or ZoneRef.Leader)) continue;
            if (gab?.Trigger == null || gab.Trigger.Event != CoreEvent.PassiveAura) continue;
            if (gab.Body == null) continue;
            if (gab.Trigger.DuringTurn == Core.TurnOwnerScope.Self && ge.PlayerId != ActivePlayer) continue;
            if (gab.Trigger.DuringTurn == Core.TurnOwnerScope.Opponent && ge.PlayerId == ActivePlayer) continue;

            var gscope = new Vm.VmScope
            {
                Owner = ZoneScope.Self,
                Controller = ge.PlayerId,
                Source = Vm.EntityRef.From(ge),
                SourceAbility = gab,
            };
            if (gab.Condition != null && !eval.EvalBool(gab.Condition, gscope)) continue;
            foreach (var n in ExpandAuraNodes(gab.Body, eval, gscope))
                if (n is Ast.ModifyKeywordNode mk2
                    && mk2.Op == Ast.KeywordOp.Grant && mk2.Keyword.Equals(kw))
                {
                    if (AuraTargets(eval, mk2.Target, gscope, target, allowHandFollowerFallback: kw.Name != "cannot_be_played")
                        && (matchesValue == null || matchesValue(mk2.Value != null ? eval.EvalNum(mk2.Value, gscope) : null)))
                        return true;
                }
        }

        return false;
    }

    /// <summary>
    /// 实时枚举对 target 生效的所有伤害修正。
    ///
    /// **绝不缓存成死数字**：光环要「在则有、离场或被沉默立刻无」。
    /// 每次结算伤害都重新扫全场的 PassiveAura，并按当时的局面求值 X。
    /// </summary>
    public IEnumerable<(Ast.DamageModifierNode Node, Vm.VmScope Scope)> QueryDamageModifiers(
        RuntimeEntity target)
    {
        if (target == null) yield break;
        var eval = new Vm.VmEval(this);

        for (int pid = 0; pid < 2; pid++)
        {
            var sources = new List<RuntimeEntity>();
            sources.AddRange(Players[pid].Board);
            sources.AddRange(Players[pid].CrestArea);

            foreach (var src in sources)
            {
                if (src?.Def?.Abilities == null || src.IsSilenced) continue;

                Vm.VmScope scope = null;

                foreach (var ab in src.Def.Abilities)
                {
                    if (ab?.Trigger == null || ab.Trigger.Event != CoreEvent.PassiveAura) continue;
                    if (ab.Body == null) continue;
                    // 带上来源能力：左上角点开这条光环时要能高亮对应的那句话。
                    // EntityRef.From takes a full snapshot. Ordinary cards have no
                    // passive aura, so do not materialize one before finding an aura.
                    scope ??= new Vm.VmScope
                    {
                        Owner = ZoneScope.Self,
                        Controller = src.PlayerId,
                        Source = Vm.EntityRef.From(src),
                    };
                    scope.SourceAbility = ab;

                    bool condOk;
                    try { condOk = ab.Condition == null || eval.EvalBool(ab.Condition, scope); }
                    catch { condOk = true; }
                    if (!condOk) continue;

                    foreach (var n in ExpandAuraNodes(ab.Body, eval, scope))
                    {
                        if (n is not Ast.DamageModifierNode dm) continue;
                        if (AuraTargets(eval, dm.Target, scope, target)) yield return (dm, scope);
                    }
                }
            }
        }

        // 运行时被授予的伤害修正光环。
        //
        // 口径与 AuraStatBonus / HasEffectiveKeyword 完全统一（182 号文档问题 1）：
        //   · 宿主存活 / 未沉默 / 在战场或纹章区；
        //   · 满足 DuringTurn 与 gab.Condition；
        //   · 目标由 AuraTargets 判定，去掉「只能作用于宿主自己」的死限制 ——
        //     否则「赋予 A：使你的主战者受到的伤害 -1」永远不生效。
        // scope 的 Source/Controller 也必须指向**宿主 ge**，
        // 早先写成 target 会让条件里的 $self 读错实体。
        foreach (var (ge, gab, _, _) in ActiveGrants().ToList())
        {
            if (ge == null || ge.IsSilenced) continue;
            if (ge.Zone is not (ZoneRef.Board or ZoneRef.CrestArea or ZoneRef.Leader)) continue;
            if (gab?.Trigger == null || gab.Trigger.Event != CoreEvent.PassiveAura) continue;
            if (gab.Body == null) continue;
            if (gab.Trigger.DuringTurn == Core.TurnOwnerScope.Self && ge.PlayerId != ActivePlayer) continue;
            if (gab.Trigger.DuringTurn == Core.TurnOwnerScope.Opponent && ge.PlayerId == ActivePlayer) continue;

            var gscope = new Vm.VmScope
            {
                Owner = ZoneScope.Self,
                Controller = ge.PlayerId,
                Source = Vm.EntityRef.From(ge),
                SourceAbility = gab,
            };
            bool condOk;
            try { condOk = gab.Condition == null || eval.EvalBool(gab.Condition, gscope); }
            catch { condOk = true; }
            if (!condOk) continue;

            foreach (var n in ExpandAuraNodes(gab.Body, eval, gscope))
                if (n is Ast.DamageModifierNode dm2 && AuraTargets(eval, dm2.Target, gscope, target))
                    yield return (dm2, gscope);
        }
    }

    private bool AuraTargets(Vm.VmEval eval, Ast.TargetSpec spec, Vm.VmScope scope, RuntimeEntity target,
        bool allowHandFollowerFallback = true)
    {
        if (spec == null || target == null) return false;
        var norm = Vm.CardVm.NormalizeZoneWhere(spec);
        try
        {
            foreach (var r in eval.ResolveRef(norm, scope))
                if (r.EntityId == target.EntityId) return true;
        }
        catch { return false; }

        // 手牌中的随从不在 Board 上，按区域解析永远匹配不到。
        // 但「我方随从的爆能强化无法发动」这类光环必须对**手牌**生效 ——
        // 爆能档位是在出牌前算的，那时卡还在手里。
        //
        // 两个必须同时满足的前提（179 号文档 P1-5）：
        //   1. 选择器必须是**区域查询**。$self 这类槽位选择器的 Owner 默认是 Any，
        //      若也走这条兜底，场上任何一张带 Target=$self 光环的卡都会把手牌
        //      全部传染成「受光环影响」（EnhanceTiers 查 suppress_enhance 时踩到）。
        //   2. 归属方要比的是**光环持有者**（scope.Controller），
        //      早先比 ActivePlayer，对手的光环会错误地套到我方手牌上。
        // 另外必须真的核对 Where，否则「友方随从」这类限定被整段跳过。
        if (allowHandFollowerFallback && norm.SourceKind == Ast.TargetSourceKind.Zone
            && target.Zone == ZoneRef.Hand && target.Def?.Kind == CardKind.Follower)
        {
            int auraOwner = scope.Controller;
            bool ownerOk = norm.Owner == ZoneScope.Any
                           || (norm.Owner == ZoneScope.Self && target.PlayerId == auraOwner)
                           || (norm.Owner == ZoneScope.Opponent && target.PlayerId != auraOwner);
            if (!ownerOk) return false;

            if (norm.Where == null || (norm.Where is Ast.ConstBoolExpr cb && cb.Value)) return true;

            var sub = scope.Derive();
            sub.BindRefs(Ast.TargetSpec.SlotItem, new[] { Vm.EntityRef.From(target) });
            try { return eval.EvalBool(Vm.CardVm.NormalizeWhereForItem(norm.Where), sub); }
            catch { return false; }
        }

        return false;
    }

    internal IEnumerable<(AuraGrantSource Source, AbilityDef Ability)> AuraGrantedAbilities(RuntimeEntity target, CoreEvent moment)
    {
        if (target == null || target.IsSilenced || target.Zone is not (ZoneRef.Board or ZoneRef.Leader or ZoneRef.CrestArea)) yield break;

        var printed = Players.SelectMany(p => p.Board.Concat(p.CrestArea))
            .SelectMany(e => (e.Def?.Abilities ?? Array.Empty<AbilityDef>()).Select(a => (Source: e, Aura: a)));
        var granted = ActiveGrants().Select(g => (Source: g.e, Aura: g.ab));
        var eval = new VmEval(this);
        foreach (var (source, aura) in printed.Concat(granted))
        {
            if (source == null || source.IsSilenced || source.Zone is not (ZoneRef.Board or ZoneRef.CrestArea or ZoneRef.Leader)) continue;
            if (aura?.Trigger is not { Event: CoreEvent.PassiveAura, ActiveZone: ActiveZoneScope.Board } || aura.Body == null) continue;
            if (aura.Trigger.DuringTurn == TurnOwnerScope.Self && source.PlayerId != ActivePlayer) continue;
            if (aura.Trigger.DuringTurn == TurnOwnerScope.Opponent && source.PlayerId == ActivePlayer) continue;

            var sourceRef = EntityRef.From(source);
            var scope = new VmScope { Controller = source.PlayerId, Source = sourceRef, SourceAbility = aura };
            if (!eval.EvalBool(aura.Condition, scope)) continue;
            foreach (var grant in ExpandAuraNodes(aura.Body, eval, scope).OfType<GrantAbilityNode>())
            {
                var trigger = grant.Granted?.Trigger;
                if (trigger == null || (trigger.Event != moment && trigger.SecondaryEvent != moment)) continue;
                if (AuraTargets(eval, grant.Target, scope, target, allowHandFollowerFallback: false))
                {
                    var origin = new AuraGrantSource(source.EntityId, source.EntrySerial, aura);
                    if (!target.IsAbilityLost(grant.Granted, origin)) yield return (origin, grant.Granted);
                }
            }
        }
    }

    /// <summary>
    /// 结算「受到伤害」侧的**增减**（76-c 4.2 第 2 步）。
    ///
    /// 拆开来是因为文档要求：先汇总全部增减、再汇总全部上限。
    /// 早先这个方法内部把 TakenCap 也一起算了，于是 CombatResolver 在它之后
    /// 才加的 damage_taken_bonus（易伤）直接突破了上限（179 号文档 P1-11）。
    /// </summary>
    public int ApplyTakenDelta(RuntimeEntity target, int amount, Ast.DamageSourceMask source)
    {
        // 只拦 target 为空，**不能**拦 amount <= 0（181/182 号文档问题 2）：
        // 上一阶段 ApplyDealtDelta 可能已把伤害减成 -1 或 0，
        // 若在这里直接返回，目标身上的「受到的伤害 +3」永远加不回来。
        // 原始伤害 <= 0 的情况在 CombatResolver.ApplyDamage 入口就已拦截。
        if (target == null) return amount;
        var eval = new Vm.VmEval(this);
        int dealt = amount;

        foreach (var (dm, scope) in QueryDamageModifiers(target).ToList())
        {
            if (dm.Kind != Ast.DamageAuraKind.TakenDelta) continue;
            if ((dm.SourceMask & source) == 0) continue;
            if (!MatchesIncoming(dm, scope, amount, eval)) continue;
            int x;
            try { x = eval.EvalNum(dm.Amount, scope); } catch { continue; }
            if (dm.Charges > 0 && (dealt <= 0 || x == 0)) continue;
            dealt = dm.IsReduction ? dealt - x : dealt + x;
            ConsumeDamageCharge(dm, scope);
            // 绝不能在这里提前 return 0（181 号文档 1）：
            // 同一目标可能同时挂着「受到 -1」和「受到 +1」两条修正，
            // 第一轮算到 0 就退出的话，后面的 +1 增伤被整个吞掉；
            // 也可能 1-2=-1 被提前钳成 0，再加 1 变成 1 伤而不是 0 伤。
            // 统一让循环跑完，最后交给 CombatResolver.ApplyDamage
            // 在「全部增减汇总完毕」之后做一次 <= 0 截断。
        }
        // 保留带符号值（可能为负），由调用方在加减伤全部汇总后统一截断。
        return dealt;
    }

    /// <summary>结算「受到伤害」侧的**上限**（76-c 4.2 第 3 步，取最严格的那个）。</summary>
    public int ApplyTakenCap(RuntimeEntity target, int amount, Ast.DamageSourceMask source)
    {
        if (target == null || amount <= 0) return amount;
        var eval = new Vm.VmEval(this);
        int dealt = amount;

        foreach (var (dm, scope) in QueryDamageModifiers(target).ToList())
        {
            if (dm.Kind != Ast.DamageAuraKind.TakenCap) continue;
            if ((dm.SourceMask & source) == 0) continue;
            if (!MatchesIncoming(dm, scope, amount, eval)) continue;
            int x;
            try { x = eval.EvalNum(dm.Amount, scope); } catch { continue; }
            if (x < 0) x = 0;
            if (dealt <= x) continue;
            dealt = x;
            ConsumeDamageCharge(dm, scope);
        }
        return Math.Max(0, dealt);
    }

    private static bool MatchesIncoming(DamageModifierNode modifier, VmScope scope, int amount, VmEval eval)
        => (modifier.Charges == 0 || scope.SourceAbility?.DamageChargesRemaining > 0)
            && (modifier.MaxIncoming == null || (amount > 0 && amount <= eval.EvalNum(modifier.MaxIncoming, scope)));

    private void ConsumeDamageCharge(DamageModifierNode modifier, VmScope scope)
    {
        if (modifier.Charges == 0 || scope.SourceAbility is not { } ability) return;
        if (--ability.DamageChargesRemaining == 0) _granted.RemoveAll(g => g.ab == ability);
    }

    /// <summary>
    /// 兼容包装：先增减、再上限，一次算完「受到伤害」侧。
    ///
    /// 注意：它把两阶段压成一步，不符合 76-c 4.2「先汇总全部增减、
    /// 再汇总全部上限」的要求 —— 若目标同时有易伤和上限，
    /// 易伤会先被上限截掉。统一伤害管线 CombatResolver.ApplyDamage
    /// 已经改用 ApplyTakenDelta / ApplyTakenCap 两段式，
    /// 这个包装只留给尚未拆分的旧路径，新代码不要用。
    /// </summary>
    public int ApplyTakenModifiers(RuntimeEntity target, int amount, Ast.DamageSourceMask source)
        => ApplyTakenCap(target, ApplyTakenDelta(target, amount, source), source);

    /// <summary>结算「造成伤害」侧的修正。currentTarget 用于找出伤害来源实体。</summary>
    public void ApplyDamage(RuntimeEntity target, int amount, int sourcePlayerId,
                            Ast.DamageSourceMask source = Ast.DamageSourceMask.Ability,
                            RuntimeEntity sourceEntity = null)
    {
        // OnDamaged 由 CombatResolver.ApplyDamage 内部统一通过 EmitOrEnqueue 发出，
        // 这里**绝不能再发一次**。
        //
        // 早先这里补发过一条，理由是「CombatResolver 的 vm 参数为 null，
        // 能力伤害既不进 EventLog 也不进触发队列」。但那个问题真正的修法
        // 是让 CombatResolver 改走 _state.EmitEvent —— 已经做了。
        // 之后再补发就是双发：界面上叠两个伤害数字，
        // 所有「受到伤害时」的能力也会触发两次。
        new CombatResolver(this, Schema).ApplyDamage(target, amount, sourcePlayerId, source: source, sourceEntity: sourceEntity);
    }

    /// <summary>
    /// 兼容包装：一次算完「造成伤害」侧（含增减与上限）。
    ///
    /// 注意：同 ApplyTakenModifiers，两阶段压成一步不符合 76-c 4.2。
    /// 统一管线已改用 ApplyDealtDelta / ApplyDealtCap，新代码不要用。
    /// </summary>
    public int ApplyDealtModifiers(int sourcePlayerId, RuntimeEntity sourceEntity,
                                   int amount, Ast.DamageSourceMask source)
    {
        if (amount <= 0) return amount;
        var eval = new Vm.VmEval(this);
        int dealt = amount;

        // 直接复用 QueryDamageModifiers(sourceEntity)：
        // 它已经实现了「全场 PassiveAura + 运行时授予 + AuraTargets 匹配」。
        // 之前这里手写了一遍扫描，既没扫 _granted（单选赋予某随从
        // 「造成的伤害 -3」无效），又只按 src.PlayerId 匹配玩家
        // （随从 A 自己的「造成伤害上限 1」会把队友随从 B 的伤害也锁成 1）。
        // 伤害源实体与**它所属的主战者**都要查：主战者身上的
        // 「我方造成的伤害 +1」光环此前完全没被扫到（174 号文档 二.4）。
        var mods = new List<(Ast.DamageModifierNode Node, Vm.VmScope Scope)>();
        if (sourceEntity != null) mods.AddRange(QueryDamageModifiers(sourceEntity));
        if (sourcePlayerId is 0 or 1 && Players[sourcePlayerId].Leader != null
            && !ReferenceEquals(Players[sourcePlayerId].Leader, sourceEntity))
            mods.AddRange(QueryDamageModifiers(Players[sourcePlayerId].Leader));

        foreach (var (dm, scope) in mods)
        {
            if ((dm.SourceMask & source) == 0) continue;
            int x;
            try { x = eval.EvalNum(dm.Amount, scope); } catch { continue; }

            if (dm.Kind == Ast.DamageAuraKind.DealtDelta)
            {
                dealt = dm.IsReduction ? dealt - x : dealt + x;
                // 同 ApplyTakenDelta：绝不在这里提前截断（181 号文档 1）。
                // 「造成 -1」与「造成 +1」并存时，第一轮算到 0 就 return
                // 会把后面的 +1 吞掉；1-2=-1 被提前钳成 0 再加 1 又会变成
                // 1 伤而不是 0 伤。全部汇总完再统一截断。
            }
            else if (dm.Kind == Ast.DamageAuraKind.DealtCap)
            {
                if (x < 0) x = 0;
                if (dealt > x) dealt = x;
            }
        }

        // 增减阶段保留带符号值（可能为负），上限阶段才钳到 0。
        // 最终的统一截断由 CombatResolver.ApplyDamage 负责。
        return Math.Max(0, dealt);
    }

    /// <summary>「造成伤害」侧只算增减（76-c 4.2 第 2 步）。</summary>
    public int ApplyDealtDelta(int sourcePlayerId, RuntimeEntity sourceEntity,
                               int amount, Ast.DamageSourceMask source)
        => ApplyDealtFiltered(sourcePlayerId, sourceEntity, amount, source, capPhase: false);

    /// <summary>「造成伤害」侧只算上限（76-c 4.2 第 3 步）。</summary>
    public int ApplyDealtCap(int sourcePlayerId, RuntimeEntity sourceEntity,
                             int amount, Ast.DamageSourceMask source)
        => ApplyDealtFiltered(sourcePlayerId, sourceEntity, amount, source, capPhase: true);

    private int ApplyDealtFiltered(int sourcePlayerId, RuntimeEntity sourceEntity,
                                   int amount, Ast.DamageSourceMask source, bool capPhase)
    {
        if (amount <= 0) return amount;
        var eval = new Vm.VmEval(this);
        int dealt = amount;

        var mods = new List<(Ast.DamageModifierNode Node, Vm.VmScope Scope)>();
        if (sourceEntity != null) mods.AddRange(QueryDamageModifiers(sourceEntity));
        if (sourcePlayerId is 0 or 1 && Players[sourcePlayerId].Leader != null
            && !ReferenceEquals(Players[sourcePlayerId].Leader, sourceEntity))
            mods.AddRange(QueryDamageModifiers(Players[sourcePlayerId].Leader));

        foreach (var (dm, scope) in mods)
        {
            if ((dm.SourceMask & source) == 0) continue;
            int x;
            try { x = eval.EvalNum(dm.Amount, scope); } catch { continue; }

            if (!capPhase && dm.Kind == Ast.DamageAuraKind.DealtDelta)
            {
                dealt = dm.IsReduction ? dealt - x : dealt + x;
                // 同 ApplyTakenDelta：不提前截断，让全部增减汇总完再截断
                // （181 号文档 1）。
            }
            else if (capPhase && dm.Kind == Ast.DamageAuraKind.DealtCap)
            {
                if (x < 0) x = 0;
                if (dealt > x) dealt = x;
            }
        }
        // 增减阶段保留带符号值；上限阶段才钳到 0（181 号文档 1）。
        return capPhase ? Math.Max(0, dealt) : dealt;
    }
    /// <summary>IVmWorld 接口实现：能力破坏，受保护拦截。</summary>
    void IVmWorld.DestroyEntity(RuntimeEntity e) => DestroyEntity(e);

    public void DestroyEntity(RuntimeEntity e, bool byRule = false, bool bySuperEvolved = false,
        EntityRef? effectSource = null, bool fromFanfare = false)
        => DestroyByEffect(e, byRule, bySuperEvolved, allowLeaveReplacement: true, effectSource, fromFanfare);

    private void DestroyByEffect(RuntimeEntity e, bool byRule, bool bySuperEvolved, bool allowLeaveReplacement,
        EntityRef? effectSource = null, bool fromFanfare = false)
    {
        if (e == null) return;
        if (e.Zone != ZoneRef.Board) return;

        // 超进化铁律：自己的回合内，超进化随从不能被任何能力或效果破坏。
        // 这条规则之前完全没有实现，法术可以直接炸死刚超进化的随从。
        if (e.IsSuperEvolved && e.PlayerId == ActivePlayer) return;

        // 土之印或线索层数归零由规则破坏，能力破坏需要通过保护判定。
        if (!byRule && (IsProtectedAmulet(e)
            || HasEffectiveKeyword(e, Schema.Keyword("cannot_destroy"))
            || IsImmuneToEffectFrom(e))) return;

        // 已由消失改为破坏时直接结算，避免两个替代效果反复改写同一次离场。
        if (allowLeaveReplacement && ShouldBanishOnLeave(e))
        {
            BanishResolved(e, bySuperEvolved: bySuperEvolved);
            return;
        }

        int owner = e.PlayerId;
        if (e.Life > 0) e.LifeBeforeDestruction = e.Life;
        var snap = e.TakeSnapshot();

        // 必须在**移到墓地之前**拍快照：EntityRef.From(e) 会当场取一份 Snapshot，
        // 而 PlaceInZone 之后 Snapshot.Zone 已经变成 Cemetery。
        // 前端靠 Snapshot.Zone == Board 判断「要不要生成阵亡替身」，
        // 晚了这一步那条判断永远为假 —— 攻击动画就对着已经被删掉的控件播。
        var boardRef = EntityRef.From(e);

        // 但 EntrySerial 必须跟着自增走：
        // 触发扫描用 (EntityId, EntrySerial) 锁定「这具尸体正是本次事件的主体」，
        // 用自增前的旧号会让谢幕曲 / 离场时能力全部匹配失败。
        // 所以快照用旧的（Zone 还停在 Board），身份用新的。
        EntityRef WithNewSerial(EntityRef r) => new EntityRef(r.EntityId, e.EntrySerial, r.Snapshot);

        Detach(e);
        e.EntrySerial++;
        PlaceInZone(e, ZoneRef.Cemetery, owner);

        Players[owner].DestroyedThisMatch.Add(snap);
        Players[owner].LeftThisMatch.Add(snap);
        Players[owner].DestroyedThisTurn.Add(snap);
        if (ActivePlayer == 1 - owner) Players[owner].DestroyedDuringOpponentTurn.Add(snap);

        var shadow = Schema.Counter("shadow");
        WriteCounter(owner, shadow, ReadCounter(owner, shadow) + 1);

        // 快照已拍（记的是死亡那一刻的护符卡种），现在才还原本体卡面。
        // 旧定义留在 LastFieldDef，稍后 FlushNextTrigger 扫描时靠它找到谢幕曲。
        RestoreOriginalDef(e);

        // ── 超进化溢出 1 点必须在谢幕曲入列**之前**落地（76-c 3.2 第 4 / 10 步）──
        //
        // 这条路径覆盖「Strike:/Clash: 能力击杀」与「交战扣血致死」两种情形：
        // 破坏一旦发生就立刻结算飞脸伤害，等 OnDestroy 送达时主战者已经掉血。
        // 早先只在 CombatResolver 里、StepUntilBlocked 返回**之后**才判断，
        // 而 StepUntilBlocked 内部就会把 OnDestroy 跑完 ——
        // 谢幕曲先奶回来，1 点斩杀永远逃掉（179 号文档 P0-4）。
        bool knockedByOverflow = SettleSuperEvolveOverflowOnDestroy(e);

        EmitEvent(new VmEvent { Kind = CoreEvent.OnLeaveField, Subject = WithNewSerial(boardRef), PlayerId = owner });
        EmitEvent(new VmEvent
        {
            Kind = CoreEvent.OnDestroy,
            Subject = WithNewSerial(boardRef),
            Object = effectSource,
            SecondaryAmount = fromFanfare ? 1 : 0,
            PlayerId = owner,
            KnockedBackBySuperEvolve = knockedByOverflow,
        });
        ReleasePilot(TakePilot(e));
    }

    /// <summary>
    /// 若被破坏的正是当前交战中的防守方，且攻击方处于超进化，
    /// 立即对敌方主战者结算溢出伤害并锁存致死 —— 必须早于 OnDestroy。
    ///
    /// 每场交战只结算一次：结算后清空 CurrentCombatDefender，
    /// 后续的 CombatResolver 判据（defender.Zone == Cemetery）自然不再重复扣。
    /// </summary>
    private bool SettleSuperEvolveOverflowOnDestroy(RuntimeEntity dead)
    {
        if (dead == null) return false;
        var attacker = CurrentCombatAttacker;
        var defender = CurrentCombatDefender;
        if (attacker == null || defender == null) return false;
        if (defender.EntityId != dead.EntityId) return false;
        // 只在「随从打随从」时飞脸；打主战者没有溢出。
        // 注意：此处 dead 已被 PlaceInZone 搬到墓地，不能再用 defender.Zone 判断 ——
        // 用卡种判断「它原本是不是随从」。
        if (dead.Def?.Kind == CardKind.Leader) return false;

        // 先清上下文，防止溢出伤害本身再次触发破坏时递归重入。
        CurrentCombatDefender = null;

        if (!attacker.IsSuperEvolved) return false;
        if (attacker.Zone != ZoneRef.Board) return false;
        int dmg = Rules.SuperEvolveOverflowDamage;
        if (dmg <= 0) return false;

        var foeLeader = Players[defender.PlayerId].Leader;
        if (foeLeader == null || foeLeader.Life <= 0) return false;
        if (Players[defender.PlayerId].LostByLifeOut) return false;

        // 必须走统一伤害管线（屏障 / 减伤 / 上限 / OnDamaged / Wrath / 累计）。
        // 早先这里裸写 Life -= dmg，等于无视主战者的屏障与减伤护盾
        // （180 号文档 A1）。
        // 管线由 CombatResolver 提供；没有挂载时（纯 BattleState 单测）
        // 才退回最朴素的扣血，保证行为不会「什么都不做」。
        if (CurrentCombat != null)
        {
            CurrentCombat.ApplyDamage(foeLeader, dmg, attacker.PlayerId, null,
                                      Ast.DamageSourceMask.Ability, attacker,
                                      knockedBackBySuperEvolve: true);
        }
        else
        {
            foeLeader.Life -= dmg;
            if (foeLeader.Life <= 0) Players[defender.PlayerId].LostByLifeOut = true;
            EmitEvent(new VmEvent
            {
                Kind = CoreEvent.OnDamaged,
                Subject = EntityRef.From(foeLeader),
                Amount = dmg,
                PlayerId = defender.PlayerId,
                VisualAbilityDamage = true,
                KnockedBackBySuperEvolve = true,
            });
        }
        // Presentation receipt for this specific destroyed defender. The
        // native damage pipeline and its order above are unchanged.
        return true;
    }

    /// <summary>
    /// 该实体是否声明了「离场时改为放逐」（"When this card leaves the field, banish it."）。
    ///
    /// 判据是卡面能力本身，不是卡名：任何写成这句话的卡都适用，
    /// Ghost 只是其中一张（它同时还有回合末自我放逐）。
    /// 被沉默的实体没有能力，所以不享受这条替换。
    /// </summary>
    /// <summary>
    /// 激奏 / 结晶打出的卡离开战场时还原本体卡面。
    ///
    /// 三条离场路径（能力破坏 / SBA 死亡 / 回手回牌库）都必须调它 ——
    /// 只在 MoveEntity 里还原的话，被破坏的结晶护符会带着护符卡面进墓地：
    /// 抽回手牌显示成护符、亡者召还把它当护符数、按卡号检索也认不出。
    ///
    /// 还原前把旧定义记进 LastFieldDef：谢幕曲挂在结晶护符上，
    /// 而事件是**先入队、稍后才扫**的 —— 现在就把 Def 换掉，
    /// 等 FlushNextTrigger 去读时已经读不到了。
    /// </summary>
    private static void RestoreOriginalDef(RuntimeEntity e)
    {
        if (e == null) return;
        if (e.OriginalDef == null)
        {
            // 192 号文档 1-B：普通形态离场必须清掉上一次生命周期残留的 LastFieldDef。
            // 否则一张结晶死过一次、又被能力直接拉回战场当随从再死时，
            // RestoreOriginalDef 因 OriginalDef==null 直接 return，
            // 于是它作为**随从**死掉却仍用上辈子的结晶谢幕曲。
            e.LastFieldDef = null;
            return;
        }
        e.LastFieldDef = e.Def;
        e.Def = e.OriginalDef;
        e.OriginalDef = null;
    }

    private static bool ShouldBanishOnLeave(RuntimeEntity e)
        => !e.IsSilenced && e.Def?.Abilities?.Any(IsLegacyBanishOnLeave) == true;

    // 旧卡以单条自体离场监听声明离场替代。运行时由移区入口统一处理。
    internal static bool IsLegacyBanishOnLeave(AbilityDef ability)
        => ability?.Trigger is { Event: CoreEvent.OnLeaveField, ActiveZone: ActiveZoneScope.Board,
            DuringTurn: TurnOwnerScope.Any, SecondaryEvent: null, MaxTriggersPerTurn: 0 } trigger
            && (trigger.SubjectFilter == null || trigger.SubjectFilter is { SourceKind: TargetSourceKind.Slot, Slot: TargetSpec.SlotSelf })
            && ability.Condition is null or ConstBoolExpr { Value: true }
            && (ability.Costs == null || ability.Costs.Count == 0)
            && ability.Body is { Count: 1 }
            && ability.Body[0] is MoveZoneNode { ToZone: ZoneRef.Banished, If: null or ConstBoolExpr { Value: true },
                Target: { SourceKind: TargetSourceKind.Slot, Slot: TargetSpec.SlotSelf or TargetSpec.SlotTrigger } };

    /// <summary>
    /// 放逐前检查移区替代。真正放逐时由 MoveEntity 发离场事件，再发 OnBanish。
    /// </summary>
    public void BanishEntity(RuntimeEntity e)
    {
        if (e == null || e.Zone == ZoneRef.Banished) return;

        // 「不受能力影响」：能力消失无效。
        if (IsImmuneToEffectFrom(e)) return;
        BanishResolved(e);
    }

    private void BanishResolved(RuntimeEntity e, bool allowDestroyReplacement = true, bool bySuperEvolved = false)
    {
        if (allowDestroyReplacement && e.Zone == ZoneRef.Board && !e.IsSilenced
            && HasEffectiveKeyword(e, Schema.Keyword("destroy_instead_of_banish")))
        {
            DestroyByEffect(e, byRule: false, bySuperEvolved: bySuperEvolved, allowLeaveReplacement: false);
            return;
        }
        // OnLeaveField 由 MoveEntity 统一发一次（它只在「离开战场」时发）。
        // 这里手发会与之叠加成两次，而 OnBanish 反倒一次都没有。
        var origin = e.Zone;
        MoveEntity(e, ZoneRef.Banished, e.PlayerId);
        if (e.Zone == ZoneRef.Banished)
            EmitEvent(new VmEvent { Kind = CoreEvent.OnBanish, Subject = EntityRef.From(e), SecondaryAmount = (int)origin });
    }

    internal bool MountPilot(RuntimeEntity vehicle, RuntimeEntity pilot, bool preserveState)
    {
        if (vehicle?.Zone != ZoneRef.Board || pilot?.Zone != ZoneRef.Board || vehicle == pilot
            || vehicle.PlayerId != pilot.PlayerId || pilot.Def?.Kind != CardKind.Follower
            || vehicle.Def?.Kind != CardKind.Follower || vehicle.IsSilenced || vehicle.IsManeuvering || pilot.IsManeuvering
            || !HasEffectiveKeyword(vehicle, Schema.Keyword("maneuver")) || IsImmuneToEffectFrom(pilot, EntityRef.From(vehicle))) return false;

        Detach(pilot);
        pilot.EntrySerial++;
        pilot.Zone = ZoneRef.None;
        _all.Remove(pilot);
        _maneuvers.Add(vehicle.EntityId, (pilot, preserveState));
        vehicle.IsManeuvering = true;
        EmitEvent(new VmEvent { Kind = CoreEvent.OnManeuver, PlayerId = vehicle.PlayerId,
            Subject = EntityRef.From(vehicle), Object = EntityRef.From(pilot) });
        return true;
    }

    private (RuntimeEntity Pilot, bool PreserveState) TakePilot(RuntimeEntity vehicle)
    {
        if (!_maneuvers.Remove(vehicle.EntityId, out var pending)) return default;
        vehicle.IsManeuvering = false;
        return pending;
    }

    private void ReleasePilot((RuntimeEntity Pilot, bool PreserveState) pending)
    {
        var pilot = pending.Pilot;
        if (pilot == null) return;
        int owner = pilot.PlayerId;
        var board = Players[owner].Board;
        if (board.Count >= Rules.MaxBoardSize)
        {
            RemovePilot(pilot);
            return;
        }

        if (!pending.PreserveState)
        {
            int cardId = pilot.Def.CardId;
            RemovePilot(pilot);
            pilot = CreateEntity(cardId, ZoneRef.None, owner);
        }
        else _all.Add(pilot);
        pilot.EntrySerial++;
        pilot.Zone = ZoneRef.Board;
        pilot.EnteredTurn = EnteredTurnFor(owner);
        pilot.BoardEntryOrder = _nextBoardEntryOrder++;
        board.Add(pilot);
        EmitEvent(new VmEvent { Kind = CoreEvent.OnDismount, PlayerId = owner, Subject = EntityRef.From(pilot) });
    }

    internal void CancelManeuver(RuntimeEntity vehicle)
    {
        var pending = TakePilot(vehicle);
        if (pending.Pilot != null) RemovePilot(pending.Pilot);
    }

    private void RemovePilot(RuntimeEntity pilot)
    {
        ClearGrantedAbilities(pilot);
        ClearFuseMaterials(pilot);
        _all.Remove(pilot);
    }

    internal RuntimeEntity MergeBoard(RuntimeEntity source, RuntimeEntity partner, int resultCardId,
        MergeRemoval removal, EntityRef? effectSource = null)
    {
        if (source?.Zone != ZoneRef.Board || partner?.Zone != ZoneRef.Board || source.EntityId == partner.EntityId
            || source.PlayerId != partner.PlayerId || IsImmuneToEffectFrom(partner, effectSource ?? EntityRef.From(source)))
            return null;
        if (CardDefOf(resultCardId)?.Kind is not (CardKind.Follower or CardKind.Amulet)) return null;
        int playerId = source.PlayerId;
        var board = Players[playerId].Board;
        if (!board.Contains(source) || !board.Contains(partner) || board.Count - 2 >= Rules.MaxBoardSize) return null;

        var sourcePilot = TakePilot(source);
        var partnerPilot = TakePilot(partner);
        if (removal == MergeRemoval.Banish)
        {
            BanishResolved(source);
            BanishResolved(partner);
        }
        else
        {
            RemoveBoardMaterial(source);
            RemoveBoardMaterial(partner);
        }
        var result = SpawnCard(resultCardId, ZoneRef.Board, playerId);
        if (result?.Zone == ZoneRef.Board)
            EmitEvent(new VmEvent { Kind = CoreEvent.OnBoardMerge, PlayerId = playerId, Subject = EntityRef.From(result) });
        ReleasePilot(sourcePilot);
        ReleasePilot(partnerPilot);
        return result?.Zone == ZoneRef.Board ? result : null;
    }

    private void RemoveBoardMaterial(RuntimeEntity entity)
    {
        Detach(entity);
        entity.EntrySerial++;
        entity.Zone = ZoneRef.None;
        _all.Remove(entity);
        RestoreOriginalDef(entity);
        ClearFuseMaterials(entity);
        ClearGrantedAbilities(entity);
    }

    internal bool CanBury(int playerId, int count)
        => count > 0 && Players[playerId].Board.Count <= Rules.MaxBoardSize - count;

    internal bool BuryFollowers(int playerId, IReadOnlyList<RuntimeEntity> followers)
    {
        var hand = Players[playerId].Hand;
        if (!CanBury(playerId, followers.Count) || followers.Distinct().Count() != followers.Count
            || followers.Any(f => f?.Def?.Kind != CardKind.Follower || !hand.Contains(f))) return false;

        foreach (var follower in followers)
        {
            follower.Keywords.Clear();
            follower.KeywordValues.Clear();
            follower.IsSilenced = true;
            ClearGrantedAbilities(follower);
            MoveEntity(follower, ZoneRef.Board, playerId);
        }
        var matchCount = Schema.Counter("burial_rite");
        var turnCount = Schema.Counter("burial_rite_this_turn");
        foreach (var follower in followers)
        {
            DestroyByState(follower);
            WriteCounter(playerId, matchCount, ReadCounter(playerId, matchCount) + 1);
            WriteCounter(playerId, turnCount, ReadCounter(playerId, turnCount) + 1);
            EmitEvent(new VmEvent { Kind = CoreEvent.OnBurialRite, PlayerId = playerId, Subject = EntityRef.From(follower), Amount = 1 });
        }
        return true;
    }

    public void RemoveEntity(RuntimeEntity e) => _all.Remove(e);

    /// <summary>
    /// 按当前各区域的内容重建 _all 活体索引。
    ///
    /// 客机 ApplyRemoteSnapshot 用 MaterializeEntity 直接 new RuntimeEntity
    /// 铺进 Board / Hand / CrestArea，从不经过 CreateEntity —— 于是 _all 里
    /// 没有任何实体，GetLive() 恒返回 null。
    /// 后果：客机端所有指向性法术都被判成「场上无合法目标」（Unplayable），
    /// 既不亮绿圈也打不出去（179 号文档 D1）。
    /// 快照还原完成后必须调一次。
    /// </summary>
    public void RebuildLiveIndexFromZones()
    {
        _all.Clear();
        for (int pid = 0; pid < 2; pid++)
        {
            var p = Players[pid];
            if (p == null) continue;
            if (p.Leader != null) _all.Add(p.Leader);
            _all.AddRange(p.Board);
            _all.AddRange(p.Hand);
            _all.AddRange(p.CrestArea);
            _all.AddRange(p.Cemetery);
            _all.AddRange(p.Banished);
        }
    }

    /// <summary>
    /// 吟唱归 0 的纹章到期：移出纹章区，并让它的「谢幕曲」照常触发。
    ///
    /// 不能复用 DestroyEntity —— 它第一行就是 `if (e.Zone != Board) return;`，
    /// 纹章在 CrestArea，会被静默跳过（实测：纹章永远卡在纹章区，
    /// Octrice 的 Last Words 一次都不触发）。
    /// 也不能把它塞进墓地：纹章到期限不属于「被破坏」，不该污染墓地与 shadow。
    ///
    /// 做法：先移出纹章区（落点 Banished，与「失去纹章」语义一致），
    /// 再发 OnLeaveField / OnDestroy 让谢幕曲有机会响应；
    /// 实体本身留在放逐区可查，GetLive 仍能取到。
    /// </summary>
    public void ExpireCrest(RuntimeEntity e)
    {
        if (e == null || e.Zone != ZoneRef.CrestArea) return;

        // 信仰绝不到期移除：它是整局永驻资源，即使值被消耗到 0 也要留在纹章区。
        if (e.IsFaith || e.Def?.Kind == CardKind.Faith) return;

        // 到期 ≠ 被放逐。放进 Banished 会触发全场「每当有卡被放逐」
        // 并把 BanishedCount 永久抬高（76-c 1.2 的计数是可被卡面读取的事实）。
        // 正确做法是让它**离场但不落在任何区域**：Detach 摘出容器，
        // Zone 置 None（仍可被 GetLive 按 EntityId 找回，谢幕曲读得到）。
        Detach(e);
        e.EntrySerial++;
        e.Zone = ZoneRef.None;

        EmitEvent(new VmEvent { Kind = CoreEvent.OnLeaveField, Subject = EntityRef.From(e) });
        EmitEvent(new VmEvent { Kind = CoreEvent.OnDestroy, Subject = EntityRef.From(e) });
    }

    // ---------- 状态结算 SBA ----------

    /// <summary>
    /// 把 Life &lt;= 0 的场上实体破坏掉。
    /// 必须在每条原子指令后调用，否则死亡随从会留在场上继续挨刀。
    /// </summary>
    /// <summary>
    /// 状态基础行为：生命值 ≤ 0 的场上实体破坏。
    ///
    /// 注意与能力破坏的区别：
    /// 这里是「已经死了」的收尾，不是「能否破坏」的判定。
    /// 超进化免破坏只拦能力破坏，拦不住生命归零——
    /// 否则 Give -0/-3 这类属性修正把超进化随从打到 0 血也死不了。
    /// </summary>
    public int ProcessStateBasedActions() => ProcessStateBasedActions(false);

    public int ProcessStateBasedActions(bool bySuperEvolved)
    {
        int n = 0;
        foreach (var p in Players)
        {
            foreach (var e in p.Board.ToList())
            {
                // 常驻光环攻防：每步重算（条件 / 回合 / 目标范围都会变）。
                var (aAtk, aLife) = AuraStatBonus(e);
                if (aAtk != e.AppliedAuraAtk || aLife != e.AppliedAuraLife)
                {
                    int oldLife = e.Life;
                    e.Attack = Math.Max(0, e.Attack - e.AppliedAuraAtk + aAtk);
                    e.Life = Math.Max(0, e.Life - e.AppliedAuraLife + aLife);
                    e.MaxLife = Math.Max(0, e.MaxLife - e.AppliedAuraLife + aLife);
                    if (oldLife > 0 && e.Life <= 0) e.LifeBeforeDestruction = oldLife;
                    e.AppliedAuraAtk = aAtk;
                    e.AppliedAuraLife = aLife;
                }

                // 「生命归零即破坏」只对**随从**成立。
                //
                // 护符没有生命值这个概念：它的 Life 恒为 0（BaseLife 没写就是 0），
                // 而这条判定原来对场上所有实体一视同仁 —— 于是任何护符一拍下来
                // 就被判成「已经死了」，第一个 SBA 就把它送进墓地。
                // 实测：Fanfare 打出普通护符后 ProcessStateBasedActions 立即
                // 把它变成 zone=Cemetery，全卡池的护符等于都不存在。
                //
                // 护符的死亡条件只有两条，都不在这里：
                //   · Countdown 归 0 —— TurnRunner.StepBoardCountdown
                //   · 土之印 / Clue 层数归 0 —— WriteCounter(byRule: true)
                // 卡面效果明确破坏走 DestroyEntity，受护符保护规则约束。
                //
                // 超进化随从的 Life<=0 仍然要在这里破坏：本方法不是「能否破坏」的
                // 判定，而是「已经死了」的收尾，所以它不经过 DestroyEntity 的
                // 超进化免破坏 / 护符保护拦截（见 DestroyByState）。
                if (e.Def?.Kind != Ast.CardKind.Follower) continue;
                if (e.Life > 0) continue;
                DestroyByState(e, bySuperEvolved);
                n++;
            }
        }
        return n;
    }

    /// <summary>生命归零的破坏：不受超进化免破坏保护。</summary>
    private void DestroyByState(RuntimeEntity e, bool bySuperEvolved = false)
    {
        if (e == null || e.Zone != ZoneRef.Board) return;

        // 「离场时改为放逐」在**生命归 0 这条路径**上同样生效。
        // 之前这条替代只写在 DestroyEntity（能力破坏）里，于是 Ghost 战死时
        // 照样进墓地、shadow +1、还进了 DestroyedThisMatch —— 与它自己的卡面相反。
        if (ShouldBanishOnLeave(e) && !IsImmuneToEffectFrom(e))
        {
            BanishResolved(e, allowDestroyReplacement: false);
            return;
        }

        int owner = e.PlayerId;
        if (e.Life > 0) e.LifeBeforeDestruction = e.Life;
        var snap = e.TakeSnapshot();

        // 必须**在移到墓地之前**拍 EntityRef：
        // EntityRef.From(e) 会当场取一份 Snapshot，而 PlaceInZone 之后
        // Snapshot.Zone 已经变成 Cemetery。前端靠 Snapshot.Zone == Board
        // 判断「要不要生成阵亡替身」，晚了这一步那条判断永远为假 ——
        // 于是攻击动画对着一个已经被删掉的控件播，看起来就是「没动画」。
        var boardRef = EntityRef.From(e);

        Detach(e);
        e.EntrySerial++;
        PlaceInZone(e, ZoneRef.Cemetery, owner);

        Players[owner].DestroyedThisMatch.Add(snap);
        Players[owner].LeftThisMatch.Add(snap);
        Players[owner].DestroyedThisTurn.Add(snap);
        if (ActivePlayer == 1 - owner) Players[owner].DestroyedDuringOpponentTurn.Add(snap);

        var shadow = Schema.Counter("shadow");
        WriteCounter(owner, shadow, ReadCounter(owner, shadow) + 1);

        // 与 DestroyEntity 同一条规矩：快照已拍（记的是护符卡种），才开始还原。
        RestoreOriginalDef(e);

        // 生命归零这条路径同样要在谢幕曲入列**之前**结算超进化溢出
        // （76-c 3.2 第 10 步）。实测：防守方 5 血被 -10 打到 -5，
        // 若不在这里结算，谢幕曲先把它自己主战者奶回来，1 点斩杀就逃走了。
        bool knockedByOverflow = SettleSuperEvolveOverflowOnDestroy(e);

        // 与 DestroyEntity 完全同构：快照取旧的（Zone 停在 Board），
        // 身份取自增后的 serial —— 触发扫描靠 (EntityId, EntrySerial) 锁身份，
        // 用旧号会让这条路径下的谢幕曲全部匹配失败。
        EntityRef WithNewSerial(EntityRef r) => new EntityRef(r.EntityId, e.EntrySerial, r.Snapshot);

        EmitEvent(new VmEvent
        {
            Kind = CoreEvent.OnLeaveField,
            Subject = WithNewSerial(boardRef),
            PlayerId = owner,
        });
        EmitEvent(new VmEvent
        {
            Kind = CoreEvent.OnDestroy,
            Subject = WithNewSerial(boardRef),
            PlayerId = owner,
            // Only the selected defender whose real overflow was settled is
            // a knockback presentation, never every casualty of the SBA wave.
            KnockedBackBySuperEvolve = knockedByOverflow,
        });
        ReleasePilot(TakePilot(e));
    }

    // ---------- 生成 / 变形 / 授予 ----------

    public RuntimeEntity SpawnCard(int cardId, ZoneRef toZone, int toPlayerId)
        => SpawnCard(cardId, toZone, toPlayerId, null);

    internal RuntimeEntity SpawnCard(int cardId, ZoneRef toZone, int toPlayerId,
        ICollection<RuntimeEntity> extraCards, bool allowDuplicate = true)
    {
        // 效果召唤应当命中真实卡定义。命中不了就会造出 Def == null 的空壳，
        // 后续一切按 Kind / Name / Abilities 的判定全部静默失效 ——
        // 场上凭空多出一张「看不见、动不了、也不报错」的卡。
        //
        // 这里不抛异常（底层构造与测试布置会合法地造裸实体），
        // 而是把失败记录成可观测的计数：回归门禁断言它必须为 0。
        // 先走一次 CardDefOf：它会从全量宇宙总表回退并顺手登记进 _cardPool。
        // 不这么做的话，混沌发现选中「未启用卡包」的卡时会直接造出空壳 ——
        // 明明总表里有完整定义，只是还没登记进本局。
        if (CardDefOf(cardId) == null) UnresolvedSpawnCount++;

        bool trackDeck = toZone == ZoneRef.Deck;
        if (trackDeck) BeginDeckBatch(toPlayerId);
        try
        {
            var e = CreateEntity(cardId, toZone, toPlayerId);
            // 凭空生成进手牌的卡（召唤 / 复制 / 发现 / 加入手牌）也要发 OnAddToHand：
            // 否则「每当卡牌加入你的手牌时」这类监听对衍生卡 100% 失明（174 号文档 三.7）。
            if (toZone == ZoneRef.Hand)
                NotifyHandAddition(e, toPlayerId, extraCards, allowDuplicate
                    ? () => SpawnCard(cardId, ZoneRef.Hand, toPlayerId, null, false) : null);
            if (toZone == ZoneRef.Deck && e != null && e.Zone == ZoneRef.Deck && TurnNumber > 0)
                NotifyAddedToDeck(e, toPlayerId);
            // 召唤进场的随从同样要发「进入战场时」并加连携。
            // 早期只在 TurnRunner.PlayCard 里手写发事件，于是 Summon / Reanimate /
            // Invoke / 复制这几条路径造出来的实体对「进入战场时」完全失明。
            NotifySummoned(e);
            return e;
        }
        finally
        {
            if (trackDeck) EndDeckBatch(toPlayerId);
        }
    }

    private void NotifyHandAddition(RuntimeEntity entity, int playerId, ICollection<RuntimeEntity> extraCards,
        Func<RuntimeEntity> createExtra)
    {
        if (entity == null) return;
        if (entity.Zone == ZoneRef.Hand)
            EmitEvent(new VmEvent { Kind = CoreEvent.OnAddToHand, Subject = EntityRef.From(entity),
                PlayerId = playerId, Amount = Players[playerId].Hand.Count });
        if (createExtra == null || entity.Def == null || !ShouldDuplicateHandAddition(entity.Def.CardId, playerId)) return;
        var extra = createExtra();
        if (extra?.Zone == ZoneRef.Hand) extraCards?.Add(extra);
    }

    private bool ShouldDuplicateHandAddition(int cardId, int playerId)
    {
        var eval = new VmEval(this);
        bool Matches(RuntimeEntity host, AbilityDef ability)
        {
            if (host.IsSilenced || ability?.Trigger?.Event != CoreEvent.PassiveAura || ability.Body == null) return false;
            if (ability.Trigger.DuringTurn == TurnOwnerScope.Self && ActivePlayer != host.PlayerId) return false;
            if (ability.Trigger.DuringTurn == TurnOwnerScope.Opponent && ActivePlayer == host.PlayerId) return false;
            var scope = new VmScope { Owner = ZoneScope.Self, Controller = host.PlayerId, Source = EntityRef.From(host) };
            return eval.EvalBool(ability.Condition, scope)
                && ExpandAuraNodes(ability.Body, eval, scope).OfType<DuplicateHandAdditionsNode>()
                    .Any(node => node.CardId == cardId && scope.ResolvePlayer(node.Owner) == playerId);
        }

        foreach (var player in Players)
        foreach (var host in player.Board.Concat(player.CrestArea))
            if (host.Def?.Abilities?.Any(ability => Matches(host, ability)) == true) return true;
        return ActiveGrants().Any(g => g.e != null && g.e.Zone is ZoneRef.Board or ZoneRef.CrestArea && Matches(g.e, g.ab));
    }

    /// <summary>
    /// 通知「一个实体刚刚进入战场」：连携 +1（仅随从），再发 OnEnterField / OnSummon。
    /// 幂等：e 不在战场时直接返回，所以可以在多条进场路径上重复调用。
    /// </summary>
    public void NotifySummoned(RuntimeEntity e) => NotifySummoned(e, played: false);

    private void NotifySummoned(RuntimeEntity e, bool played)
    {
        if (e == null || e.Zone != ZoneRef.Board) return;
        if (e.Def?.Kind == Ast.CardKind.Follower)
        {
            // 打出路径（PlayCard）要延迟到入场曲结算完才计数：
            // 见 NotifySummonedDeferredRally。其余进场路径当场 +1。
            if (!_deferRallyFor.Contains(e.EntityId))
            {
                var rallyKey = Schema.Counter("rally");
                WriteCounter(e.PlayerId, rallyKey, ReadCounter(e.PlayerId, rallyKey) + 1);
            }
        }
        EmitEvent(new VmEvent { Kind = CoreEvent.OnEnterField, Subject = EntityRef.From(e) });
        EmitEvent(new VmEvent { Kind = CoreEvent.OnSummon, Subject = EntityRef.From(e), SecondaryAmount = played ? 0 : 1 });
    }

    /// <summary>本回合被「打出」的随从 —— 它们的协作计数推迟到入场曲之后。</summary>
    private readonly HashSet<int> _deferRallyFor = new();

    /// <summary>标记这张卡走的是「打出」路径，协作计数要延迟。</summary>
    public void DeferRallyFor(RuntimeEntity e)
    {
        if (e != null) _deferRallyFor.Add(e.EntityId);
    }

    /// <summary>
    /// 结算被延迟的协作计数：把 rally +1 并入后续的 OnEnterField 广播里。
    ///
    /// 这是给 TurnRunner.PlayCard 用的 —— 入场曲（OnPlay，优先级 10）结算完毕、
    /// 旁观者的「进入战场时」（OnEnterField，优先级 20）广播之前，
    /// 必须让 rally 已经 +1，否则旁观者看到的是少一个的旧值（174 号文档 一.3）。
    /// </summary>
    /// <summary>按实体编号结算延迟计数（实体已离场时的兜底）。</summary>
    public void FlushDeferredRallyById(int entityId)
    {
        if (!_deferRallyFor.Remove(entityId)) return;
        var e = _all.FirstOrDefault(x => x.EntityId == entityId);
        // 只要它是随从就算「进入过战场」—— 入场曲把自己破坏 / 弹回手牌的随从
        // 同样要让 rally +1，不能因为结算完已不在战场上就跳过（175 号第二部分 4-3）。
        if (e == null || e.Def?.Kind != Ast.CardKind.Follower) return;
        var rallyKey = Schema.Counter("rally");
        WriteCounter(e.PlayerId, rallyKey, ReadCounter(e.PlayerId, rallyKey) + 1);
    }

    public void FlushDeferredRally(RuntimeEntity e)
    {
        if (e == null) return;
        _deferRallyFor.Remove(e.EntityId);
        // 同上：不检查 Zone，入场曲自毁/自回手的随从照样计数。
        if (e.Def?.Kind != Ast.CardKind.Follower) return;
        var rallyKey = Schema.Counter("rally");
        WriteCounter(e.PlayerId, rallyKey, ReadCounter(e.PlayerId, rallyKey) + 1);
    }

    public void ReplaceDeck(int playerId, string deckName, IReadOnlyList<int> cardIds)
    {
        var p = Players[playerId];
        BeginDeckBatch(playerId);
        try
        {
            // 旧牌库直接离场：既不进 Banished 也不进 Cemetery，
            // 否则 BanishedCount / CemeteryCount 会被一次性打爆。
            p.Deck.Clear();
            p.ReplacedDeckName = string.IsNullOrWhiteSpace(deckName) ? "replaced" : deckName;
            p.ReplacedDeckMinEntityId = _nextEntityId;
            p.ReplacedDeckEpoch++;
            EmitEvent(new VmEvent { Kind = CoreEvent.OnDeckReplaced, PlayerId = playerId,
                CounterName = p.ReplacedDeckName, Amount = cardIds?.Count ?? 0 });
            p.ReplacedDeckBaseCardIds.Clear();
            if (cardIds != null)
                p.ReplacedDeckBaseCardIds.AddRange(cardIds.OrderBy(x => x));
            foreach (var id in cardIds ?? Array.Empty<int>()) CreateEntity(id, ZoneRef.Deck, playerId);
            // A named deck defines membership, not draw order. Shuffle the completed
            // replacement once, inside the batch. This is not a second card effect:
            // preserve OnDeckReplaced, without emitting an extra OnDeckShuffled.
            if (!string.IsNullOrWhiteSpace(deckName))
            {
                ShuffleZoneInPlace(p.Deck, Rng);
                ApplyOfflineDeckChance(p.Deck);
            }
        }
        finally
        {
            EndDeckBatch(playerId);
        }
    }

    /// <summary>IVmWorld 接口实现：默认完整复制。</summary>
    RuntimeEntity IVmWorld.SpawnCopy(EntityRef source, ZoneRef toZone, int toPlayerId,
                                     bool exact, bool addDepartedTrait)
        => SpawnCopy(source, toZone, toPlayerId, exact, addDepartedTrait);

    /// <summary>
    /// 复制一个实体。
    ///
    /// 官方术语表把「复制」拆成两种，语义不是程度差别而是完全不同：
    ///   exact = true  （an exact copy of X）
    ///       继承源目标**当前**的攻击力 / 当前生命 / 生命上限 / 当前费用 /
    ///       已获得的关键词与授予能力 / 已进化与超进化状态。
    ///   exact = false （a copy of X）
    ///       只是把那张卡的**印刷白板**再拿出来一份。
    ///
    /// 两者都**不继承**「本回合已攻击 / 已启动」：复制体是一次全新入场，
    /// EnteredTurn 由 PlaceInZone 盖成当前回合，召唤失调照常生效。
    /// </summary>

    /// <summary>
    /// 给实体贴上「亡者（Departed）」兵种。
    ///
    /// 被亡者召还的随从**同时拥有原兵种与亡者**（多兵种），不是替换。
    /// 贴完后必须回头修正 <c>EnteredThisMatch</c> 里已拍下的那份快照 ——
    /// PlaceInZone 在 CreateEntity 时就拍了快照，那时还没贴亡者，
    /// 任何「本局进入战场的亡者随从数」统计都会漏数。
    /// </summary>
    public void TagDeparted(RuntimeEntity e)
    {
        if (e == null) return;
        var departed = Schema.Trait("亡者");
        if (!e.Traits.Contains(departed)) e.Traits.Add(departed);

        // 同步历史快照：EnteredThisMatch 的快照在 CreateEntity 内部就拍下了，
        // 那时还没贴亡者。不修这份快照，任何「本局进入战场的亡者随从数」都会漏数。
        var p = e.PlayerId >= 0 && e.PlayerId < Players.Length ? Players[e.PlayerId] : null;
        if (p?.EnteredThisMatch == null) return;

        for (int i = p.EnteredThisMatch.Count - 1; i >= 0; i--)
        {
            var snap = p.EnteredThisMatch[i];
            if (snap.EntityId != e.EntityId) continue;
            if (snap.Traits.Contains(departed)) return;

            // EntitySnapshot 是带 init 属性的 class（不是 record），不能 with，
            // 用 TakeSnapshot 重拍一份即可 —— 此刻实体已带亡者兵种。
            p.EnteredThisMatch[i] = e.TakeSnapshot();
            return;
        }
    }

    public RuntimeEntity SpawnCopy(EntityRef source, ZoneRef toZone, int toPlayerId,
                                   bool exact = true, bool addDepartedTrait = false)
        => SpawnCopy(source, toZone, toPlayerId, exact, addDepartedTrait, null);

    internal RuntimeEntity SpawnCopy(EntityRef source, ZoneRef toZone, int toPlayerId,
        bool exact, bool addDepartedTrait, ICollection<RuntimeEntity> extraCards, bool allowDuplicate = true)
    {
        var s = source.Snapshot;
        if (s == null) return null;

        // 白板复制：只用卡号生成，CreateEntity 按卡面印刷值装配。
        if (!exact)
        {
            bool trackPlainDeck = toZone == ZoneRef.Deck;
            if (trackPlainDeck) BeginDeckBatch(toPlayerId);
            try
            {
                var plain = CreateEntity(s.CardId, toZone, toPlayerId);
                if (plain != null && addDepartedTrait) TagDeparted(plain);
                if (toZone == ZoneRef.Hand)
                    NotifyHandAddition(plain, toPlayerId, extraCards, allowDuplicate
                        ? () => SpawnCopy(source, toZone, toPlayerId, exact, addDepartedTrait, null, false) : null);
                if (toZone == ZoneRef.Deck && plain != null && plain.Zone == ZoneRef.Deck && TurnNumber > 0)
                    NotifyAddedToDeck(plain, toPlayerId);
                if (plain != null) NotifySummoned(plain);
                return plain;
            }
            finally
            {
                if (trackPlainDeck) EndDeckBatch(toPlayerId);
            }
        }

        bool trackExactDeck = toZone == ZoneRef.Deck;
        if (trackExactDeck) BeginDeckBatch(toPlayerId);
        try
        {
            var e = CreateEntity(s.CardId, toZone, toPlayerId);
            if (e == null) return null;

            // 状态必须**逐字段覆盖**，不能借 CreateEntity 的 atk/life/cost 形参：
            // 那里 0 表示「用印刷值」，一个 0 攻随从会被复制成它的印刷攻击力。
            e.Attack = s.Attack;
            e.Life = s.Life;
            // 上限单独搬 —— 之前只搬了 Life，CreateEntity 把 MaxLife 写成 Life，
            // 于是 7/6（上限 9）的复制体上限也变成 6，治疗量被永久吃掉。
            e.MaxLife = s.MaxLife;
            e.Cost = s.Cost;
            e.IsEvolved = s.IsEvolved;
            e.IsSuperEvolved = s.IsSuperEvolved;
            e.ClanOverride = s.ClanOverride;
            e.LastWordsRemoved = s.LastWordsRemoved;
            e.LostAbilities.UnionWith(s.LostAbilities);
            e.IsSilenced = s.IsSilenced;
            e.HasAbilityBuff = s.IsBuffed;

            // 关键词与特性：CreateEntity 装的是**卡面印的**，exact 要的是**现在有的**。
            e.Keywords.Clear();
            foreach (var k in s.Keywords) e.Keywords.Add(k);
            e.Traits.Clear();
            foreach (var t in s.Traits) e.Traits.Add(t);

            // 带参关键词的数值：max_attacks_per_turn 的次数、damage_cap 的上限
            // 全在这张表里，只拷 Keywords 等于「有这个关键词但值是 0」。
            if (s.KeywordValues != null)
            {
                e.KeywordValues.Clear();
                foreach (var kv in s.KeywordValues) e.KeywordValues[kv.Key] = kv.Value;
            }

            // 单卡计数器（吟唱 / 魔力增幅 / 自定义）
            if (s.Counters != null)
            {
                e.Counters.Clear();
                foreach (var kv in s.Counters) e.Counters[kv.Key] = kv.Value;
            }

            // 限时修正：exact copy 要的是此刻的实际状态
            if (s.TempModifiers != null)
            {
                e.TempModifiers.Clear();
                foreach (var tm in s.TempModifiers) e.TempModifiers.Add(tm);
            }

            // 能力影响历史：复制体继承它，溯源面板才能说清「这个复制品被谁改过」。
            if (s.EffectHistory != null)
            {
                e.EffectHistory.Clear();
                foreach (var eh in s.EffectHistory) e.EffectHistory.Add(eh);
            }

            // 授予能力不写在 CardDef 里（GrantAbility 单独记账），必须按实体逐条搬。
            //
            // 这里必须用 CloneIsolatingMutableState()，不能用 NewGrantedInstance()：
            //   · NewGrantedInstance() 会清空 GrantOrigin 并给出全新身份，那是「首次授予」的语义；
            //   · exact 复制是对同一份已授予能力的再实体化，换掉身份会让
            //     CardVm._triggerCounts（按 AbilityDef 引用记账，承载 grant_ability max=1 额度）
            //     与 LostAbilities（按身份记账）查不到这条能力，
            //     导致复制体的每回合限次额度被重置、已失去的能力被复活。
            //   · CloneIsolatingMutableState() 保留身份、只克隆 DamageChargesRemaining
            //     这类可变运行时字段，正是为「同一能力在别处再实体化」设计的；
            //     BattleState.Clone.cs 的 CloneGrantedAbility 用的就是它。
            foreach (var (ge, gab, gdur, gcaster) in _granted.ToList())
                if (ge != null && ge.EntityId == s.EntityId) _granted.Add((e, gab.CloneIsolatingMutableState(), gdur, gcaster));

            // 「本回合已攻击 / 已启动」显式清掉：新实体即使默认值正确，
            // 也不该依赖默认值来表达一条规则。
            e.AttackedThisTurn = false;
            e.AttacksThisTurn = 0;
            e.EngagedThisTurn = false;

            // 亡者召还：贴上「亡者」兵种，保留原兵种，构成多兵种。
            // PlaceInZone 在 CreateEntity 内部就拍了 EnteredThisMatch 快照，
            // 那时还没有亡者，由 TagDeparted 内部回头补正那一份。
            if (addDepartedTrait) TagDeparted(e);

            if (toZone == ZoneRef.Hand)
                NotifyHandAddition(e, toPlayerId, extraCards, allowDuplicate
                    ? () => SpawnCopy(source, toZone, toPlayerId, exact, addDepartedTrait, null, false) : null);
            if (toZone == ZoneRef.Deck && e.Zone == ZoneRef.Deck && TurnNumber > 0)
                NotifyAddedToDeck(e, toPlayerId);

            // 仅当目标区域是战场时才触发进入战场通知，防止手牌复制误触入场（178 号文档 9.3）
            if (toZone == ZoneRef.Board)
                NotifySummoned(e);

            return e;
        }
        finally
        {
            if (trackExactDeck) EndDeckBatch(toPlayerId);
        }
    }

    /// <summary>
    /// 变身：把实体换成另一张卡。
    ///
    /// 官方术语表有独立的「变身」条目，语义是**变成另一张卡**，
    /// 而不只是换个名字 —— 旧卡的关键词、计数器、进化状态、
    /// 临时修正都必须清掉，否则新卡会带着旧卡的全部状态。
    ///
    /// 变形不算破坏：不触发 OnDestroy，不加 shadow。
    /// </summary>
    public void TransformEntity(RuntimeEntity e, int intoCardId)
    {
        if (e == null) return;

        // 「不受能力影响」：变身无效。
        if (IsImmuneToEffectFrom(e)) return;
        var d = CardDefOf(intoCardId);
        if (d == null) return;

        ApplyCardDefinition(e, d);

        // 变身不触发进出场，只发布变身事件。
        EmitEvent(new VmEvent { Kind = CoreEvent.OnTransform, Subject = EntityRef.From(e) });
    }

    internal void ApplyCardDefinition(RuntimeEntity e, CardDef d)
    {
        CancelManeuver(e);

        e.Def = d;
        e.Attack = d.BaseAttack;
        e.Life = d.BaseLife;
        e.MaxLife = d.BaseLife;
        e.Cost = d.BaseCost;

        // 旧卡的状态一律不继承
        e.Keywords.Clear();
        e.KeywordValues.Clear();
        e.Counters.Clear();
        e.TempModifiers.Clear();
        // 变身成另一张卡后，旧卡的影响历史不该继续挂在它身上。
        e.EffectHistory.Clear();
        e.LastCreatedRefs.Clear();
        e.IsEvolved = false;
        e.IsSuperEvolved = false;
        e.IsSilenced = false;
        e.AttacksThisTurn = 0;
        e.AttackedThisTurn = false;
        e.CurrentAttackHitLeader = false;
        // 光环加成已随面板一起重算，记录必须清零，否则下一轮 SBA
        // 会按旧值倒扣，变身后的随从面板被多减一次（175 号第二部分 3-2）。
        e.AppliedAuraAtk = 0;
        e.AppliedAuraLife = 0;
        e.LifeBeforeDestruction = 0;
        e.HasAbilityBuff = false;

        // 变身清空一切已获得的授予能力与「谢幕曲已移除」标记（76-c 第 5 章）。
        // 只清 Keywords 不清 _granted，会让授予的 Ward 在变身之后依然生效。
        ClearGrantedAbilities(e);
        e.LastWordsRemoved = false;
        e.LostAbilities.Clear();

        // 融合记录归零：变身后这是**一张新卡**，
        // 旧卡吃过的材料种类不该算到新卡头上（否则 fuse_kinds 会虚高）。
        e.FusedKinds.Clear();
        e.FusedThisTurn = false;

        // 清空旧状态之后必须**重新装配新卡的常驻属性**。
        // 不调这一步，任何卡变身成带 Rush / Storm / Ward / Countdown 的卡之后
        // 都是一张纯白板（实测 Gear of Ambition → Striker Artifact 丢了 Rush）。
        MountInnateProperties(e);

    }

    public void GrantAbility(RuntimeEntity e, AbilityDef ability,
                             DurationKind duration = DurationKind.Permanent)
        => GrantAbility(e, ability, duration, -1);

    /// <summary>带施法者的授予：UntilEndOfOpponentTurn 的「对手」要相对施法者算。</summary>
    public void GrantAbility(RuntimeEntity e, AbilityDef ability,
                             DurationKind duration, int casterPid)
    {
        if (e == null || ability == null) return;
        var instance = ability.NewGrantedInstance();
        if (duration is DurationKind.UntilEndOfNextOwnTurn or DurationKind.NextOwnTurnOnly)
            instance.ExpiresAtOwnTurn = NextOwnTurn(casterPid is 0 or 1 ? casterPid : e.PlayerId);
        _granted.Add((e, instance, duration, casterPid));
    }

    /// <summary>IVmWorld 的两参版本：永久。</summary>
    void IVmWorld.GrantAbility(RuntimeEntity e, AbilityDef ability)
        => GrantAbility(e, ability, DurationKind.Permanent);

    /// <summary>
    /// 清掉挂在某个实体身上的全部授予能力。
    ///
    /// 变身 / 回手 / 沉默都必须调它 —— 76-c 第 5 章：「回手与变身清空
    /// 一切已获得的能力」。只清 Keywords 不清 _granted，
    /// 会让「在本回合获得 Ward」这类授予在变身之后依然生效。
    /// </summary>
    public void ClearGrantedAbilities(RuntimeEntity e)
    {
        if (e == null) return;
        _granted.RemoveAll(x => x.e != null && x.e.EntityId == e.EntityId);
    }

    internal void RemoveLastWords(RuntimeEntity entity)
    {
        entity.LastWordsRemoved = true;
        _granted.RemoveAll(g => g.e == entity && g.ab?.Trigger?.Event == CoreEvent.OnDestroy);
    }

    public IReadOnlyList<(RuntimeEntity e, AbilityDef ab)> GrantedAbilities
        => _granted.Count == 0 ? Array.Empty<(RuntimeEntity, AbilityDef)>() : ActiveGrants().Select(x => (x.e, x.ab)).ToList();

    internal bool HasGrantKey(RuntimeEntity entity, string key)
        => _granted.Any(g => g.e == entity && string.Equals(g.ab?.GrantKey, key, StringComparison.OrdinalIgnoreCase)
            && !entity.IsAbilityLost(g.ab));

    private bool InGrantWindow(RuntimeEntity entity, AbilityDef ability, DurationKind duration, int casterPid)
    {
        if (duration != DurationKind.NextOwnTurnOnly) return true;
        int player = casterPid is 0 or 1 ? casterPid : entity.PlayerId;
        return ActivePlayer == player && Players[player].OwnTurnsStarted == ability.ExpiresAtOwnTurn;
    }

    private IEnumerable<(RuntimeEntity e, AbilityDef ab, DurationKind dur, int casterPid)> ActiveGrants()
        => _granted.Where(g => InGrantWindow(g.e, g.ab, g.dur, g.casterPid));

    /// <summary>
    /// 消耗掉「授予型」的一次性关键词（屏障用）。
    ///
    /// 环或 GrantAbilityNode 授予的 barrier 不在 target.Keywords 里，
    /// 早先只写 Keywords.Remove，于是被授予的屏障永远删不掉 —— 无限屏障。
    /// 这里从 _granted 里摘掉授予该关键词的能力，并同步清掉 Keywords 上的副本。
    /// 返回是否真的消耗到了东西。
    /// </summary>
    public bool ConsumeGrantedKeyword(RuntimeEntity target, SymbolId<KeywordTag> keyword)
    {
        if (target == null || !keyword.IsValid) return false;
        bool removed = false;
        for (int i = _granted.Count - 1; i >= 0; i--)
        {
            var (ge, gab, duration, caster) = _granted[i];
            if (!InGrantWindow(ge, gab, duration, caster)) continue;
            if (ge == null || ge.EntityId != target.EntityId) continue;
            if (gab?.Body == null) continue;
            bool grantsIt = false;
            foreach (var n in gab.Body)
                if (n is Ast.ModifyKeywordNode mk
                    && mk.Op == Ast.KeywordOp.Grant
                    && mk.Keyword.Equals(keyword))
                { grantsIt = true; break; }
            if (!grantsIt) continue;
            _granted.RemoveAt(i);
            removed = true;
        }
        if (removed) target.Keywords.Remove(keyword);
        return removed;
    }

    /// <summary>
    /// 移除「限时授予」的关键词（TempModifiers.IsKeywordGrant）。
    /// 屏障可能是「本回合获得」这类限时授予，同样要能消耗掉。
    /// 返回是否真的移除了一条。
    /// </summary>
    public bool RemoveTemporaryKeywordGrants(RuntimeEntity target, SymbolId<KeywordTag> keyword)
    {
        if (target?.TempModifiers == null || !keyword.IsValid) return false;
        int before = target.TempModifiers.Count;
        target.TempModifiers.RemoveAll(
            m => m.IsKeywordGrant && m.Keyword.Equals(keyword));
        return target.TempModifiers.Count != before;
    }

    public void GrantCounterAbility(int playerId, SymbolId<CounterTag> counter, AbilityDef ability)
        => _grantedCounters.Add((playerId, counter, ability?.NewGrantedInstance()));

    internal void GrantPoolCounterRule(int playerId, SymbolId<CounterTag> counter, AbilityDef ability)
    {
        var rule = ability.NewGrantedInstance();
        var trigger = rule.Trigger;
        rule.IsImmediatePoolCounterRule = trigger is { ActiveZone: ActiveZoneScope.Board }
            && trigger.Event is not (CoreEvent.PassiveAura or CoreEvent.OnCounterChange)
            && trigger.SecondaryEvent is not CoreEvent.OnCounterChange
            && rule.Costs is not { Count: > 0 } && rule.Body is { Count: > 0 }
            && rule.Body.All(node => node is ModifyCounterNode { Target: null, Op: CounterOp.Add or CounterOp.Set or CounterOp.Fill } m
                && !GameSchema.BuiltinCounterDefs.Any(d => string.Equals(d.name, m.Counter.Name, StringComparison.OrdinalIgnoreCase))
                && PoolCounterDefs?.Any(d => d != null && !d.IsBuiltin && string.Equals(d.Name, m.Counter.Name, StringComparison.OrdinalIgnoreCase)) == true);
        _grantedCounters.Add((playerId, counter, rule));
    }

    public IReadOnlyList<(int playerId, SymbolId<CounterTag> ctr, AbilityDef ab)> GrantedCounterAbilities => _grantedCounters;

    /// <summary>
    /// 机制宏展开。返回空表示未实现 —— VM 会因此报错，
    /// 而不是让效果凭空消失。
    /// </summary>
    /// <summary>
    /// 展开机制宏。
    ///
    /// 当前全仓唯一的宏是 <c>instead_marker</c>，它是**编译期的结构性标记**：
    /// 由 InsteadWeaver 在编译末尾识别并合并进替代句，**不进运行时**。
    /// 所以「展开为空」在这里是正确结果，不是缺陷 —— 真有标记漏到运行时，
    /// 让 CardVm 抛 VmFault 比静默返回空更安全（已由 DoMacro 保证）。
    /// 将来要加「宏」这类可复用效果块时，在这里按 macro.Name 分发即可。
    /// </summary>
    public IReadOnlyList<EffectNode> ExpandMacro(SymbolId<MacroTag> macro, IReadOnlyList<int> args, VmScope scope)
        => Array.Empty<EffectNode>();

    // ---------- 抽牌 ----------

    /// <summary>
    /// 抽牌。
    ///
    /// 官方规则：牌组为 0 张时抽牌即失败 ——
    /// 但若自己牌组底部已有「胜利的卡牌」，则改为胜利。
    /// 之前这里只是 continue，抽空牌组不会有任何后果。
    /// </summary>
    public void DrawCards(int playerId, int count)
    {
        var p = Players[playerId];
        BeginDeckBatch(playerId);
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (p.Deck.Count == 0)
                {
                    if (p.HasVictoryCard)
                        p.WonByVictoryCard = true;
                    else
                        p.LostByDeckOut = true;
                    EmitEvent(new VmEvent { Kind = CoreEvent.OnDeckOut });
                    return;
                }

                // 爆牌判定必须在移动之前取：手牌已满 9 张时，
                // MoveEntity 会把这张牌按容量铁律直接送进墓地 + shadow+1。
                bool handFull = p.Hand.Count >= Rules.MaxHandSize;
                var card = p.Deck[0];
                // 烧牌事件必须在移动之前发：MoveEntity 之后这张牌的 Zone 已经变墓地，
                // 日志里就分不清「被烧掉的」和「正常进墓地的」了。
                if (handFull)
                    EmitEvent(new VmEvent
                    {
                        Kind = CoreEvent.OnCardBurned,
                        Subject = EntityRef.From(card),
                        PlayerId = playerId,
                    });
                MoveEntity(card, ZoneRef.Hand, playerId);

                // 官方规则：爆掉的那张**不是抽到的牌** —— 它没进手牌，
                // 所以不发 OnDraw（也不发 OnDiscard / 谢幕曲，那两条由 PlaceInZone 的
                // 手牌溢出分支天然保证：它只 MoveEntity，不产生任何事件）。
                // 之前这里无条件发 OnDraw，「每当抽牌时」会被一张爆掉的牌骗到。
                if (handFull) continue;

                // PlayerId 必须带上：它**不参与触发判定**（OnDraw 的触发判据是
                // 「抽到的这张牌就是本卡」，见 CardVm 的 SubjectFilter == null 分支），
                // 但前端要靠它区分这是我方还是敌方抽牌。
                // 早先不带 PlayerId，UI 只能按「永远是我方」播动画 ——
                // 对手每抽一张，玩家都会看到自己右下角飞出去一张牌。
                EmitEvent(new VmEvent
                {
                    Kind = CoreEvent.OnDraw,
                    Subject = EntityRef.From(card),
                    PlayerId = playerId,
                });
            }
        }
        finally
        {
            EndDeckBatch(playerId);
        }
    }

    /// <summary>
    /// 撤销到期的临时修正。
    ///
    /// 官方术语表: until the end of the turn = 本回合结束撤销;
    /// until the end of your opponents turn = 到对手回合结束才撤销。
    ///
    /// 之前 Duration 只写进 AST, 运行时从不处理, 所有限时效果都永久生效。
    /// </summary>
    public int ExpireTemporaryModifiers(int endingPlayer) => ExpireTemporaryModifiers(endingPlayer, atTurnStart: false);

    internal int ExpireTemporaryModifiers(int playerId, bool atTurnStart)
    {
        int n = 0;
        foreach (var pending in _maneuvers.Values)
            if (pending.PreserveState) n += ExpireOn(pending.Pilot, playerId, atTurnStart);
        foreach (var p in Players)
        {
            // 主战者是独立字段，不在那 4 个列表里 —— 漏掉它会让贴在
            // 主战者身上的所有限时效果（如 damage_cap）永久生效（174 号文档 BUG3）。
            if (p.Leader != null) n += ExpireOn(p.Leader, playerId, atTurnStart);
            foreach (var list in new[] { p.Board, p.Hand, p.CrestArea, p.ExArea })
            {
                foreach (var e in list) n += ExpireOn(e, playerId, atTurnStart);
            }
            // 撤销限时属性可能把主战者扣到 0 以下 —— 当场锁存致死（174 号文档 BUG5 第 3 条）。
            if (p.Leader != null && p.Leader.Life <= 0) p.LostByLifeOut = true;
        }

        // 到期的「授予能力」也要撤：_granted 是独立账本，
        // ExpireOn 只管 TempModifiers，不处理它的话限时授予永不失效。
        n += _granted.RemoveAll(g =>
        {
            if (g.e == null) return true;
            int gRef = g.casterPid >= 0 ? g.casterPid : g.e.PlayerId;
            return IsDurationDue(g.dur, gRef, playerId, atTurnStart, g.ab?.ExpiresAtOwnTurn ?? 0);
        });

        return n;
    }

    internal int NextOwnTurn(int playerId) => Players[playerId].OwnTurnsStarted + 1;

    private bool IsDurationDue(DurationKind duration, int caster, int playerId, bool atTurnStart, int expiresAtOwnTurn)
        => atTurnStart
            ? duration == DurationKind.UntilStartOfOwnTurn && caster == playerId
            : duration == DurationKind.ThisTurn || (duration == DurationKind.UntilEndOfOpponentTurn && caster != playerId)
                || ((duration is DurationKind.UntilEndOfNextOwnTurn or DurationKind.NextOwnTurnOnly) && caster == playerId
                    && expiresAtOwnTurn > 0 && Players[playerId].OwnTurnsStarted >= expiresAtOwnTurn);

    private int ExpireOn(RuntimeEntity e, int playerId, bool atTurnStart)
    {
        int n = 0;
        for (int i = e.TempModifiers.Count - 1; i >= 0; i--)
        {
            var m = e.TempModifiers[i];
            // 「对手回合结束」是相对**施法者**而言的。贴在敌方随从身上的 debuff
            // 若按目标自己的 PlayerId 判，会在我方回合结束时被立刻消掉（174 号文档 BUG3）。
            int refOwner = m.CasterPlayerId >= 0 ? m.CasterPlayerId : e.PlayerId;
            if (!IsDurationDue(m.Duration, refOwner, playerId, atTurnStart, m.ExpiresAtOwnTurn)) continue;

            if (m.IsKeywordGrant)
            {
                // 只撤销「这次限时授予」的那一份。
                // 若同一词条还有别的限时授予在生效，或它本来就是卡面常驻词条
                // （InnateKeywords），一律保留 —— 否则「本回合获得守护」到期时
                // 会把随从自带的【守护】一起删掉（179 号文档 P1-6）。
                bool stillGranted = false;
                for (int j = 0; j < e.TempModifiers.Count; j++)
                {
                    if (j == i) continue;
                    var o = e.TempModifiers[j];
                    if (o.IsKeywordGrant && o.Keyword.Equals(m.Keyword)) { stillGranted = true; break; }
                }
                bool innate = !e.IsSilenced
                              && e.Def?.InnateKeywords != null
                              && e.Def.InnateKeywords.Contains(m.Keyword);
                if (!stillGranted && !innate)
                {
                    e.Keywords.Remove(m.Keyword);
                    e.KeywordValues.Remove(m.Keyword);
                }
            }
            else if (m.IsCostMod)
            {
                // 限时改费必须按增量撤销。
                // 之前 Duration 只写进 AST、运行时从不处理，
                // 于是「本回合费用 -1」会永久减费 —— 而卡面中文完全正常。
                e.Cost = Math.Max(0, e.Cost - m.Cost);
            }
            else if (!m.IsCounterMod)
            {
                if (m.IsStatSet)
                {
                    e.RestoreTemporaryStatSet(m, Rules);
                }
                else
                {
                    e.Attack -= m.Attack;
                    e.Life -= m.Life;
                    // 上限必须同步还原，**正负都要**：DoModifyStats 改临时
                    // +2/+2 时 MaxLife 也 +2，改临时 -0/-2 时 MaxLife 也 -2。
                    // 早先只写 m.Life > 0，负生命修正到期只把 Life 加回来、
                    // MaxLife 不加回，留下 Life > MaxLife 的畸形状态
                    // （179 号文档 P1-6）。
                    if (m.Life != 0) e.MaxLife = Math.Max(e.Life, e.MaxLife - m.Life);
                }

                // 撤销修正后，主战者的致死状态由 ExpireTemporaryModifiers 统一锁存。
            }

            e.TempModifiers.RemoveAt(i);
            n++;
        }
        return n;
    }

    /// <summary>把牌组底部的卡变成「胜利的卡牌」（官方「胜利的卡牌」机制）。</summary>
    public void SetVictoryCard(int playerId)
    {
        if (playerId is < 0 or > 1) return;
        Players[playerId].HasVictoryCard = true;
    }
}
