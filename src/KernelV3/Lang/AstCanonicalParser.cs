using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;

namespace ShadowverseFan.KernelV3.Lang;

// ============================================================================
// Python 风格游戏术语 AST 逆向解析器（204 号文档第二至四节）
//
// 与 AstCanonicalPrinter 严格配对：打印器打出的每一行，这里都必须能读回来。
// 三大铁律（文档第三节思路 4）：
//   1. 绝不裸调 SymbolId<T>.FromName —— 一律经 GameSchema 分配真实正整数 Id；
//   2. summon "Fairy" 若未写 id=，自动用 Lexicon 反查真实卡号；
//   3. 未注册的新词条自动注册进 Schema。
// ============================================================================

public sealed class AstCanonicalParser
{
    private readonly GameSchema _schema;
    private readonly Lexicon _lex;
    private List<PyToken> _tokens = new();
    private int _pos;

    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    private readonly Dictionary<string, int> _unboundCounterReads = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _scriptCounterWrites = new(StringComparer.OrdinalIgnoreCase);

    private void ResetCounterDiagnostics()
    {
        Warnings.Clear();
        _unboundCounterReads.Clear();
        _scriptCounterWrites.Clear();
    }

    private SymbolId<CounterTag> CounterSymbol(string name, bool write = false)
    {
        if (string.IsNullOrWhiteSpace(name)) { Error("缺少计数器名称"); return SymbolId<CounterTag>.Invalid; }
        if (write) _scriptCounterWrites.Add(name);
        else if (!_schema.CounterLimits.ContainsKey(name)) _unboundCounterReads.TryAdd(name, Current.Line);
        return _schema.Counter(name);
    }

    private void CheckCounterReads()
    {
        foreach (var (name, line) in _unboundCounterReads)
            if (!_scriptCounterWrites.Contains(name))
                Warnings.Add($"第 {line} 行：计数器 {name} 未在卡池声明，脚本内也没有写入。");
    }
    public List<string> Debug { get; } = new();

    public AstCanonicalParser(GameSchema schema, Lexicon lex = null)
    {
        _schema = schema ?? GameSchema.CreateDefault();
        _lex = lex;
    }
    // ---------------------------------------------------------------- 入口

    /// <summary>解析一段能力块。</summary>
    /// <summary>当前是否在 where 子句内部（决定省略括号时的默认主语）。</summary>
    private int _whereDepth;
    private bool _inTriggerSubject;

    /// <summary>
    /// 省略括号时的默认主语：where 内 -> $item（被筛的那张），where 外 -> $self（本卡）。
    /// 打印器 OfSuffix 按同一规则隐藏括号，两边必须一致 —— 否则顶层
    /// if is Evolved 读回来会从 $self 变成 $item，运行时恒为 false。
    /// </summary>
    private TargetSpec DefaultSubject => _whereDepth > 0 ? TargetSpec.Item : TargetSpec.Self;


    public List<AbilityDef> ParseAbilities(string dslText)
    {
        _tokens = PyAstLexer.Tokenize(dslText);
        _pos = 0;
        Errors.Clear();
        ResetCounterDiagnostics();
        _budget = Math.Max(10000, _tokens.Count * 50);

        var list = new List<AbilityDef>();
        SkipNewlines();
        while (!IsAtEnd && Current.Kind != PyTokKind.Dedent && Current.Kind != PyTokKind.Eof)
        {
            int guard = _pos;

            // 效果块允许只写动作、不写触发头（DIY 编辑器的 ③ 端就是这种形态）。
            // 判据：当前标识符不是触发头 —— 那就把后续语句整包成一条
            // PassiveAura 能力，而不是报「未知的触发头」。
            // @if 开头的行同样是「裸动作」形态（节点级前置条件），
            // 只判 Ident 会让它以 @ 掉进 ParseAbility，报「未知的触发头」。
            // countdown(N) 单行声明：还原成 PassiveAura + Countdown 代价的能力。
            if (Current.Kind == PyTokKind.Ident && Current.Text == "countdown" && PeekText(1) == "(")
            {
                Advance(); Advance();
                var cdAmt = ParseNumExpr();
                Expect(PyTokKind.RParen, "countdown( 缺少右括号");
                SkipNewlines();
                list.Add(new AbilityDef
                {
                    Trigger = new TriggerSpec { Event = CoreEvent.PassiveAura },
                    Condition = BoolExpr.True,
                    Costs = new List<CostSpec> { new CostSpec { Kind = CostKind.Countdown, Amount = cdAmt, Label = "countdown" } },
                    Body = new List<EffectNode>(),
                });
                continue;
            }

            bool isBareAction = Current.Kind == PyTokKind.At
                             || (Current.Kind == PyTokKind.Ident && !IsTriggerHeaderWord(Current.Text));
            if (isBareAction)
            {
                var body = new List<EffectNode>();
                while (!IsAtEnd && Current.Kind != PyTokKind.Dedent && Current.Kind != PyTokKind.Eof)
                {
                    int innerGuard = _pos;
                    var node = ParseStatement();
                    if (node != null) body.Add(node);
                    SkipNewlines();
                    if (_pos == innerGuard) { Error("效果块语句无进展，强制跳过"); _pos++; }
                }
                if (body.Count > 0)
                {
                    list.Add(new AbilityDef
                    {
                        Trigger = new TriggerSpec { Event = CoreEvent.OnPlay, IsFanfare = true },
                        Condition = BoolExpr.True,
                        Body = body,
                    });
                }
                if (_pos == guard) { Error("解析无进展，强制跳过"); _pos++; }
                continue;
            }

            var ab = ParseAbility();
            if (ab != null) list.Add(ab);
            SkipNewlines();
            if (_pos == guard) { Error("解析无进展，强制跳过"); _pos++; }
        }
        CheckCounterReads();
        return list;
    }

    /// <summary>
    /// 解析「本体能力 + crest / faith / accelerate / crystallize 子卡段」。
    ///
    /// 供 DIY ③ AST 端使用：此前只调 ParseAbilities，遇到 crest / faith 关键字
    /// 直接抛未捕获的 SubDefException 当场崩掉，而且编译完也不回填 CrestDef，
    /// 于是 DIY 两端都无法定义纹章 / 信仰（174 号文档 五.3.1）。
    /// </summary>
    public (List<AbilityDef> Abilities, Ast.CardDef Crest, Ast.CardDef Faith,
            IReadOnlyList<Ast.CardDef> Accelerates, Ast.CardDef Cryst) ParseAbilitiesWithSubDefs(string dslText)
    {
        _tokens = PyAstLexer.Tokenize(dslText);
        _pos = 0;
        Errors.Clear();
        ResetCounterDiagnostics();
        _budget = Math.Max(10000, _tokens.Count * 50);

        var list = new List<AbilityDef>();
        Ast.CardDef crestDef = null, faithDef = null, crystDef = null;
        var accelerates = new List<Ast.CardDef>();
        SkipNewlines();
        while (!IsAtEnd && Current.Kind != PyTokKind.Dedent && Current.Kind != PyTokKind.Eof)
        {
            int guard = _pos;
            try
            {
                if (Current.Kind == PyTokKind.Ident
                    && Current.Text is "crest" or "faith" or "accelerate" or "crystallize")
                    throw new SubDefException();
                var ab = ParseAbility();
                if (ab != null) list.Add(ab);
            }
            catch (SubDefException)
            {
                ParseSubDef(ref crestDef, ref faithDef, accelerates, ref crystDef);
            }
            SkipNewlines();
            if (_pos == guard) { Error("解析无进展，强制跳过"); _pos++; }
        }

        BindSubDefToSpawns(list, crestDef, true);
        CheckCounterReads();
        return (list, crestDef, faithDef, accelerates.AsReadOnly(), crystDef);
    }

    /// <summary>该词是不是触发头（用于区分「能力」与「裸动作效果块」）。</summary>

    /// <summary>把子卡段（crest 等）的定义回填到主卡里的 SpawnCardNode。</summary>
    private static void BindSubDefToSpawns(IEnumerable<AbilityDef> abilities, Ast.CardDef subDef, bool isCrest)
    {
        if (abilities == null || subDef == null) return;
        void Walk(IEnumerable<EffectNode> nodes)
        {
            if (nodes == null) return;
            foreach (var n in nodes)
            {
                if (n == null) continue;
                if (n is SpawnCardNode sp && sp.IsCrest == isCrest && sp.CrestDef == null)
                    sp.CrestDef = subDef;
                else if (n is ConditionalNode c) { Walk(c.Then); Walk(c.Else); }
                else if (n is LoopNode l) Walk(l.Body);
                else if (n is BranchModeNode b && b.Options != null)
                    foreach (var o in b.Options) Walk(o);
            }
        }
        foreach (var a in abilities) Walk(a?.Body);
    }
    private static bool IsTriggerHeaderWord(string w) => w is
        "fanfare" or "on_play" or "last_words" or "on_destroy" or "evolve" or "on_evolve"
        or "super_evolve" or "on_super_evolve" or "strike" or "clash" or "engage" or "aura"
        or "turn_start" or "turn_end" or "on_enter" or "on_leave" or "on_summon" or "on_draw"
        or "on_discard" or "on_damaged" or "on_healed" or "on_banish" or "on_fuse"
        or "on_select_mode" or "on_earth_rite" or "on_burial_rite" or "on_necromancy" or "on_spend_pp" or "on_spend_ep" or "on_maneuver" or "on_dismount" or "on_board_merge"
        or "on_attacked" or "on_attack_destroy" or "on_attack_damage" or "on_after_attack" or "on_keyword_modified" or "on_discard_ability"
        or "on_deck_out" or "on_countdown_expire"
        or "on_counter_change" or "on_spellboost" or "on_return_to_hand" or "on_add_to_hand"
        or "on_returntohand" or "on_addtohand"
        or "on_transform" or "on_stats_modified" or "on_buff" or "on_battle_start"
        || w.StartsWith("on_", StringComparison.Ordinal);

    /// <summary>解析整张卡。</summary>
    public Ast.CardDef ParseCard(string dslText)
    {
        if (!string.IsNullOrEmpty(dslText) && dslText.IndexOf('《') >= 0)
            dslText = System.Text.RegularExpressions.Regex.Replace(dslText, @"((?:#|(?:prop:BaseCardId|base_card_id)\s*(?:==|!=|=)\s*)\d+)\s*《[^》]*》", "$1");
        _tokens = PyAstLexer.Tokenize(dslText);
        _pos = 0;
        Errors.Clear();
        ResetCounterDiagnostics();
        _budget = Math.Max(10000, _tokens.Count * 50);

        SkipNewlines();
        if (!MatchIdent("card")) { Error("期望以 card 开头"); return null; }
        int cardId = Current.Kind == PyTokKind.Number ? TakeNumber() : 0;
        string name = Current.Kind == PyTokKind.String ? TakeString() : "";

        var attrs = new Dictionary<string, string>();
        var kind = CardKind.Follower;
        if (Match(PyTokKind.LParen))
        {
            while (!IsAtEnd && Current.Kind != PyTokKind.RParen)
            {
                if (Current.Kind == PyTokKind.Ident)
                {
                    string key = TakeIdent();
                    string val = "true";
                    if (Match(PyTokKind.Assign))
                    {
                        if (Current.Kind == PyTokKind.String) val = TakeString();
                        else if (Current.Kind == PyTokKind.Number) val = TakeNumber().ToString();
                        else val = TakeIdent();
                    }
                    attrs[key] = val;
                }
                else Advance();
                Match(PyTokKind.Comma);
            }
            Expect(PyTokKind.RParen, "属性表缺少右括号");
        }
        Expect(PyTokKind.Colon, "card 头缺少冒号");

        int rarity = attrs.TryGetValue("rarity", out var rv) && int.TryParse(rv, out var rn) ? rn : 0;
        if (attrs.ContainsKey("Spell")) kind = CardKind.Spell;
        else if (attrs.ContainsKey("Amulet")) kind = CardKind.Amulet;
        else if (attrs.ContainsKey("Crest")) kind = CardKind.Crest;
        else if (attrs.ContainsKey("Faith")) kind = CardKind.Faith;

        int cost = attrs.TryGetValue("cost", out var cs) && int.TryParse(cs, out var cv) ? cv : 0;
        int atk = attrs.TryGetValue("atk", out var av) && int.TryParse(av, out var a2) ? a2 : 0;
        int life = attrs.TryGetValue("life", out var lv) && int.TryParse(lv, out var l2) ? l2 : 0;
        var evolvedStats = ReadEvolutionStats("evolved");
        var superEvolvedStats = ReadEvolutionStats("super_evolved");

        EvolutionStats? ReadEvolutionStats(string prefix)
        {
            bool hasAttack = attrs.TryGetValue(prefix + "_attack", out var attackText);
            bool hasLife = attrs.TryGetValue(prefix + "_life", out var lifeText);
            if (!hasAttack && !hasLife) return null;
            if (kind == CardKind.Follower && int.TryParse(attackText, out int attack) && attack >= 0
                && int.TryParse(lifeText, out int defense) && defense >= 1)
                return new EvolutionStats(attack, defense);
            Error(prefix + "_attack 和 " + prefix + "_life 必须一起填写，只适用于随从，攻击至少为 0 且生命至少为 1");
            return null;
        }
        var clan = attrs.TryGetValue("clan", out var cn) && !string.IsNullOrEmpty(cn)
            ? _schema.Clan(cn) : SymbolId<ClanTag>.Invalid;

        var traits = new List<SymbolId<TraitTag>>();
        var keywords = new List<SymbolId<KeywordTag>>();
        var abilities = new List<AbilityDef>();
        var playVariants = new List<PlayVariant>();
        Ast.CardDef crestDef = null, faithDef = null, crystDef = null;
        var accelerates = new List<Ast.CardDef>();
        bool fuseSet = false;
        var treatedAsIds = new List<int>();
        var deckMods = new List<DeckBuildModifier>();
        var innateCounters = new Dictionary<SymbolId<CounterTag>, int>();
        TargetSpec fuseFilter = null;

        SkipNewlines();
        if (Current.Kind == PyTokKind.Indent)
        {
            Advance();
            SkipNewlines();
            while (!IsAtEnd && Current.Kind != PyTokKind.Dedent)
            {
                if (MatchIdent("treated_as"))
                {
                    Expect(PyTokKind.Colon, "treated_as 后缺少冒号");
                    if (Match(PyTokKind.LBracket))
                    {
                        while (!IsAtEnd && Current.Kind != PyTokKind.RBracket)
                        {
                            int tid = ParseCardRef(out _);
                            if (tid > 0 && !treatedAsIds.Contains(tid)) treatedAsIds.Add(tid);
                            if (!Match(PyTokKind.Comma)) break;
                        }
                        Expect(PyTokKind.RBracket, "treated_as 列表缺少 ]");
                    }
                    else
                    {
                        int tid = ParseCardRef(out _);
                        if (tid > 0 && !treatedAsIds.Contains(tid)) treatedAsIds.Add(tid);
                    }
                    SkipNewlines();
                    continue;
                }
                if (MatchIdent("play_variant") || MatchIdent("choice"))
                {
                    Expect(PyTokKind.Colon, "抉择声明后缺少冒号");
                    int variantId = ParseCardRef(out var variantName);
                    var condition = MatchIdent("if") ? ParseBoolExpr() : null;
                    if (variantId <= 0 || variantId == cardId || playVariants.Any(v => v.CardId == variantId))
                        Error("抉择形态必须引用另一张有效卡片，且不能重复");
                    else playVariants.Add(new PlayVariant(variantId, variantName, condition));
                    SkipNewlines();
                    continue;
                }
                if (TryParsePrintedProperties(traits, keywords, innateCounters, abilities)) continue;

                if (Current.Kind == PyTokKind.Ident && Current.Text == "deck_mod")
                {
                    Advance();
                    Expect(PyTokKind.Colon, "deck_mod 后缺少冒号");
                    string kindStr = TakeIdent();
                    int v1 = TakeNumber();
                    int v2 = TakeNumber();
                    string dclan = "";
                    bool stack = false;
                    string grp = "";
                    while (!IsAtEnd && Current.Kind == PyTokKind.Ident)
                    {
                        if (Current.Text == "clan") { Advance(); Match(PyTokKind.Assign); dclan = TakeIdent(); continue; }
                        if (Current.Text == "stack") { Advance(); stack = true; continue; }
                        if (Current.Text == "group") { Advance(); Match(PyTokKind.Assign); grp = TakeIdent(); continue; }
                        break;
                    }
                    if (Enum.TryParse<DeckModKind>(kindStr, true, out var dk))
                    {
                        deckMods.Add(new DeckBuildModifier
                        {
                            Kind = dk, Value = v1, Value2 = v2,
                            TargetClan = dclan, StackPerCopy = stack, ExclusiveGroup = grp,
                        });
                    }
                    SkipNewlines();
                    continue;
                }

                if (Current.Kind == PyTokKind.Ident && Current.Text == "fuse")
                {
                    Advance();
                    Expect(PyTokKind.Colon, "fuse 后缺少冒号");
                    fuseSet = true;
                    // 只有「bare any」才表示「任意材料」；
                    // any:board... 是一个真正的目标过滤，必须交给 ParseTarget。
                    if (Current.Kind == PyTokKind.Ident && Current.Text == "any" && PeekText(1) != ":")
                    {
                        Advance();
                        fuseFilter = null;
                    }
                    else fuseFilter = ParseTarget();
                    SkipNewlines();
                    continue;
                }
                // countdown(N) 单行声明（护符的初始吟唱）。
                if (Current.Kind == PyTokKind.Ident && Current.Text == "countdown" && PeekText(1) == "(")
                {
                    Advance(); Advance();
                    var cdAmt = ParseNumExpr();
                    Expect(PyTokKind.RParen, "countdown( 缺少右括号");
                    abilities.Add(new AbilityDef
                    {
                        Trigger = new TriggerSpec { Event = CoreEvent.PassiveAura },
                        Condition = BoolExpr.True,
                        Costs = new List<CostSpec> { new CostSpec { Kind = CostKind.Countdown, Amount = cdAmt, Label = "countdown" } },
                        Body = new List<EffectNode>(),
                    });
                    SkipNewlines();
                    continue;
                }

                int guardCard = _pos;
                try
                {
                    var ab = ParseAbility();
                    if (ab != null) abilities.Add(ab);
                }
                catch (SubDefException)
                {
                    ParseSubDef(ref crestDef, ref faithDef, accelerates, ref crystDef);
                }
                SkipNewlines();
                if (_pos == guardCard) { Error("卡内能力解析无进展，强制跳过"); _pos++; }
            }
        }

        // 子卡段解析完成后回填到主卡的 gain_crest 节点。
        BindSubDefToSpawns(abilities, crestDef, true);
        CheckCounterReads();
        return new Ast.CardDef
        {
            CardId = cardId,
            Name = name,
            Kind = kind,
            BaseCost = cost,
            BaseAttack = atk,
            BaseLife = life,
            Clan = clan,
            Traits = traits,
            InnateKeywords = keywords,
            Abilities = abilities,
            HasFuse = fuseSet, FuseMaterialFilter = fuseFilter, TreatedAsCardIds = treatedAsIds, DeckModifiers = deckMods,
            EvolvedStats = evolvedStats, SuperEvolvedStats = superEvolvedStats,
            PlayVariants = playVariants,
            InnateCounters = innateCounters,
            // 子卡段（crest / faith / accel / cryst）解析出来后，
            // 必须回填到主卡里对应的 gain_crest 节点 —— 否则读回来 CrestDef 是 null，
            // 运行期只能按名字造空壳纹章（拿得到但没有能力）。
            CrestDef = crestDef, FaithDef = faithDef,
            AccelerateDefs = accelerates.AsReadOnly(), CrystallizeDef = crystDef,
            IsToken = attrs.ContainsKey("token"), Rarity = rarity,
        };
    }
    // ---------------------------------------------------------------- 能力


    /// <summary>解析子卡段：crest / faith / accelerate / crystallize。</summary>
    private void ParseSubDef(ref Ast.CardDef crest, ref Ast.CardDef faith,
                             List<Ast.CardDef> accelerates, ref Ast.CardDef cryst)
    {
        string kind = TakeIdent();
        string name = Current.Kind == PyTokKind.String ? TakeString() : "";
        // 子卡头也允许写 #卡号（与 gain_crest #卡号 同源）。
        // 卡号是唯一真相；名字只用于显示，能反查就换成中文名。
        int subCardId = 0;
        if (Current.Kind == PyTokKind.Hash)
        {
            Advance();
            subCardId = TakeNumber();
            if (_lex != null && _lex.TryGetCardName(subCardId, out var resolved)) name = resolved;
        }
        int cost = 0;
        if (Current.Kind == PyTokKind.LParen)
        {
            Advance();
            while (!IsAtEnd && Current.Kind != PyTokKind.RParen)
            {
                if (Current.Kind == PyTokKind.Ident && Current.Text == "cost")
                {
                    Advance(); Match(PyTokKind.Assign);
                    cost = TakeNumber();
                    continue;
                }
                Advance();
                Match(PyTokKind.Comma);
            }
            Expect(PyTokKind.RParen, "子卡头缺少右括号");
        }
        var playCondition = MatchIdent("if") ? ParseBoolExpr() : null;
        if (playCondition != null && kind is not ("accelerate" or "crystallize"))
            Error("仅激奏和结晶子卡可声明出牌条件");
        Expect(PyTokKind.Colon, "子卡头缺少冒号");
        SkipNewlines();

        var body = new List<AbilityDef>();
        var traits = new List<SymbolId<TraitTag>>();
        var keywords = new List<SymbolId<KeywordTag>>();
        var counters = new Dictionary<SymbolId<CounterTag>, int>();
        if (Current.Kind == PyTokKind.Indent)
        {
            Advance();
            SkipNewlines();
            while (!IsAtEnd && Current.Kind != PyTokKind.Dedent)
            {
                int g = _pos;
                if (Current.Kind == PyTokKind.Ident && Current.Text == "pass") { Advance(); SkipNewlines(); continue; }
                if (kind == "crystallize" && TryParsePrintedProperties(traits, keywords, counters, body)) continue;
                // 子卡段里的 countdown(N) 单行声明同样要还原。
                if (Current.Kind == PyTokKind.Ident && Current.Text == "countdown" && PeekText(1) == "(")
                {
                    Advance(); Advance();
                    var cdA = ParseNumExpr();
                    Expect(PyTokKind.RParen, "countdown( 缺少右括号");
                    body.Add(new AbilityDef
                    {
                        Trigger = new TriggerSpec { Event = CoreEvent.PassiveAura },
                        Condition = BoolExpr.True,
                        Costs = new List<CostSpec> { new CostSpec { Kind = CostKind.Countdown, Amount = cdA, Label = "countdown" } },
                        Body = new List<EffectNode>(),
                    });
                    SkipNewlines();
                    continue;
                }
                try
                {
                    var ab = ParseAbility();
                    if (ab != null) body.Add(ab);
                }
                catch (SubDefException) { /* 嵌套子卡，忽略 */ }
                SkipNewlines();
                if (_pos == g) { Error("子卡段无进展"); _pos++; }
            }
            if (Current.Kind == PyTokKind.Dedent) Advance();
        }

        var defKind = kind switch
        {
            "crest" => CardKind.Crest,
            "faith" => CardKind.Faith,
            "accelerate" => CardKind.Spell,
            "crystallize" => CardKind.Amulet,
            _ => CardKind.Crest,
        };
        var def = new Ast.CardDef
        {
            CardId = subCardId, Name = name, BaseCost = cost, Abilities = body, Kind = defKind,
            Traits = traits, InnateKeywords = keywords, InnateCounters = counters,
            AlternatePlayCondition = playCondition,
        };
        switch (kind)
        {
            case "crest": crest = def; break;
            case "faith": faith = def; break;
            case "accelerate":
                if (accelerates.Any(a => a.BaseCost == cost)) Error("激奏费用重复：" + cost);
                else accelerates.Add(def);
                break;
            case "crystallize": cryst = def; break;
        }
    }

    private bool TryParsePrintedProperties(List<SymbolId<TraitTag>> traits, List<SymbolId<KeywordTag>> keywords,
        Dictionary<SymbolId<CounterTag>, int> counters, List<AbilityDef> abilities)
    {
        if (MatchIdent("innate_counter"))
        {
            Expect(PyTokKind.Colon, "innate_counter 后缺少冒号");
            var counter = CounterSymbol(TakeIdent(), write: true);
            counters[counter] = TakeNumber();
            SkipNewlines();
            return true;
        }

        if (Current.Kind != PyTokKind.Ident || Current.Text is not ("traits" or "keywords")) return false;
        string head = TakeIdent();
        Expect(PyTokKind.Colon, head + " 后缺少冒号");
        if (Match(PyTokKind.LBracket))
        {
            var nameParts = new List<string>();
            NumExpr parameter = null;
            void AddEntry()
            {
                if (nameParts.Count == 0) return;
                string name = string.Join(" ", nameParts);
                if (head == "traits") traits.Add(_schema.Trait(name));
                else if (parameter == null) keywords.Add(ReadKeyword(name));
                else abilities.Add(new AbilityDef
                {
                    Trigger = new TriggerSpec { Event = CoreEvent.PassiveAura },
                    Condition = BoolExpr.True,
                    Body = new EffectNode[]
                    {
                        new ModifyKeywordNode { Target = TargetSpec.Self, Op = KeywordOp.Grant,
                            Keyword = ReadKeyword(name), Value = parameter },
                    },
                });
                nameParts.Clear();
                parameter = null;
            }

            while (!IsAtEnd && Current.Kind is not (PyTokKind.RBracket or PyTokKind.Newline or PyTokKind.Dedent))
            {
                if (Match(PyTokKind.Comma)) { AddEntry(); continue; }
                if (head == "keywords" && Match(PyTokKind.LParen))
                {
                    parameter = ParseNumExpr();
                    Expect(PyTokKind.RParen, "keyword param missing )");
                }
                else if (Current.Kind is PyTokKind.Ident or PyTokKind.Number) nameParts.Add(TakeIdent());
                else Advance();
            }
            AddEntry();
            Expect(PyTokKind.RBracket, head + " 缺少右方括号");
        }
        SkipNewlines();
        return true;
    }


    /// <summary>
    /// 若 Costs 里有条件型代价（combo / rally / necromancy / earth_rite / countdown），
    /// 而 Condition 里没有对应的比较，就把条件补回去。
    ///
    /// 这是 IsConditionRedundantWithCosts 的逆运算：打印时省略了重复条件，
    /// 解析时必须还��，否则「连击 3」这类卡的触发条件会整个消失。
    /// </summary>

    /// <summary>该比较式是否已经在条件里出现过（避免重复补回）。</summary>
    private static bool ConditionHasCompare(BoolExpr cond, string counterName, int value)
    {
        if (cond == null) return false;
        if (cond is AndExpr a)
        {
            foreach (var it in a.Items)
                if (ConditionHasCompare(it, counterName, value)) return true;
            return false;
        }
        if (cond is OrExpr o)
        {
            foreach (var it in o.Items)
                if (ConditionHasCompare(it, counterName, value)) return true;
            return false;
        }
        if (cond is CompareExpr cmp
            && cmp.Left is NumExpr { Op: NumOp.Counter } l
            && cmp.Right is NumExpr { Op: NumOp.Const } r)
        {
            return (l.Counter.Name ?? "") == counterName && r.Value == value;
        }
        return false;
    }

    private BoolExpr RestoreConditionFromCosts(BoolExpr cond, List<CostSpec> costs)
    {
        if (costs == null || costs.Count == 0) return cond;
        var extra = new List<BoolExpr>();
        foreach (var c in costs)
        {
            if (c?.Amount is not NumExpr { Op: NumOp.Const } amt) continue;
            string lbl = (c.Label ?? "").ToLowerInvariant().Replace("_", "").Replace(" ", "");
            string ctrName = lbl switch
            {
                "combo" => "combo",
                // rally 的实际计数器名是 match_play（见卡的 Condition：ctr:match_play >= N）
                "rally" => "match_play",
                "necromancy" => "shadow",
                "earthrite" => "earth_sigil",
                "countdown" => "countdown",
                _ => null,
            };
            if (ctrName == null) continue;
            // 已经存在同形比较就不再加，否则会变成 (A and A)。
            if (ConditionHasCompare(cond, ctrName, amt.Value)) continue;
            extra.Add(new CompareExpr
            {
                Left = NumExpr.Ctr(_schema.Counter(ctrName)),
                Op = CompareOp.Ge,
                Right = NumExpr.Const(amt.Value),
            });
        }
        if (extra.Count == 0) return cond;
        if (cond == null || cond is ConstBoolExpr { Value: true })
            return extra.Count == 1 ? extra[0] : new AndExpr(extra);
        var all = new List<BoolExpr> { cond };
        all.AddRange(extra);
        return new AndExpr(all);
    }

    private AbilityDef ParseAbility(bool grantedToCounter = false)
    {
        var trig = ParseTriggerHeader(out var costs, out var cond);
        Expect(PyTokKind.Colon, "能力头末尾缺少冒号");
        SkipNewlines();
        var body = ParseIndentedBlock();
        if (trig == null) return null;
        if (trig.Event == CoreEvent.PassiveAura)
        {
            ValidateAuraNodes(body, trig, grantedToCounter);
        }
        else if (body.Any(n => n is DuplicateHandAdditionsNode))
            Error("duplicate_hand_additions 必须放在常驻光环中");
        // 打印时把与代价重复的条件省略了，这里必须补回。
        var finalCond = RestoreConditionFromCosts(cond, costs);
        return new AbilityDef { Trigger = trig, Costs = costs, Condition = finalCond ?? BoolExpr.True, Body = body };
    }

    private void ValidateAuraNodes(IReadOnlyList<EffectNode> nodes, TriggerSpec trig, bool grantedToCounter)
    {
        if (nodes == null) return;
        foreach (var node in nodes)
        {
            if (node is ConditionalNode cn)
            {
                ValidateAuraNodes(cn.Then, trig, grantedToCounter);
                ValidateAuraNodes(cn.Else, trig, grantedToCounter);
                continue;
            }
            if (grantedToCounter && node is ModifyCounterNode) continue;
            if (trig.ActiveZone == ActiveZoneScope.Hand && ModifyCostNode.IsHandCostRule(node)) continue;
            if (trig.ActiveZone == ActiveZoneScope.Board && node is GrantAbilityNode
                { Duration: DurationKind.Permanent, Granted.Trigger: { Event: not CoreEvent.PassiveAura } }) continue;
            if (node is ModifyKeywordNode { Op: KeywordOp.Grant }
                or ModifyStatsNode { Op: StatModOp.Add } or DamageModifierNode { Charges: 0 } or DuplicateHandAdditionsNode
                or ModifyCounterNode { Op: CounterOp.Set, Delta.Op: NumOp.Const }) continue;
            Error("常驻光环不能执行该动作：" + node.GetType().Name);
        }
    }

    private TriggerSpec ParseTriggerHeader(out List<CostSpec> costs, out BoolExpr cond)
    {
        costs = new List<CostSpec>();
        cond = null;
        string word = TakeIdent();
        var t = new TriggerSpec();
        bool manual = false;
        bool valid = true;

        switch (word)
        {
            case "fanfare": t = new TriggerSpec { Event = CoreEvent.OnPlay, IsFanfare = true }; break;
            case "on_play": t = new TriggerSpec { Event = CoreEvent.OnPlay }; break;
            case "last_words": case "on_destroy": t = new TriggerSpec { Event = CoreEvent.OnDestroy }; break;
            case "evolve": manual = true; t = new TriggerSpec { Event = CoreEvent.OnEvolve }; break;
            case "on_evolve": t = new TriggerSpec { Event = CoreEvent.OnEvolve }; break;
            case "super_evolve": manual = true; t = new TriggerSpec { Event = CoreEvent.OnSuperEvolve }; break;
            case "on_super_evolve": t = new TriggerSpec { Event = CoreEvent.OnSuperEvolve }; break;
            case "strike": t = new TriggerSpec { Event = CoreEvent.OnAttack }; break;
            case "clash": t = new TriggerSpec { Event = CoreEvent.OnClash }; break;
            case "engage": t = new TriggerSpec { Event = CoreEvent.OnEngage }; break;
            case "aura": t = new TriggerSpec { Event = CoreEvent.PassiveAura }; break;
            case "turn_start": t = new TriggerSpec { Event = CoreEvent.TurnStart }; break;
            case "turn_end": t = new TriggerSpec { Event = CoreEvent.TurnEnd }; break;
            case "on_enter": t = new TriggerSpec { Event = CoreEvent.OnEnterField }; break;
            case "on_leave": t = new TriggerSpec { Event = CoreEvent.OnLeaveField }; break;
            case "on_summon": t = new TriggerSpec { Event = CoreEvent.OnSummon }; break;
            case "on_draw": t = new TriggerSpec { Event = CoreEvent.OnDraw }; break;
            case "on_add_to_hand": case "on_addtohand": t = new TriggerSpec { Event = CoreEvent.OnAddToHand }; break;
            case "on_return_to_hand": case "on_returntohand": t = new TriggerSpec { Event = CoreEvent.OnReturnToHand }; break;
            case "on_discard": t = new TriggerSpec { Event = CoreEvent.OnDiscard }; break;
            case "on_discard_ability": t = new TriggerSpec { Event = CoreEvent.OnDiscardAbility }; break;
            case "on_damaged": t = new TriggerSpec { Event = CoreEvent.OnDamaged }; break;
            case "on_healed": t = new TriggerSpec { Event = CoreEvent.OnHealed }; break;
            case "on_heal_group": t = new TriggerSpec { Event = CoreEvent.OnHealGroup }; break;
            case "on_banish": t = new TriggerSpec { Event = CoreEvent.OnBanish }; break;
            case "on_fuse": t = new TriggerSpec { Event = CoreEvent.OnFuse }; break;
            case "on_fused_material": t = new TriggerSpec { Event = CoreEvent.OnFusedMaterial }; break;
            case "on_select_mode": t = new TriggerSpec { Event = CoreEvent.OnSelectMode }; break;
            case "on_earth_rite": t = new TriggerSpec { Event = CoreEvent.OnEarthRite }; break;
            case "on_burial_rite": t = new TriggerSpec { Event = CoreEvent.OnBurialRite }; break;
            case "on_necromancy": t = new TriggerSpec { Event = CoreEvent.OnNecromancy }; break;
            case "on_spend_pp": t = new TriggerSpec { Event = CoreEvent.OnSpendPp }; break;
            case "on_spend_ep": t = new TriggerSpec { Event = CoreEvent.OnSpendEp }; break;
            case "on_attacked": t = new TriggerSpec { Event = CoreEvent.OnAttacked }; break;
            case "on_attack_destroy": t = new TriggerSpec { Event = CoreEvent.OnAttackDestroy }; break;
            case "on_attack_damage": t = new TriggerSpec { Event = CoreEvent.OnAttackDamage }; break;
            case "on_maneuver": t = new TriggerSpec { Event = CoreEvent.OnManeuver }; break;
            case "on_dismount": t = new TriggerSpec { Event = CoreEvent.OnDismount }; break;
            case "on_board_merge": t = new TriggerSpec { Event = CoreEvent.OnBoardMerge }; break;
            case "on_deck_out": t = new TriggerSpec { Event = CoreEvent.OnDeckOut }; break;
            case "on_countdown_expire": t = new TriggerSpec { Event = CoreEvent.OnCountdownExpire }; break;
            case "on_countdown_change": t = new TriggerSpec { Event = CoreEvent.OnCountdownChange }; break;
            case "on_add_to_deck": case "on_addtodeck": t = new TriggerSpec { Event = CoreEvent.OnAddToDeck }; break;
            case "on_reanimate": t = new TriggerSpec { Event = CoreEvent.OnReanimate }; break;
            case "on_resonance": t = new TriggerSpec { Event = CoreEvent.OnResonance }; break;
            case "on_counter_change": t = new TriggerSpec { Event = CoreEvent.OnCounterChange }; break;
            // 子卡段头：crest "Name" (...) / faith / accelerate / crystallize。
            // 它们不是能力，遇到时应把游标退回，由 ParseCard 的子卡循环处理。
            case "crest": case "faith": case "accelerate": case "crystallize":
                _pos--;
                throw new SubDefException();
            default:
                if (word.StartsWith("on", StringComparison.Ordinal) && EventOf(word) is { } parsed)
                    t = new TriggerSpec { Event = parsed };
                else { Error("未知的触发头：" + word); valid = false; }
                break;
        }

        bool secondarySet = false;
        CoreEvent secondary = CoreEvent.OnPlay;
        bool zoneSet = false; ActiveZoneScope zoneV = ActiveZoneScope.Board;
        bool turnSet = false; TurnOwnerScope turnV = TurnOwnerScope.Any;
        int maxTrig = 0;
        TargetSpec subject = null, secFilter = null;

        while (!IsAtEnd && Current.Kind == PyTokKind.Ident)
        {
            string w = Current.Text;
            // 打印器写的是 or=OnFuse，等号必须消费掉，否则游标停在 '=' 上
            // 直接撞上 Expect(Colon)（206 文档 E5）。
            if (w == "or")
            {
                Advance(); Match(PyTokKind.Assign);
                var name = TakeIdent();
                if (EventOf(name) is { } parsedOther) { secondary = parsedOther; secondarySet = true; }
                else { Error("未知的并列触发头：" + name); valid = false; }
                continue;
            }
            if (w == "zone") { Advance(); Match(PyTokKind.Assign); zoneV = ZoneOf(TakeIdent()); zoneSet = true; continue; }
            if (w == "turn") { Advance(); Match(PyTokKind.Assign); turnV = TurnOf(TakeIdent()); turnSet = true; continue; }
            if (w == "max") { Advance(); Match(PyTokKind.Assign); maxTrig = TakeNumber(); continue; }
            if (w == "on")
            {
                Advance();
                Expect(PyTokKind.LParen, "on 后缺少左括号");
                _inTriggerSubject = true;
                try { subject = ParseTarget(); }
                finally { _inTriggerSubject = false; }
                Expect(PyTokKind.RParen, "on 缺少右括号");
                continue;
            }
            if (w == "vs") { Advance(); Expect(PyTokKind.LParen, "vs 后缺少左括号"); secFilter = ParseTarget(); Expect(PyTokKind.RParen, "vs 缺少右括号"); continue; }
            break;
        }

        t = new TriggerSpec
        {
            Event = t.Event, IsFanfare = t.IsFanfare, ManualEvolveOnly = manual,
            ActiveZone = zoneSet ? zoneV : ActiveZoneScope.Board,
            DuringTurn = turnSet ? turnV : TurnOwnerScope.Any,
            MaxTriggersPerTurn = maxTrig,
            SubjectFilter = subject, SecondaryFilter = secFilter,
            SecondaryEvent = secondarySet ? secondary : null,
        };

        if (Match(PyTokKind.LBracket))
        {
            while (!IsAtEnd && Current.Kind != PyTokKind.RBracket)
            {
                if (Current.Kind == PyTokKind.Ident)
                {
                    string label = TakeIdent();
                    if (label == "dur")
                    {
                        if (Match(PyTokKind.Assign)) TakeIdent();
                        Error("能力头不能声明 dur；请在授予能力或限时动作上填写持续时间");
                        Match(PyTokKind.Comma);
                        continue;
                    }
                    var amount = (NumExpr)NumExpr.Const(1);
                    if (Match(PyTokKind.LParen)) { amount = ParseNumExpr(); Expect(PyTokKind.RParen, "代价参数缺少右括号"); }
                    costs.Add(BuildCost(label, amount));
                }
                else Advance();
                Match(PyTokKind.Comma);
            }
            Expect(PyTokKind.RBracket, "代价表缺少右方括号");
        }

        if (Current.Kind == PyTokKind.Ident && Current.Text == "if")
        {
            Advance();
            cond = ParseBoolExpr();
        }
        return valid ? t : null;
    }

    private CostSpec BuildCost(string label, NumExpr amount)
    {
        var kind = label switch
        {
            "countdown" => CostKind.Countdown,
            "earth_rite" or "destroy_ally" or "destroyally" => CostKind.DestroyAlly,
            // 打印器打的是 necromancy（全拼），"necromance" 只是历史别名。
            // 漏了全拼会让唤灵退化成 UsePp —— 既不检查也不扣墓场，卡面完全看不出。
            "necromancy" or "necromance" or "shadow" => CostKind.Necromance,
            // combo / rally 同理：条件型代价，退化成 UsePp 会白付 PP 而不判连击。
            "combo" or "turn_play_count" or "turnplaycount" => CostKind.TurnPlayCount,
            "rally" or "match_play_count" or "matchplaycount" => CostKind.MatchPlayCount,
            "ep" => CostKind.UsePp,
            "sep" => CostKind.UsePp,
            _ => CostKind.UsePp,
        };
        // 代价标签必须原样保留：打印器写的是 [combo(3)] / [enhance(8)] 这种 label，
        // 丢掉它会让 combo / rally / necromancy 全部退化成 usepp，
        // 而卡面文本一模一样，只有条件求值时才会发现读错了计数器。
        string lbl = label;
        return new CostSpec { Kind = kind, Amount = amount, Label = lbl };
    }
    // ---------------------------------------------------------------- 块

    private List<EffectNode> ParseIndentedBlock()
    {
        var nodes = new List<EffectNode>();
        if (Current.Kind != PyTokKind.Indent)
        {
            SkipNewlines();
            if (!IsAtEnd && Current.Kind != PyTokKind.Dedent && Current.Kind != PyTokKind.Eof)
            {
                var one = ParseStatement();
                if (one != null) nodes.Add(one);
            }
            return nodes;
        }
        Advance();
        SkipNewlines();
        while (!IsAtEnd && Current.Kind != PyTokKind.Dedent)
        {
            int guard = _pos;
            if (Current.Kind == PyTokKind.Ident && Current.Text == "pass") { Advance(); SkipNewlines(); continue; }
            var node = ParseStatement();
            if (node != null) nodes.Add(node);
            SkipNewlines();
            if (_pos == guard) { Error("语句无进展，强制跳过"); _pos++; }
        }
        if (Current.Kind == PyTokKind.Dedent) Advance();
        return nodes;
    }

    private EffectNode ParseStatement()
    {
        BoolExpr preIf = null;
        if (Current.Kind == PyTokKind.At)
        {
            Advance();
            if (MatchIdent("if"))
            {
                preIf = ParseBoolExpr();
                Expect(PyTokKind.Colon, "@if 后缺少冒号");
                SkipNewlines();
                var inner = ParseIndentedBlock();
                if (inner.Count == 1) return WithIf(inner[0], preIf);
                return new ConditionalNode { Condition = preIf, Then = inner };
            }
        }

        string verb = TakeIdent().ToLowerInvariant();
        switch (verb)
        {
            case "destroy": return new MoveZoneNode { Target = ParseTarget(), ToZone = ZoneRef.Cemetery, IsDestroy = true, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
            case "discard": return new MoveZoneNode { Target = ParseTarget(ZoneRef.Hand), ToZone = ZoneRef.Cemetery, IsDestroy = false, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
            case "banish": return new MoveZoneNode { Target = ParseTarget(), ToZone = ZoneRef.Banished, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
            case "bounce": return new MoveZoneNode { Target = ParseTarget(), ToZone = ZoneRef.Hand, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
            case "return_to_deck": return new MoveZoneNode { Target = ParseTarget(), ToZone = ZoneRef.Deck, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
            case "invoke_self": return new MoveZoneNode { Target = TargetSpec.Self, ToZone = ZoneRef.Board, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
            case "draw": return ParseDraw();
            case "draw_to": return ParseDrawTo();
            case "tutor": return new MoveZoneNode { Target = ParseTarget(ZoneRef.Deck), ToZone = ZoneRef.Hand, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
            case "move": return ParseRawMove();
            case "reanimate": return ParseReanimate();
            case "gain_crest": return ParseGainCrest();
            case "discover": return ParseDiscover(false);
            // chaos_discover 已废弃：运行时从 126 轮起就放弃跨卡池发现，
            // 无论 chaos 参数为何都只查当前卡池。留着这个动词会让玩家以为
            // 「从全宇宙找卡」，实际行为与 discover 完全相同 —— 静默误导。
            case "chaos_discover":
                Error("chaos_discover 已废弃，请用 discover");
                return ParseDiscover(false);
            case "pool_spawn": return ParseDiscover(false, isChoose: false);
            case "summon": return ParseNamedSpawn(ZoneRef.Board);
            case "add_to_hand": return ParseNamedSpawn(ZoneRef.Hand);
            case "spawn_exact_copy": return ParseCopySpawn(true);
            case "spawn_copy": return ParseCopySpawn(false);
            case "spawn_previous": return ParsePreviousSpawn();
            case "spawn": return ParseRawSpawn();
            case "spellboost": return ParseCounterSugar("spellboost");
            case "advance_countdown": return ParseCountdown(-1);
            case "delay_countdown": return ParseCountdown(1);
            case "counter": return ParseRawCounter();
            case "select": return ParseSelectNode();
            case "deal": return ParseDeal();
            case "restore": return ParseRestore(false);
            case "fully_restore": return ParseRestore(true);
            case "adjust_life": return ParseAdjustLife();
            case "adjust_max_life":
            {
                var tgt = ParseTarget();
                MatchIdent("by");
                var amt = ParseNumExpr();
                return new ModifyStatsNode { Target = tgt, Op = StatModOp.Add, Life = amt, MaxLifeOnly = true };
            }
            case "reset_attack": return new ResetAttackNode { Target = ParseTarget() };
            case "spend_necromancy":
                return new ModifyCounterNode { Counter = _schema.Counter("shadow"), Op = CounterOp.SpendNecromancy, Delta = ParseNumExpr() };
            case "pay_pp":
                return new ModifyCounterNode { Counter = _schema.Counter("pp"), Op = CounterOp.SpendPlayPoints, Delta = ParseNumExpr() };
            case "pay_ep":
                return new ModifyCounterNode { Counter = _schema.Counter("ep"), Op = CounterOp.SpendEvolutionPoints, Delta = ParseNumExpr() };
            case "buff": return ParseStats(StatModOp.Add);
            // debuff 与 buff 是同一个节点（Op=Add），只是人类更愿意用前者表达减益。
            case "debuff": return ParseStats(StatModOp.Add);
            case "set_stats": return ParseStats(StatModOp.Set);
            case "multiply_stats": return ParseStats(StatModOp.Multiply);
            case "swap_stats": return ParseSwapStats();
            case "grant_keyword": return ParseGrantKeyword();
            case "remove_keyword": return ParseRemoveKeyword();
            case "silence": return new ModifyKeywordNode { Target = ParseTarget(), Op = KeywordOp.SilenceAll };
            case "recover_pp": return MakeCounter("pp", 1);
            case "spend_pp": return MakeCounter("pp", -1);
            case "gain_max_pp": return MakeCounter("max_pp", 1);
            case "recover_ep": return MakeCounter("ep", 1);
            case "recover_sep": return MakeCounter("sep", 1);
            case "gain_earth_sigil": return MakeCounter("earth_sigil", 1);
            case "spend_earth_sigil": return MakeCounter("earth_sigil", -1);
            case "gain_clues": return MakeCounter("clues", 1);
            case "spend_clues": return MakeCounter("clues", -1);
            case "gain_shadows": return MakeCounter("shadow", 1);
            case "spend_shadows": return MakeCounter("shadow", -1);
            case "gain_faith": return MakeCounter("faith", 1);
            case "spend_faith": return MakeCounter("faith", -1);
            case "modify_cost": return ParseModifyCost(CostModOp.Add);
            // reduce_cost / increase_cost：人类不必再记「减费要写负号」。
            case "reduce_cost": return ParseDirectionalCost(-1);
            case "increase_cost": return ParseDirectionalCost(+1);
            case "set_cost": return ParseModifyCost(CostModOp.Set);
            case "halve_cost": return ParseModifyCost(CostModOp.Halve);
            case "grant_ability": return ParseGrantAbility();
            case "grant_counter_ability": return ParseGrantCounterAbility();
            case "pay": return ParsePayBlock();
            case "if": return ParseIfBlock();
            case "repeat": case "for_each": case "repeat_until": return ParseLoop(verb);
            case "modes": return ParseModes();
            case "evolve": return new EvolveNode { Target = ParseTarget(), IsSuperEvolve = false };
            case "super_evolve": return new EvolveNode { Target = ParseTarget(), IsSuperEvolve = true };
            case "transform": return ParseTransform();
            case "invoke_ability": return ParseInvoke();
            case "trigger_last_words": return new InvokeAbilityNode { Event = CoreEvent.OnDestroy, Target = ParseTarget() };
            case "damage_modifier": return ParseDamageModifier();
            case "reveal": return new RevealCardNode { Target = ParseTarget() };
            case "extra_turn":
            {
                var count = ParseNumExpr();
                return new GrantExtraTurnNode { Owner = ParseSingleOwner(verb), Count = count };
            }
            case "win_match": return new WinMatchNode { Owner = ParseSingleOwner(verb) };
            case "lose_this_ability": return new LoseThisAbilityNode();
            case "burial_rite": return new BurialRiteNode { Count = ParseNumExpr(), OutSlot = TryOutSlot(TargetSpec.SlotSelected) };
            case "duplicate_hand_additions":
            {
                int cardId = ParseCardRef(out var name);
                if (cardId <= 0) Error("duplicate_hand_additions 必须指定卡牌");
                return new DuplicateHandAdditionsNode { CardId = cardId, CardName = name, Owner = ParseSingleOwner(verb) };
            }
            case "copy_abilities":
            case "steal_last_words":
            {
                bool steal = verb == "steal_last_words";
                var moment = CoreEvent.OnDestroy;
                if (!steal && (!Enum.TryParse(TakeIdent(), true, out moment) || !Enum.IsDefined(moment)
                    || moment is CoreEvent.PassiveAura)) Error("copy_abilities 必须指定有效的触发事件");
                EatIdent("from");
                return new CopyTriggeredAbilitiesNode { Donor = ParseTarget(), Event = moment, Steal = steal };
            }
            case "grant_trait":
            case "replace_trait":
            case "affiliation":
                return ParseAffiliation(verb);
            case "mount_pilot":
            {
                var pilot = ParseTarget();
                return new MountPilotNode { Pilot = pilot, PreserveState = MatchIdent("preserve") };
            }
            case "merge_board":
            {
                bool selectedMaterials = MatchIdent("materials");
                var partner = ParseTarget();
                EatIdent("into");
                int cardId = ParseCardRef(out var name);
                var removal = MergeRemoval.Banish;
                if (MatchIdent("consume"))
                {
                    Expect(PyTokKind.Assign, "merge_board 缺少 consume 的等号");
                    if (!Enum.TryParse(TakeIdent(), true, out removal) || !Enum.IsDefined(removal))
                        Error("merge_board 的 consume 必须是 Banish 或 Remove");
                }
                return new MergeBoardNode { Partner = partner, UseSelectedMaterials = selectedMaterials, ResultCardId = cardId, ResultCardName = name,
                    Removal = removal, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
            }
            case "replace_deck":
            {
                string dn = Current.Kind == PyTokKind.String ? TakeString() : TakeIdent();
                var rdOwner = ZoneScope.Self;
                if (Current.Kind == PyTokKind.Ident && Current.Text == "owner")
                {
                    Advance(); Match(PyTokKind.Assign);
                    rdOwner = OwnerOf(TakeIdent());
                }
                return new ReplaceDeckNode { DeckName = dn, Owner = rdOwner };
            }
            case "mark_victory_card":
            {
                var mvOwner = ZoneScope.Self;
                if (Current.Kind == PyTokKind.Ident && Current.Text == "owner")
                {
                    Advance(); Match(PyTokKind.Assign);
                    mvOwner = OwnerOf(TakeIdent());
                }
                return new MarkVictoryCardNode { Owner = mvOwner };
            }
            case "macro":
            {
                string mn = TakeIdent();
                var args = new List<NumExpr>();
                if (Match(PyTokKind.LParen))
                {
                    while (!IsAtEnd && Current.Kind != PyTokKind.RParen) { args.Add(ParseNumExpr()); Match(PyTokKind.Comma); }
                    Expect(PyTokKind.RParen, "macro 参数缺少右括号");
                }
                return new MacroNode { Macro = _schema.Macro(mn), Args = args };
            }
            default:
                Error("未知动作：" + verb);
                return null;
        }
    }


    /// <summary>该标识符是否是一个触发头（用于块内遇到子能力时转交 ParseAbility）。</summary>
    private static bool IsTriggerHead(string w) => w is
        "fanfare" or "on_play" or "last_words" or "on_destroy" or "evolve" or "on_evolve"
        or "super_evolve" or "on_super_evolve" or "strike" or "clash" or "engage" or "aura"
        or "turn_start" or "turn_end" or "on_enter" or "on_leave" or "on_summon" or "on_draw"
        or "on_discard" or "on_damaged" or "on_healed" or "on_banish" or "on_fuse"
        or "on_select_mode" or "on_earth_rite" or "on_burial_rite" or "on_necromancy" or "on_spend_pp" or "on_spend_ep" or "on_maneuver" or "on_dismount" or "on_board_merge"
        or "on_deck_out" or "on_countdown_expire" or "on_countdown_change"
        or "on_add_to_deck" or "on_reanimate" or "on_resonance"
        or "on_attacked" or "on_attack_destroy" or "on_attack_damage" or "on_after_attack" or "on_keyword_modified" or "on_discard_ability"
        or "on_accelerate" or "on_crystallize" or "on_enhance" or "on_deck_to_hand"
        or "on_counter_change" or "on_spellboost" or "on_stats_modified" or "on_buff";

    /// <summary>
    /// 给单个节点套上 @if 条件。
    ///
    /// 用 ConditionalNode 包一层而不是逐个复制节点的 If 属性：
    ///   1. VM 里两者完全等价（节点级 If 就是包一层条件）；
    ///   2. 补齐 22 种节点的 if 分支是重复劳动，漏一种就静默失效；
    ///   3. 已经有 If 的节点再包一层也不会出错。
    /// </summary>
    /// <summary>
    /// 给节点挂 @if 条件。直接写 n.If 而不是包一层 ConditionalNode ——
    /// 后者会把节点类型从「带条件的动作」变成「条件块」，往返回来打印成
    /// if 而非 @if，AST 结构不同构。已有条件时用 And 合并。
    /// </summary>
    private static EffectNode WithIf(EffectNode n, BoolExpr cond)
    {
        if (n == null) return null;
        n.If = n.If == null || n.If is ConstBoolExpr { Value: true }
            ? cond
            : BoolExpr.And(n.If, cond);
        return n;
    }
    // ---------------------------------------------------------------- 具体语句

    private MoveZoneNode ParseDraw()
    {
        // draw 的数量可能是表达式（draw ctr:combo）而不只是数字。
        NumExpr count = NumExpr.Const(1);
        if (Current.Kind is PyTokKind.Number or PyTokKind.Minus or PyTokKind.Plus or PyTokKind.LParen
            || Current.Kind == PyTokKind.Ident)
            count = ParseNumExpr();
        var owner = ZoneScope.Self;
        if (Current.Kind == PyTokKind.LBracket)
        {
            Advance();
            if (MatchIdent("owner")) { Match(PyTokKind.Assign); owner = OwnerOf(TakeIdent()); }
            Expect(PyTokKind.RBracket, "draw 属性缺少右方括号");
        }
        return new MoveZoneNode
        {
            Target = new TargetSpec { SourceKind = TargetSourceKind.Zone, Owner = owner, Zone = ZoneRef.Deck, Mode = SelectMode.First, Count = count },
            ToZone = ZoneRef.Hand,
            OutSlot = TryOutSlot(TargetSpec.SlotCreated),
        };
    }

    private MoveZoneNode ParseDrawTo()
    {
        var targetHand = ParseNumExpr();
        var owner = ZoneScope.Self;
        if (Current.Kind == PyTokKind.LBracket)
        {
            Advance();
            if (MatchIdent("owner")) { Match(PyTokKind.Assign); owner = OwnerOf(TakeIdent()); }
            Expect(PyTokKind.RBracket, "draw_to 属性缺少右方括号");
        }
        var handCount = NumExpr.CountOf(new TargetSpec
        {
            SourceKind = TargetSourceKind.Zone,
            Owner = owner,
            Zone = ZoneRef.Hand,
            Mode = SelectMode.All,
        });
        var count = new NumExpr
        {
            Op = NumOp.Arith,
            Arith = ArithOp.Sub,
            Args = new[] { targetHand, handCount },
        };
        return new MoveZoneNode
        {
            Target = new TargetSpec { SourceKind = TargetSourceKind.Zone, Owner = owner, Zone = ZoneRef.Deck, Mode = SelectMode.First, Count = count },
            ToZone = ZoneRef.Hand,
            OutSlot = TryOutSlot(TargetSpec.SlotCreated),
        };
    }

    private MoveZoneNode ParseRawMove()
    {
        var t = ParseTarget();
        EatIdent("to");
        var zone = ZoneRefOf(TakeIdent());
        bool destroy = false;
        if (Current.Kind == PyTokKind.Ident && Current.Text == "destroy") { Advance(); destroy = true; }
        return new MoveZoneNode { Target = t, ToZone = zone, IsDestroy = destroy, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
    }

    private SpawnCardNode ParseReanimate()
    {
        Expect(PyTokKind.LParen, "reanimate 后缺少左括号");
        var cap = ParseNumExpr();
        Expect(PyTokKind.RParen, "reanimate 参数缺少右括号");
        if (Current.Kind == PyTokKind.Plus && PeekText(1) == "departed") { Advance(); Advance(); }
        var owner = ZoneScope.Self;
        if (Match(PyTokKind.LBracket))
        {
            if (!MatchIdent("owner")) Error("亡者召还选项只接受 owner");
            Expect(PyTokKind.Assign, "owner 后缺少等号");
            owner = OwnerOf(TakeIdent());
            if (owner == ZoneScope.Any) Error("亡者召还只能指定一方");
            Expect(PyTokKind.RBracket, "亡者召还归属缺少右括号");
        }
        BoolExpr filter = null;
        if (MatchIdent("where"))
        {
            _whereDepth++;
            try { filter = ParseBoolExpr(); }
            finally { _whereDepth--; }
        }
        return Diy.ReanimateHelper.Build(cap, owner, filter, TryOutSlot(TargetSpec.SlotCreated));
    }


    /// <summary>
    /// 读取一个卡引用：统一只写卡号（新语法禁止写卡名）。
    ///
    /// 为什么不再支持卡名：卡名可能含 where / is / and 这类词法关键字，
    /// 加引号就要处理转义与「引号名 + 可选 #id + @owner:zone + 量词 + where」
    /// 的全组合，裸写直接崩词法器。卡号唯一，由 DIY 编辑器自动填。
    ///
    /// 兼容旧写法 id=NNN（历史存档里存在）。
    /// </summary>
    private int ParseCardRef(out string name)
    {
        name = "";
        int id = 0;

        // 新写法：summon 1 #12345678
        if (Current.Kind == PyTokKind.Hash) { Advance(); id = TakeNumber(); }
        // 旧写法：summon 1 "Name" id=12345678
        else if (Current.Kind == PyTokKind.String)
        {
            name = TakeString();
            if (Current.Kind == PyTokKind.Ident && Current.Text == "id")
            { Advance(); Match(PyTokKind.Assign); id = TakeNumber(); }
            // 不按卡名反查 Id：打印端在 CardId==0 时才打引号卡名，
            // 这里若把名字查成 Id，重打印就变成 #123，两边不对称、往返不守恒。
            // 运行期按名查找由 CardVm 自己处理。
        }
        else if (Current.Kind == PyTokKind.Ident && Current.Text == "id")
        { Advance(); Match(PyTokKind.Assign); id = TakeNumber(); }

        // 名字一律由卡号反查：打印端只写卡号，名字若来自原文会导致重打印不一致。
        if (id > 0 && _lex != null && _lex.TryGetCardName(id, out var nm)) name = nm;
        return id;
    }

    private SpawnCardNode ParseGainCrest()
    {
        var id = ParseCardRef(out var name);
        var crestOwner = ZoneScope.Self;
        if (Current.Kind == PyTokKind.LBracket)
        {
            Advance();
            if (MatchIdent("owner")) { Match(PyTokKind.Assign); crestOwner = OwnerOf(TakeIdent()); }
            Expect(PyTokKind.RBracket, "gain_crest 属性缺少右方括号");
        }
        return new SpawnCardNode
        {
            SourceKind = CardSourceKind.CardId, CardId = id, CardName = name, IsCrest = true,
            ToOwner = crestOwner,
            ToZone = ZoneRef.CrestArea, Count = NumExpr.Const(1), OutSlot = TryOutSlot(TargetSpec.SlotCreated),
        };
    }

    /// <summary>解析 grant_ability / grant_counter_ability 的子能力块（含触发头）。</summary>
    private AbilityDef ParseGrantedAbility(bool grantedToCounter = false)
    {
        Expect(PyTokKind.Indent, "grant 块缺少缩进");
        SkipNewlines();
        AbilityDef granted = null;
        if (!MatchIdent("pass")) granted = ParseAbility(grantedToCounter);
        SkipNewlines();
        if (Current.Kind == PyTokKind.Dedent) Advance();
        return granted ?? new AbilityDef { Trigger = new TriggerSpec { Event = CoreEvent.PassiveAura }, Condition = BoolExpr.True };
    }

    private SpawnCardNode ParseDiscover(bool chaos, bool isChoose = true)
    {
        var count = ParseNumExpr();

        // 新语法：discover 1<Amulet> where ...（省略固定的 from self:cardpool）
        // 旧语法：discover 1 from self:cardpool Choose(1) where ...
        var from = TargetSpec.InZone(chaos ? ZoneRef.GlobalPool : ZoneRef.CardPool, ZoneScope.Self);
        CardKind? inlineKind = null;
        if (Match(PyTokKind.Lt))
        {
            string kStr = TakeIdent().ToLowerInvariant();
            inlineKind = kStr == "spell" ? CardKind.Spell : kStr == "amulet" ? CardKind.Amulet : CardKind.Follower;
            Match(PyTokKind.Gt);
        }

        if (Current.Kind == PyTokKind.Ident && Current.Text == "from")
        {
            Advance();
            var parsed = ParseTarget();
            if (parsed != null) from = parsed;
        }

        int offer = 3;
        NumExpr offerExpr = null;
        if (Current.Kind == PyTokKind.Ident && Current.Text == "offer")
        {
            Advance();
            Match(PyTokKind.Assign);
            var parsedOffer = ParseNumExpr();
            if (parsedOffer is { Op: NumOp.Const }) offer = parsedOffer.Value;
            else offerExpr = parsedOffer;
        }
        var toZone = ZoneRef.Hand;
        if (Current.Kind == PyTokKind.Ident && Current.Text == "to") { Advance(); Match(PyTokKind.Assign); toZone = ZoneRefOf(TakeIdent()); }

        from = WithZone(from, chaos ? ZoneRef.GlobalPool : ZoneRef.CardPool);
        from = WithMode(from, isChoose ? SelectMode.Choose : SelectMode.Random);

        // 与 ParseTarget 同理：<Kind> 过滤的是候选池里的卡，主语必须是 $item。
        // 用 DefaultSubject（_whereDepth==0 时是 $self）会让发现条件拿
        // 「本卡是不是随从」去判卡种，恒 false（175 号对照表 BUG 1 备注）。
        if (inlineKind.HasValue)
            from = from.WithWhere(new HasKindExpr { Kind = inlineKind.Value, Of = TargetSpec.Item });
        // where 与 -> $slot 的先后由打印器决定，这里两种都收：解析不该比语法更挑。
        string outSlot = TargetSpec.SlotCreated;
        bool gotWhere = false;
        while (!IsAtEnd)
        {
            if (Current.Kind == PyTokKind.Arrow) { outSlot = TryOutSlot(outSlot); continue; }
            if (!gotWhere && MatchIdent("where"))
            {
                _whereDepth++;
                try { from = from.WithWhere(ParseBoolExpr()); } finally { _whereDepth--; }
                gotWhere = true;
                continue;
            }
            break;
        }

        return new SpawnCardNode
        {
            SourceKind = CardSourceKind.PoolQuery, CopyFrom = from, OfferCount = offer, OfferCountExpr = offerExpr,
            Count = count, ToZone = toZone, OutSlot = outSlot,
        };
    }

    private SpawnCardNode ParseNamedSpawn(ZoneRef toZone)
    {
        var count = ParseNumExpr();
        var id = ParseCardRef(out var name);
        var spawnOwner = ZoneScope.Self;
        bool dep = false;
        // [owner=...] 与 +departed 都可能出现，顺序不定 —— 循环消费到没有为止。
        while (!IsAtEnd)
        {
            if (Current.Kind == PyTokKind.LBracket)
            {
                Advance();
                if (MatchIdent("owner")) { Match(PyTokKind.Assign); spawnOwner = OwnerOf(TakeIdent()); }
                Expect(PyTokKind.RBracket, "spawn 属性缺少右方括号");
                continue;
            }
            if (Current.Kind == PyTokKind.Plus && PeekText(1) == "departed") { Advance(); Advance(); dep = true; continue; }
            break;
        }
        return new SpawnCardNode
        {
            SourceKind = CardSourceKind.CardId, CardId = id, CardName = name, ToOwner = spawnOwner,
            ToZone = toZone, Count = count, AddDepartedTrait = dep,
            OutSlot = TryOutSlot(TargetSpec.SlotCreated),
        };
    }

    private SpawnCardNode ParseRawSpawn()
    {
        var count = ParseNumExpr();
        var id = ParseCardRef(out var name);
        var toZone = ZoneRef.Board;
        if (Current.Kind == PyTokKind.Ident && Current.Text == "to") { Advance(); toZone = ZoneRefOf(TakeIdent()); }
        var rawOwner = ZoneScope.Self;
        bool rawDep = false;
        while (!IsAtEnd)
        {
            if (Current.Kind == PyTokKind.LBracket)
            {
                Advance();
                if (MatchIdent("owner")) { Match(PyTokKind.Assign); rawOwner = OwnerOf(TakeIdent()); }
                Expect(PyTokKind.RBracket, "spawn 属性缺少右方括号");
                continue;
            }
            if (Current.Kind == PyTokKind.Plus && PeekText(1) == "departed") { Advance(); Advance(); rawDep = true; continue; }
            break;
        }
        return new SpawnCardNode
        {
            SourceKind = CardSourceKind.CardId, CardId = id, CardName = name, ToOwner = rawOwner,
            ToZone = toZone, Count = count, AddDepartedTrait = rawDep,
            OutSlot = TryOutSlot(TargetSpec.SlotCreated),
        };
    }

    private SpawnCardNode ParseCopySpawn(bool exact)
    {
        var count = ParseNumExpr();
        EatIdent("of");
        var from = ParseTarget();
        EatIdent("to");
        var toZone = ZoneRefOf(TakeIdent());
        // 给对手召唤复制体时会带 [owner=Opponent]，非标亡者召还带 +departed。
        // 这两个后缀不消费会留在行尾，让本行解析失败。
        var owner = ZoneScope.Self;
        bool dep = false;
        while (!IsAtEnd)
        {
            if (Current.Kind == PyTokKind.LBracket)
            {
                Advance();
                if (MatchIdent("owner")) { Match(PyTokKind.Assign); owner = OwnerOf(TakeIdent()); }
                Expect(PyTokKind.RBracket, "copy 属性缺少右方括号");
                continue;
            }
            if (Current.Kind == PyTokKind.Plus && PeekText(1) == "departed") { Advance(); Advance(); dep = true; continue; }
            break;
        }
        return new SpawnCardNode
        {
            SourceKind = CardSourceKind.CopyOfTarget, CopyFrom = from, IsExactCopy = exact,
            Count = count, ToZone = toZone, ToOwner = owner,
            AddDepartedTrait = dep,
            OutSlot = TryOutSlot(TargetSpec.SlotCreated),
        };
    }

    private SpawnCardNode ParsePreviousSpawn()
    {
        var count = ParseNumExpr();
        EatIdent("to");
        var toZone = ZoneRefOf(TakeIdent());
        return new SpawnCardNode { SourceKind = CardSourceKind.CopyOfPrevious, Count = count, ToZone = toZone, OutSlot = TryOutSlot(TargetSpec.SlotCreated) };
    }
    private ModifyCounterNode ParseCounterSugar(string name)
    {
        // ParseTarget 会贪婪收集到行尾，把 "by 2" 一起吞掉。
        // 先找到 by 的位置，只把之前的部分交给目标解析。
        var target = ParseTarget();
        // 兼容历史产物里的裸词 self（打印器曾印成 "spellboost self by N"）。
        if (target == null && MatchIdent("self")) target = TargetSpec.Self;
        EatIdent("by");
        // 这里的数值是紧跟在 by 后面的裸数字，不能交给 ParseNumExpr 的宽松收集
        // （它会把行尾其它东西一起吞掉，或者在空游标上返回 1）。
        NumExpr delta = Current.Kind == PyTokKind.Number
            ? NumExpr.Const(TakeNumber())
            : ParseNumExpr();
        return new ModifyCounterNode { Counter = _schema.Counter(name), Op = CounterOp.Add, Delta = delta, Target = target };
    }

    private ModifyCounterNode ParseCountdown(int sign)
    {
        var target = ParseTarget();
        EatIdent("by");
        var amount = ParseNumExpr();
        var delta = sign < 0 ? (NumExpr)NumExpr.Sub(NumExpr.Const(0), amount) : amount;
        return new ModifyCounterNode { Counter = _schema.Counter("countdown"), Op = CounterOp.Add, Delta = delta, Target = target };
    }


    /// <summary>资源动词：gain_faith 1 / spend_pp 2 -> ModifyCounterNode(name, sign*N)。</summary>
    private ModifyCounterNode MakeCounter(string counterName, int sign)
    {
        var mag = ParseNumExpr();
        NumExpr val = sign < 0
            ? (mag != null && mag.Op == NumOp.Const ? NumExpr.Const(-mag.Value) : NumExpr.Sub(NumExpr.Const(0), mag))
            : mag;
        var owner = ZoneScope.Self;
        if (Current.Kind == PyTokKind.LBracket)
        {
            Advance();
            if (MatchIdent("owner")) { Match(PyTokKind.Assign); owner = OwnerOf(TakeIdent()); }
            Expect(PyTokKind.RBracket, "counter 属性缺少右方括号");
        }
        return new ModifyCounterNode { Counter = _schema.Counter(counterName), Op = CounterOp.Add, Delta = val, Owner = owner };
    }

    private ModifyCounterNode ParseRawCounter()
    {
        var counter = CounterSymbol(TakeIdent(), write: true);

        // 实体级形态：counter <name> on <target> [by <n>]
        // 它没有 op 词，on 直接跟在名字后面 —— 必须先于 op 判定检查。
        if (Current.Kind == PyTokKind.Ident && Current.Text == "on")
        {
            Advance();
            var tgt = ParseTarget();
            // on <target> 后面同样可能是 = / fill / by —— 不能硬编码 Add，
            // 否则 "counter countdown on $self = 4" 会在 = 处解析失败。
            var opE = CounterOp.Add;
            if (Match(PyTokKind.Assign)) opE = CounterOp.Set;
            else if (Current.Kind == PyTokKind.Ident && Current.Text == "fill") { Advance(); opE = CounterOp.Fill; }
            else if (Current.Kind == PyTokKind.Ident && Current.Text == "by") Advance();
            var d = ParseNumExpr();
            return new ModifyCounterNode { Counter = counter, Op = opE, Delta = d, Target = tgt };
        }

        // 主战者级：Add -> "by" / Set -> "=" / Fill -> "fill"
        string opWord = "by";
        if (Current.Kind == PyTokKind.Assign) opWord = "=";
        else if (Current.Kind == PyTokKind.Ident && (Current.Text == "by" || Current.Text == "fill")) opWord = Current.Text;
        if (opWord == "=" || opWord == "by" || opWord == "fill") Advance();
        var op = opWord == "=" ? CounterOp.Set : (opWord == "fill" ? CounterOp.Fill : CounterOp.Add);

        var delta = ParseNumExpr();
        var owner = ZoneScope.Self;
        if (Current.Kind == PyTokKind.LBracket)
        {
            Advance();
            if (MatchIdent("owner")) { Match(PyTokKind.Assign); owner = OwnerOf(TakeIdent()); }
            Expect(PyTokKind.RBracket, "counter 属性缺少右方括号");
        }
        return new ModifyCounterNode { Counter = counter, Op = op, Delta = delta, Owner = owner };
    }

    private SelectTargetNode ParseSelectNode()
    {
        var tgt = ParseTarget();
        string slot = TargetSpec.SlotSelected;
        bool append = false;
        while (Current.Kind == PyTokKind.Arrow || (Current.Kind == PyTokKind.Plus && PeekText(1) == "append"))
        {
            if (Current.Kind == PyTokKind.Arrow)
            {
                Advance();
                slot = Current.Kind == PyTokKind.Slot ? TakeSlot() : TakeIdent();
            }
            else { Advance(); Advance(); append = true; }
        }
        return new SelectTargetNode { Target = tgt, OutSlot = slot, AppendToSlot = append };
    }

    private DealDamageNode ParseDeal()
    {
        NumExpr amount = null;
        List<int> ordered = null;
        if (Match(PyTokKind.LBracket))
        {
            ordered = new List<int>();
            do
            {
                if (Current.Kind != PyTokKind.Number)
                {
                    Error("顺序伤害需要非负整数");
                    break;
                }
                ordered.Add(TakeNumber());
            } while (Match(PyTokKind.Comma));
            Expect(PyTokKind.RBracket, "顺序伤害缺少右方括号");
        }
        else amount = ParseNumExpr();
        EatIdent("damage");
        EatIdent("to");
        var tgt = ParseTarget();
        bool split = false, combat = false;
        while (Current.Kind == PyTokKind.Ident)
        {
            if (Current.Text == "split") { Advance(); split = true; continue; }
            if (Current.Text == "combat") { Advance(); combat = true; continue; }
            break;
        }
        if (ordered != null && split) Error("顺序伤害不能与 split 同时使用");
        return new DealDamageNode { Amount = amount, OrderedAmounts = ordered, Target = tgt, IsSplit = split, IsAbility = !combat };
    }

    private ChangeAffiliationNode ParseAffiliation(string verb)
    {
        var clan = SymbolId<ClanTag>.Invalid;
        var trait = SymbolId<TraitTag>.Invalid;
        var fromTrait = SymbolId<TraitTag>.Invalid;
        bool replaceAll = false;
        if (verb == "grant_trait")
        {
            trait = ReadAffiliationTrait();
            if (!MatchIdent("to")) Error("grant_trait 缺少 to");
        }
        else if (verb == "replace_trait")
        {
            fromTrait = ReadAffiliationTrait();
            if (!MatchIdent("with")) Error("replace_trait 缺少 with");
            trait = ReadAffiliationTrait();
            if (!MatchIdent("on")) Error("replace_trait 缺少 on");
        }
        else
        {
            while (!IsAtEnd)
            {
                if (MatchIdent("clan"))
                {
                    Expect(PyTokKind.Assign, "clan 缺少等号");
                    clan = _schema.Clan(Current.Kind == PyTokKind.String ? TakeString() : TakeIdent());
                }
                else if (MatchIdent("trait"))
                {
                    Expect(PyTokKind.Assign, "trait 缺少等号");
                    trait = ReadAffiliationTrait();
                }
                else if (MatchIdent("from_trait"))
                {
                    Expect(PyTokKind.Assign, "from_trait 缺少等号");
                    fromTrait = ReadAffiliationTrait();
                }
                else if (MatchIdent("replace_traits")) replaceAll = true;
                else break;
            }
            if (!clan.IsValid && !trait.IsValid && !replaceAll) Error("affiliation 必须指定职业或兵种变化");
            if (fromTrait.IsValid && (replaceAll || !trait.IsValid)) Error("替换指定兵种时须提供新兵种");
            EatIdent("on");
        }
        return new ChangeAffiliationNode { Target = ParseTarget(), Clan = clan, Trait = trait,
            FromTrait = fromTrait, ReplaceTraits = replaceAll };
    }

    private SymbolId<TraitTag> ReadAffiliationTrait()
    {
        var name = Current.Kind == PyTokKind.String ? TakeString() : TakeIdent();
        var trait = _schema.Trait(name);
        if (!trait.IsValid) Error("缺少兵种名称");
        return trait;
    }

    private RestoreLifeNode ParseRestore(bool full)
    {
        if (full)
        {
            var t0 = ParseTarget();
            return new RestoreLifeNode { Target = t0, FullRestore = true, Amount = NumExpr.Const(0) };
        }
        var amount = ParseNumExpr();
        EatIdent("life");
        EatIdent("to");
        var tgt = ParseTarget();
        return new RestoreLifeNode { Amount = amount, Target = tgt };
    }

    private AdjustLifeNode ParseAdjustLife()
    {
        var target = ParseTarget();
        EatIdent("to");
        return new AdjustLifeNode { Target = target, Value = ParseNumExpr() };
    }

    private ModifyStatsNode ParseStats(StatModOp op)
    {
        // 兼容旧的 `where ... == N +A/+B`。新输出用 by 分隔。
        int previous = _statValueStart;
        _statValueStart = op == StatModOp.Add ? FindLegacyBuffValueStart() : -1;
        TargetSpec tgt;
        try { tgt = ParseTarget(); }
        finally { _statValueStart = previous; }
        if (op == StatModOp.Set) EatIdent("to");
        if (op == StatModOp.Multiply) EatIdent("by");
        if (op == StatModOp.Add) MatchIdent("by");
        var atk = ParseStatPart();
        Match(PyTokKind.Slash);
        var life = ParseStatPart();
        return new ModifyStatsNode { Target = tgt, Op = op, Attack = atk, Life = life, Duration = TryDur() };
    }

    private int _statValueStart = -1;

    private int FindLegacyBuffValueStart()
    {
        int depth = 0, sign = -1;
        bool inWhere = false;
        for (int i = _pos; i + 1 < _tokens.Count; i++)
        {
            var token = _tokens[i];
            if (token.Kind is PyTokKind.Newline or PyTokKind.Dedent or PyTokKind.Eof) break;
            if (token.Kind == PyTokKind.LParen) { depth++; continue; }
            if (token.Kind == PyTokKind.RParen) { depth--; continue; }
            if (depth != 0) continue;
            if (token.Kind == PyTokKind.Ident && token.Text == "by") return -1;
            if (token.Kind == PyTokKind.Ident && token.Text == "where") inWhere = true;
            if (!inWhere) continue;
            if (token.Kind is PyTokKind.Plus or PyTokKind.Minus) sign = i;
            if (token.Kind == PyTokKind.Slash && sign >= 0
                && _tokens[i + 1].Kind is PyTokKind.Plus or PyTokKind.Minus or PyTokKind.Underscore)
                return _tokens[i - 1].Text == "_" ? -1 : sign;
        }
        return -1;
    }

    private NumExpr ParseStatPart()
    {
        if (Current.Kind == PyTokKind.Ident && Current.Text == "_") { Advance(); return null; }
        // 攻/防之间用斜杠分隔，必须禁止把斜杠当除法：
        //   +3/+3      两个独立项
        //   (a / 2)/b  括号内的除法仍要能解析
        //
        // "-0" 是个特例：NumExpr.Const 是 int，-0 == 0，
        // 打印器按值判断符号会把它打成 "+0"。
        // 这里显式构造 Arith(0 - 0)，PrintNum 会输出 "-0"，往返才守恒。
        if (Current.Kind == PyTokKind.Minus && PeekText(1) == "0")
        {
            Advance(); Advance();
            return NumExpr.Sub(NumExpr.Const(0), NumExpr.Const(0));
        }
        return ParseNumExpr(true);
    }

    private ModifyStatsNode ParseSwapStats()
    {
        return new ModifyStatsNode { Target = ParseTarget(), Op = StatModOp.Swap };
    }

    private ModifyKeywordNode ParseGrantKeyword()
    {
        string kw = ReadMultiWordUntilBoundary("to");
        NumExpr val = null;
        if (Match(PyTokKind.LParen)) { val = ParseNumExpr(); Expect(PyTokKind.RParen, "关键词参数缺少右括号"); }
        EatIdent("to");
        var tgt = ParseTarget();
        return new ModifyKeywordNode { Target = tgt, Op = KeywordOp.Grant, Keyword = ReadKeyword(kw), Value = val, Duration = TryDur() };
    }

    private SymbolId<KeywordTag> ReadKeyword(string name)
    {
        var keyword = _schema.Keyword(name);
        if (keyword.IsValid && !GameSchema.BuiltinKeywords.Contains(keyword.Name, StringComparer.OrdinalIgnoreCase))
        {
            string message = $"关键词「{name}」没有内置规则，可作为自定义标记使用";
            if (!Warnings.Contains(message)) Warnings.Add(message);
        }
        return keyword;
    }

    private ModifyKeywordNode ParseRemoveKeyword()
    {
        // 关键词名可能是多个词：last words / ignores ward / cannot be played
        string kw = ReadMultiWordUntilBoundary("from");
        EatIdent("from");
        var tgt = ParseTarget();
        return new ModifyKeywordNode { Target = tgt, Op = KeywordOp.Remove, Keyword = _schema.Keyword(kw) };
    }


    /// <summary>reduce_cost / increase_cost：由方向决定符号，人类不必手写负号。</summary>
    private ModifyCostNode ParseDirectionalCost(int sign)
    {
        var tgt = ParseTarget();
        EatIdent("by");
        var mag = ParseNumExpr();
        NumExpr val = sign < 0
            ? (mag != null && mag.Op == NumOp.Const ? NumExpr.Const(-mag.Value) : NumExpr.Sub(NumExpr.Const(0), mag))
            : mag;
        return new ModifyCostNode { Target = tgt, Op = CostModOp.Add, Value = val, Duration = TryDur() };
    }

    private ModifyCostNode ParseModifyCost(CostModOp op)
    {
        var tgt = ParseTarget();
        NumExpr val = NumExpr.Const(0);
        if (op == CostModOp.Set) { EatIdent("to"); val = ParseNumExpr(); }
        else if (op == CostModOp.Add) { EatIdent("by"); val = ParseNumExpr(); }
        return new ModifyCostNode { Target = tgt, Op = op, Value = val, Duration = TryDur() };
    }
    private GrantAbilityNode ParseGrantAbility()
    {
        EatIdent("to");
        var tgt = ParseTarget();
        var dur = TryDur(grantWindow: true);
        string key = null;
        if (MatchIdent("unique"))
        {
            Expect(PyTokKind.Assign, "unique 后缺少等号");
            key = Current.Kind == PyTokKind.String ? TakeString() : TakeIdent();
            if (string.IsNullOrWhiteSpace(key)) Error("unique 需要能力标识");
        }
        Expect(PyTokKind.Colon, "grant_ability 后缺少冒号");
        SkipNewlines();
        var granted = ParseGrantedAbility();
        return new GrantAbilityNode { Target = tgt, Granted = granted, Duration = dur, UniqueKey = key };
    }

    private GrantCounterAbilityNode ParseGrantCounterAbility()
    {
        EatIdent("to");
        string counter = TakeIdent();
        var owner = ZoneScope.Self;
        if (Current.Kind == PyTokKind.Ident && Current.Text == "owner") { Advance(); Match(PyTokKind.Assign); owner = OwnerOf(TakeIdent()); }
        Expect(PyTokKind.Colon, "grant_counter_ability 后缺少冒号");
        SkipNewlines();
        var granted = ParseGrantedAbility(grantedToCounter: true);
        return new GrantCounterAbilityNode { Counter = _schema.Counter(counter), Owner = owner, Granted = granted };
    }


    /// <summary>
    /// 解析 pay X(N): 块 —— 「检查足够并消耗」的糖。
    ///
    /// 还原成的结构必须与打印端 TryPrintPayBlock 的判据完全一致：
    ///   ConditionalNode { Condition = ctr:X >= N, Then = [counter X by -N, ...] }
    /// 否则往返不守恒。
    /// </summary>
    private ConditionalNode ParsePayBlock()
    {
        // 语法是 pay faith(5): —— 计数器名在前，数字在括号里。
        string counterName = TakeIdent();
        if (counterName == "necromancy") counterName = "shadow";
        if (counterName == "earth_rite") counterName = "earth_sigil";
        Expect(PyTokKind.LParen, "pay 计数器后缺少左括号");
        var amountExpr = ParseNumExpr();
        Expect(PyTokKind.RParen, "pay 参数后缺少右括号");
        Expect(PyTokKind.Colon, "pay 后缺少冒号");
        SkipNewlines();

        var body = ParseIndentedBlock();

        var counter = CounterSymbol(counterName);
        var cond = new CompareExpr
        {
            Left = NumExpr.Ctr(counter),
            Op = CompareOp.Ge,
            Right = amountExpr,
        };
        var op = counterName switch
        {
            "shadow" => CounterOp.SpendNecromancy,
            "pp" => CounterOp.SpendPlayPoints,
            "ep" => CounterOp.SpendEvolutionPoints,
            "earth_sigil" => CounterOp.SpendEarthRite,
            _ => CounterOp.Add,
        };
        var then = new List<EffectNode>
        {
            new ModifyCounterNode
            {
                Counter = counter,
                Op = op,
                Delta = op != CounterOp.Add ? amountExpr
                    : amountExpr is NumExpr { Op: NumOp.Const } ac ? NumExpr.Const(-ac.Value) : NumExpr.Sub(NumExpr.Const(0), amountExpr),
                Owner = ZoneScope.Self,
            },
        };
        then.AddRange(body);
        return new ConditionalNode { Condition = cond, Then = then, Else = Array.Empty<EffectNode>() };
    }

    private ConditionalNode ParseIfBlock()
    {
        var cond = ParseBoolExpr();
        Expect(PyTokKind.Colon, "if 条件后缺少冒号");
        SkipNewlines();
        var thenBody = ParseIndentedBlock();
        IReadOnlyList<EffectNode> elseBody = Array.Empty<EffectNode>();
        SkipNewlines();
        if (Current.Kind == PyTokKind.Ident && Current.Text == "elif")
        {
            // elif 折回嵌套 ConditionalNode —— 打印器把单节点 Else 打印成 elif，
            // 这里必须原样还原，否则往返不守恒。
            Advance();
            elseBody = new List<EffectNode> { ParseIfBlock() };
        }
        else if (Current.Kind == PyTokKind.Ident && Current.Text == "else")
        {
            Advance();
            Expect(PyTokKind.Colon, "else 后缺少冒号");
            SkipNewlines();
            elseBody = ParseIndentedBlock();
        }
        return new ConditionalNode { Condition = cond, Then = thenBody, Else = elseBody };
    }

    private LoopNode ParseLoop(string verb)
    {
        var kind = verb == "for_each" ? LoopKind.ForEach : (verb == "repeat_until" ? LoopKind.RepeatUntil : LoopKind.Times);
        NumExpr count = null;
        TargetSpec coll = null;
        BoolExpr until = null;
        if (kind == LoopKind.ForEach) { EatIdent("in"); coll = ParseTarget(); }
        else if (kind == LoopKind.RepeatUntil) { until = ParseBoolExpr(); }
        else { count = ParseNumExpr(); EatIdent("times"); }
        int max = 30;
        if (Current.Kind == PyTokKind.LParen)
        {
            Advance();
            if (MatchIdent("max")) { Match(PyTokKind.Assign); max = TakeNumber(); }
            Expect(PyTokKind.RParen, "loop max 缺少右括号");
        }
        Expect(PyTokKind.Colon, "loop 后缺少冒号");
        SkipNewlines();
        var body = ParseIndentedBlock();
        return new LoopNode { Kind = kind, Count = count, Collection = coll, Until = until, Body = body, MaxIterations = max };
    }

    private BranchModeNode ParseModes()
    {
        string kindWord = TakeIdent();
        var kind = kindWord == "Random" ? ModeDispatchKind.Random
                 : kindWord == "Sequence" ? ModeDispatchKind.Sequence
                 : kindWord == "RandomUnused" ? ModeDispatchKind.RandomUnused
                 : kindWord == "SequenceUnused" ? ModeDispatchKind.SequenceUnused
                 : ModeDispatchKind.Choose;
        NumExpr pick = NumExpr.Const(1);
        TargetSpec grantTo = null;
        if (Match(PyTokKind.LParen))
        {
            if (MatchIdent("pick")) { Match(PyTokKind.Assign); pick = ParseNumExpr(); }
            Expect(PyTokKind.RParen, "modes 参数缺少右括号");
        }
        if (Current.Kind == PyTokKind.Ident && Current.Text == "grant_to") { Advance(); Match(PyTokKind.Assign); grantTo = ParseTarget(); }
        Expect(PyTokKind.Colon, "modes 后缺少冒号");
        SkipNewlines();
        var options = new List<IReadOnlyList<EffectNode>>();
        if (Current.Kind == PyTokKind.Indent)
        {
            Advance();
            SkipNewlines();
            while (!IsAtEnd && Current.Kind != PyTokKind.Dedent)
            {
                if (Current.Kind == PyTokKind.Ident && Current.Text == "option")
                {
                    Advance();
                    if (Current.Kind == PyTokKind.Number) Advance();
                    Expect(PyTokKind.Colon, "option 后缺少冒号");
                    SkipNewlines();
                    options.Add(ParseIndentedBlock());
                }
                else SkipNewlines();
            }
            if (Current.Kind == PyTokKind.Dedent) Advance();
        }
        return new BranchModeNode { Kind = kind, PickCount = pick, Options = options, GrantTarget = grantTo };
    }

    private TransformNode ParseTransform()
    {
        var tgt = ParseTarget();
        EatIdent("into");
        if (Current.Kind == PyTokKind.Ident && Current.Text == "copy")
        {
            Advance(); EatIdent("of");
            return new TransformNode { Target = tgt, CopySource = ParseTarget() };
        }
        var id = ParseCardRef(out var name);
        return new TransformNode { Target = tgt, IntoCardId = id, IntoCardName = name };
    }

    private InvokeAbilityNode ParseInvoke()
    {
        string ev = TakeIdent();
        EatIdent("on");
        if (EventOf(ev) is { } kind) return new InvokeAbilityNode { Target = ParseTarget(), Event = kind };
        Error("未知的引用能力事件：" + ev);
        ParseTarget();
        return null;
    }

    private DamageModifierNode ParseDamageModifier()
    {
        string kw = TakeIdent();
        var kind = kw == "TakenCap" ? DamageAuraKind.TakenCap
                 : kw == "DealtDelta" ? DamageAuraKind.DealtDelta
                 : kw == "DealtCap" ? DamageAuraKind.DealtCap
                 : DamageAuraKind.TakenDelta;
        NumExpr amount = NumExpr.Const(0);
        NumExpr maxIncoming = null;
        int charges = 0;
        var mask = DamageSourceMask.All;
        bool reduce = true;
        while (Current.Kind == PyTokKind.Ident)
        {
            if (Current.Text == "amount") { Advance(); Match(PyTokKind.Assign); amount = ParseNumExpr(); continue; }
            if (Current.Text == "max_incoming") { Advance(); Match(PyTokKind.Assign); maxIncoming = ParseNumExpr(); continue; }
            if (Current.Text == "charges")
            {
                Advance();
                Match(PyTokKind.Assign);
                if (ParseNumExpr() is { Op: NumOp.Const } value) charges = value.Value;
                else Error("charges 必须为常量整数");
                continue;
            }
            if (Current.Text == "mask") { Advance(); Match(PyTokKind.Assign); mask = ParseMask(TakeIdent()); continue; }
            if (Current.Text == "reduce") { Advance(); reduce = true; continue; }
            if (Current.Text == "increase") { Advance(); reduce = false; continue; }
            break;
        }
        if ((maxIncoming != null || charges != 0) && kind is not (DamageAuraKind.TakenCap or DamageAuraKind.TakenDelta))
            Error("max_incoming 与 charges 仅适用于受到伤害的修正");
        if (charges < 0) Error("charges 必须为非负整数");
        EatIdent("on");
        return new DamageModifierNode { Kind = kind, Amount = amount, MaxIncoming = maxIncoming, Charges = charges,
            SourceMask = mask, IsReduction = reduce, Target = ParseTarget(), Duration = TryDur() };
    }
    // ---------------------------------------------------------------- 目标 / 数值 / 布尔

    /// <summary>
    /// 语法驱动的目标解析器（206 号文档方案 2）。
    ///
    /// 不再把 token 先收集成数组再猜边界 —— 那种做法要么少吞、
    /// 要么把后面的 [dur=...] / +1/+1 / by / 外层右括号一起吞掉。
    /// 这里严格按 PrintTarget 的输出顺序消费，读完自己的成分就停。
    /// </summary>
    private TargetSpec ParseTarget(ZoneRef? defaultZone = null)
    {
        if (MatchIdent("null")) return null;
        if (IsAtEnd) return defaultZone.HasValue ? TargetSpec.InZone(defaultZone.Value, ZoneScope.Self) : null;

        TargetSpec spec;

        // A. 槽位：$self [$choose1 …]
        if (Current.Kind == PyTokKind.Slot)
        {
            spec = new TargetSpec { SourceKind = TargetSourceKind.Slot, Slot = TakeSlot(), Mode = SelectMode.All };
            if (MatchIdent("where"))
            {
                // where 内的默认主语是 $item —— 与打印器 _inWherePrint 对称。
                _whereDepth++;
                try { spec = spec.WithWhere(ParseBoolExpr()); } finally { _whereDepth--; }
            }
            return spec;
        }

        // B. 具名卡：card:<Name>#<Id>@<owner>:<zone>
        if (Current.Kind == PyTokKind.Ident && Current.Text == "card" && PeekText(1) == ":")
        {
            Advance(); Advance();

            var nameParts = new List<string>();
            while (!IsAtEnd && Current.Kind != PyTokKind.Hash && Current.Kind != PyTokKind.At
                   && Current.Kind != PyTokKind.Newline && Current.Kind != PyTokKind.Dedent)
            {
                if (Current.Kind == PyTokKind.Comma)
                {
                    if (nameParts.Count > 0) nameParts[^1] = nameParts[^1] + ",";
                    Advance();
                    continue;
                }
                // 卡名里的 & 是独立 token，要作为名字一部分保留
                if (Current.Kind == PyTokKind.Pipe)
                {
                    nameParts.Add("&");
                    Advance();
                    continue;
                }
                if (Current.Kind == PyTokKind.Ident || Current.Kind == PyTokKind.Number) nameParts.Add(TakeIdent());
                else Advance();
            }
            string cardName = string.Join(" ", nameParts);
            int cardId = 0;
            if (Match(PyTokKind.Hash)) cardId = TakeNumber();
            // 打印器只写卡号，这里必须用 Lexicon 把卡名补回来。
            // 漏了它，往返后 TargetSpec.CardName 是空串，
            // 中文打印器会把「该卡牌」渲染错，英文打印器比对也不相等。
            if (cardId > 0 && string.IsNullOrEmpty(cardName) && _lex != null
                && _lex.TryGetCardName(cardId, out var resolvedName))
                cardName = resolvedName;
            var owner0 = ZoneScope.Self;
            var zone0 = ZoneRef.Board;
            if (Match(PyTokKind.At))
            {
                owner0 = OwnerOf(TakeIdent());
                Match(PyTokKind.Colon);
                zone0 = ZoneRefOf(TakeIdent());
            }
            spec = new TargetSpec
            {
                SourceKind = TargetSourceKind.CardId, CardId = cardId, CardName = cardName,
                Owner = owner0, Zone = zone0, Mode = SelectMode.All,
            };
        }
        // C. 区域：<owner>:<zone>[<Kind>]
        else if (Current.Kind == PyTokKind.Ident && PeekText(1) == ":")
        {
            var ow = OwnerOf(TakeIdent());
            Advance();
            var zw = ZoneRefOf(TakeIdent());
            spec = new TargetSpec { SourceKind = TargetSourceKind.Zone, Owner = ow, Zone = zw, Mode = SelectMode.All };
            if (Match(PyTokKind.Lt))
            {
                string kStr = TakeIdent().ToLowerInvariant();
                if (Match(PyTokKind.Gt)) { }
                // <Card> / <Any> 表示不限定卡种（随从 + 法术 + 护符全部匹配），
                // 不能落进 default 变成 Follower —— 否则 self:hand<Card> 会把所有法术与护符全部滤掉。
                if (kStr != "card" && kStr != "any")
                {
                    var k = kStr == "spell" ? CardKind.Spell : kStr == "amulet" ? CardKind.Amulet : CardKind.Follower;
                    // <Kind> 写在 where 外面，但它过滤的是**目标池里的候选卡**，
                    // 主语必须是 $item —— 用 DefaultSubject（_whereDepth==0 时是 $self）
                    // 会让纹章/护符拿「自己是不是随从」去判卡种，100% 判 false（纹章全失明）。
                    spec = spec.WithWhere(new HasKindExpr { Kind = k, Of = TargetSpec.Item });
                }
            }
        }
        else return defaultZone.HasValue ? TargetSpec.InZone(defaultZone.Value, ZoneScope.Self) : null;

        // D. 修饰词（严格对齐 PrintTarget 的打印顺序）
        while (!IsAtEnd)
        {
            if (MatchIdent("history"))
            {
                Match(PyTokKind.Assign);
                string hs = TakeIdent();
                if (Enum.TryParse<HistoryScope>(hs, true, out var h2)) spec = WithHistory(spec, h2);
                continue;
            }
            if (Current.Kind == PyTokKind.Plus && PeekText(1) == "leader")
            {
                Advance(); Advance();
                spec = WithIncludeLeader(spec, true);
                continue;
            }
            // `other` 是 NotSameEntityExpr 的提权写法（打印器把 where 里的
            // "other than itself" 提成了区域后的修饰词）。
            if (MatchIdent("other"))
            {
                spec = spec.WithWhere(new NotSameEntityExpr
                {
                    ExcludeSlot = _inTriggerSubject
                        ? TargetSpec.SlotSelf
                        : TargetSpec.SlotExcludeTriggerOrSelf,
                    Of = TargetSpec.Item,
                });
                continue;
            }
            if (MatchIdent("distinct")) { spec = WithDistinct(spec, true); continue; }
            if (MatchIdent("duplicates")) { spec = WithDuplicates(spec, true); continue; }
            if (MatchIdent("sort"))
            {
                Match(PyTokKind.Assign);
                string sk = TakeIdent();
                bool desc = false;
                if (Current.Kind == PyTokKind.Minus)
                {
                    Advance();
                    if (MatchIdent("desc")) desc = true;
                }
                if (!Enum.TryParse<SortKey>(sk, true, out var skv) || !Enum.IsDefined(skv))
                    Error("未知排序依据：" + sk);
                spec = WithSort(spec, skv, desc);
                continue;
            }
            if (MatchIdent("topN")) { Match(PyTokKind.Assign); spec = WithTopN(spec, TakeNumber()); continue; }
            break;
        }

        // E. 量词模式
        if (!IsAtEnd && Current.Kind == PyTokKind.Ident)
        {
            if (MatchIdent("All"))
            {
                spec = WithMode(spec, SelectMode.All);
            }
            else if (Enum.TryParse<SelectMode>(Current.Text, true, out var mode))
            {
                Advance();
                spec = WithMode(spec, mode);
                if (Match(PyTokKind.LParen))
                {
                    spec = WithCount(spec, ParseNumExpr());
                    Expect(PyTokKind.RParen, "Mode(Count) 缺少右括号");
                }
            }
        }

        // F. where <BoolExpr>
        if (MatchIdent("where"))
        {
            _whereDepth++;
            try { spec = spec.WithWhere(ParseBoolExpr()); } finally { _whereDepth--; }
        }

        return spec;
    }

    private static TargetSpec WithHistory(TargetSpec t, HistoryScope h) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = t.Owner, Zone = t.Zone, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = t.Sort, SortDescending = t.SortDescending, TopN = t.TopN,
        DistinctByName = t.DistinctByName, DuplicatesOnly = t.DuplicatesOnly,
        Mode = t.Mode, Count = t.Count, History = h,
        IncludeLeader = t.IncludeLeader, OmittedFields = t.OmittedFields,
    };

    private static TargetSpec WithIncludeLeader(TargetSpec t, bool b) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = t.Owner, Zone = t.Zone, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = t.Sort, SortDescending = t.SortDescending, TopN = t.TopN,
        DistinctByName = t.DistinctByName, DuplicatesOnly = t.DuplicatesOnly,
        Mode = t.Mode, Count = t.Count, History = t.History,
        IncludeLeader = b, OmittedFields = t.OmittedFields,
    };

    private static TargetSpec WithDistinct(TargetSpec t, bool b) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = t.Owner, Zone = t.Zone, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = t.Sort, SortDescending = t.SortDescending, TopN = t.TopN,
        DistinctByName = b, DuplicatesOnly = t.DuplicatesOnly,
        Mode = t.Mode, Count = t.Count, History = t.History,
        IncludeLeader = t.IncludeLeader, OmittedFields = t.OmittedFields,
    };

    private static TargetSpec WithDuplicates(TargetSpec t, bool b) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = t.Owner, Zone = t.Zone, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = t.Sort, SortDescending = t.SortDescending, TopN = t.TopN,
        DistinctByName = t.DistinctByName, DuplicatesOnly = b,
        Mode = t.Mode, Count = t.Count, History = t.History,
        IncludeLeader = t.IncludeLeader, OmittedFields = t.OmittedFields,
    };

    private static TargetSpec WithTopN(TargetSpec t, int n) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = t.Owner, Zone = t.Zone, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = t.Sort, SortDescending = t.SortDescending, TopN = n,
        DistinctByName = t.DistinctByName, DuplicatesOnly = t.DuplicatesOnly,
        Mode = t.Mode, Count = t.Count, History = t.History,
        IncludeLeader = t.IncludeLeader, OmittedFields = t.OmittedFields,
    };

    private static TargetSpec WithSort(TargetSpec t, SortKey k, bool desc) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = t.Owner, Zone = t.Zone, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = k, SortDescending = desc, TopN = t.TopN,
        DistinctByName = t.DistinctByName, DuplicatesOnly = t.DuplicatesOnly,
        Mode = t.Mode, Count = t.Count, History = t.History,
        IncludeLeader = t.IncludeLeader, OmittedFields = t.OmittedFields,
    };

    private static TargetSpec WithCount(TargetSpec t, NumExpr c) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = t.Owner, Zone = t.Zone, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = t.Sort, SortDescending = t.SortDescending, TopN = t.TopN,
        DistinctByName = t.DistinctByName, DuplicatesOnly = t.DuplicatesOnly,
        Mode = t.Mode, Count = c, History = t.History,
        IncludeLeader = t.IncludeLeader, OmittedFields = t.OmittedFields,
    };

    private static TargetSpec WithMode(TargetSpec t, SelectMode m) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = t.Owner, Zone = t.Zone, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = t.Sort, SortDescending = t.SortDescending, TopN = t.TopN,
        DistinctByName = t.DistinctByName, DuplicatesOnly = t.DuplicatesOnly,
        Mode = m, Count = t.Count, History = t.History,
        IncludeLeader = t.IncludeLeader, OmittedFields = t.OmittedFields,
    };

    private static TargetSpec WithZone(TargetSpec t, ZoneRef z) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = t.Owner, Zone = z, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = t.Sort, SortDescending = t.SortDescending, TopN = t.TopN,
        DistinctByName = t.DistinctByName, DuplicatesOnly = t.DuplicatesOnly,
        Mode = t.Mode, Count = t.Count, History = t.History,
        IncludeLeader = t.IncludeLeader, OmittedFields = t.OmittedFields,
    };

    private static TargetSpec WithOwner(TargetSpec t, ZoneScope o) => new TargetSpec
    {
        SourceKind = t.SourceKind, Owner = o, Zone = t.Zone, Slot = t.Slot,
        CardId = t.CardId, CardName = t.CardName, Where = t.Where,
        Sort = t.Sort, SortDescending = t.SortDescending, TopN = t.TopN,
        DistinctByName = t.DistinctByName, DuplicatesOnly = t.DuplicatesOnly,
        Mode = t.Mode, Count = t.Count, History = t.History,
        IncludeLeader = t.IncludeLeader, OmittedFields = t.OmittedFields,
    };


    // ============================================================
    // 递归下降数值解析器（206 号文档方案 3）
    //
    // 打印端与解析端必须严格对齐，绝不借道英文编译器 ——
    // 后者只认自然语言（"if you are in overflow"），
    // 对 count(...) / prop:... 这类 AST 表达式一律失败并静默返回 Const(1)。
    // ============================================================

    private NumExpr ParseNumExpr(bool stopAtSlash = false)
    {
        var left = ParseNumTerm(stopAtSlash);
        while (!IsAtEnd && _pos != _statValueStart)
        {
            if (Current.Kind != PyTokKind.Plus && Current.Kind != PyTokKind.Minus) break;
            // select 的 +append 后缀不是算术加号
            if (Current.Kind == PyTokKind.Plus && PeekText(1) == "append") break;
            var op = Current.Kind == PyTokKind.Plus ? ArithOp.Add : ArithOp.Sub;
            Advance();
            var right = ParseNumTerm(stopAtSlash);
            left = Arith(left, op, right);
        }
        return left;
    }

    private NumExpr ParseNumTerm(bool stopAtSlash)
    {
        var left = ParseNumFactor(stopAtSlash);
        while (!IsAtEnd)
        {
            if (Current.Kind == PyTokKind.Star)
            { Advance(); left = Arith(left, ArithOp.Mul, ParseNumFactor(stopAtSlash)); continue; }
            if (!stopAtSlash && Current.Kind == PyTokKind.Slash)
            { Advance(); left = Arith(left, ArithOp.Div, ParseNumFactor(stopAtSlash)); continue; }
            if (Current.Kind == PyTokKind.Percent)
            { Advance(); left = Arith(left, ArithOp.Mod, ParseNumFactor(stopAtSlash)); continue; }
            break;
        }
        return left;
    }

    private NumExpr ParseNumFactor(bool stopAtSlash)
    {
        if (Match(PyTokKind.Plus)) return ParseNumFactor(stopAtSlash);
        if (Match(PyTokKind.Minus))
        {
            // 打印器把「0 - X」写成 "-X"，读回来必须还原成同一个结构
            var inner = ParseNumFactor(stopAtSlash);
            if (inner != null && inner.Op == NumOp.Const) return NumExpr.Const(-inner.Value);
            return NumExpr.Sub(NumExpr.Const(0), inner);
        }
        if (Current.Kind == PyTokKind.Number) return NumExpr.Const(TakeNumber());

        if (Match(PyTokKind.LParen))
        {
            if (MatchIdent("if"))
            {
                var cond = ParseBoolExpr();
                EatIdent("then");
                var thenE = ParseNumExpr();
                EatIdent("else");
                var elseE = ParseNumExpr();
                Expect(PyTokKind.RParen, "条件数值缺少右括号");
                return new NumExpr { Op = NumOp.Cond, Cond = cond, Then = thenE, Else = elseE };
            }
            var inner = ParseNumExpr(false);
            Expect(PyTokKind.RParen, "括号数值缺少右括号");
            return inner;
        }

        if (Current.Kind == PyTokKind.Ident) return ParseNumAtom();
        return NumExpr.Const(1);
    }

    private NumExpr ParseNumAtom()
    {
        string head = TakeIdent();

        if (head == "base_card_id") return NumExpr.Prop(StatKey.BaseCardId, DefaultSubject);
        if (head == "event_amount") return new NumExpr { Op = NumOp.EventAmount };
        if (head == "event_secondary_amount") return new NumExpr { Op = NumOp.EventSecondaryAmount };

        // ctr:name[@self|@opp]
        if (head == "ctr" && Match(PyTokKind.Colon))
        {
            var counter = CounterSymbol(TakeIdent());
            TargetSpec of = null;
            if (Match(PyTokKind.At))
            {
                string ow = TakeIdent().ToLowerInvariant();
                if (ow is not ("opp" or "opponent" or "self")) Error("计数器归属必须是 @self 或 @opp：" + ow);
                of = new TargetSpec
                {
                    Owner = ow is "opp" or "opponent" ? ZoneScope.Opponent : ZoneScope.Self,
                    Zone = ZoneRef.Leader,
                };
            }
            return new NumExpr { Op = NumOp.Counter, Counter = counter, Of = of };
        }

        // prop:Stat[(Target)]
        if (head == "prop" && Match(PyTokKind.Colon))
        {
            string st = TakeIdent();
            // 不能是 null：null 会让 VmEval 默认读 $self，
            // 于是 where prop:Cost <= 3 读的是本卡费用而非候选卡费用。
            TargetSpec of = DefaultSubject;
            if (Match(PyTokKind.LParen)) { of = ParseTarget(); Expect(PyTokKind.RParen, "prop 缺少右括号"); }
            return new NumExpr { Op = NumOp.Property, Stat = StatOf(st), Of = of };
        }

        // sum:Stat(Target) / maxof:Stat(Target) / minof:Stat(Target)
        if (head is "maxof" or "minof" || (head == "sum" && Current.Kind == PyTokKind.Colon))
        {
            if (head != "sum") MatchIdent("prop");
            Expect(PyTokKind.Colon, head + " 缺少属性冒号");
            var stat = StatOf(TakeIdent());
            if (head != "sum" && stat == StatKey.None) Error(head + " 需要有效的目标属性");
            Expect(PyTokKind.LParen, head + " 缺少左括号");
            var of = ParseTarget();
            Expect(PyTokKind.RParen, head + " 缺少右括号");
            return head == "sum" ? NumExpr.SumOf(of, stat) : NumExpr.ExtremeOf(of, stat, head == "maxof");
        }

        // split:name#idx 或 split:name(份数)#idx
        if (head == "split" && Match(PyTokKind.Colon))
        {
            string cname = TakeIdent();
            int parts = 3;
            if (Match(PyTokKind.LParen))
            {
                parts = TakeNumber();
                Expect(PyTokKind.RParen, "split 缺少右括号");
            }
            int idx = Match(PyTokKind.Hash) ? TakeNumber() : 0;
            if (parts is < 2 or > 16 || idx < 0 || idx >= parts) Error("split 份数必须为 2～16，索引从 0 开始且小于份数");
            return NumExpr.SplitOf(_schema.Counter(cname), idx, parts: parts);
        }

        // distinct:Stat(Target)
        if (head == "distinct" && Match(PyTokKind.Colon))
        {
            var stat = StatOf(TakeIdent());
            if (stat == StatKey.None) Error("distinct 需要有效的目标属性");
            Expect(PyTokKind.LParen, "distinct 缺少左括号");
            var of = ParseTarget();
            Expect(PyTokKind.RParen, "distinct 缺少右括号");
            return new NumExpr { Op = NumOp.DistinctCount, Stat = stat, Of = of };
        }

        // count(...) / distinct(...) / maxgroup(...)
        if ((head == "count" || head == "distinct" || head == "maxgroup") && Match(PyTokKind.LParen))
        {
            var of = ParseTarget();
            Expect(PyTokKind.RParen, head + " 缺少右括号");
            var op = head == "count" ? NumOp.Count : head == "distinct" ? NumOp.DistinctCount : NumOp.MaxGroupSize;
            return new NumExpr { Op = op, Of = of };
        }

        // rand(min,max)#rollId
        if (head == "rand" && Match(PyTokKind.LParen))
        {
            int min = TakeNumber();
            Match(PyTokKind.Comma);
            var maxE = ParseNumExpr();
            Expect(PyTokKind.RParen, "rand 缺少右括号");
            int rollId = Match(PyTokKind.Hash) ? TakeNumber() : 0;
            return new NumExpr { Op = NumOp.RandomRange, Value = min, Args = new[] { maxE }, RollId = rollId };
        }

        // clamp(a,b,c) / max(...) / min(...)
        if ((head == "clamp" || head == "max" || head == "min") && Match(PyTokKind.LParen))
        {
            var args = new List<NumExpr>();
            while (!IsAtEnd && Current.Kind != PyTokKind.RParen)
            {
                args.Add(ParseNumExpr());
                Match(PyTokKind.Comma);
            }
            Expect(PyTokKind.RParen, head + " 缺少右括号");
            if (head == "clamp") return new NumExpr { Op = NumOp.Clamp, Args = args };
            return new NumExpr { Op = NumOp.Extreme, TakeMax = head == "max", Args = args };
        }

        return NumExpr.Const(1);
    }

    private static NumExpr Arith(NumExpr l, ArithOp op, NumExpr r)
        => new NumExpr { Op = NumOp.Arith, Arith = op, Args = new[] { l, r } };

    private static StatKey StatOf(string s) => (s ?? "").Replace("_", "").ToLowerInvariant() switch
    {
        "attack" => StatKey.Attack,
        "life" => StatKey.Life,
        "cost" => StatKey.Cost,
        "baseattack" => StatKey.BaseAttack,
        "baselife" => StatKey.BaseLife,
        "basecost" => StatKey.BaseCost,
        "entryorder" => StatKey.EntryOrder,
        "basecardid" => StatKey.BaseCardId,
        "maxlife" => StatKey.MaxLife,
        "lastlife" => StatKey.LastLife,
        // 计数
        "countdown" => StatKey.Countdown,
        "chantcount" => StatKey.ChantCount,

        // 玩家与区域计数：手写 DIY 时会用到。
        // 打印器打的是枚举名（HandCount / DeckCount / ...），这里必须逐一对应，
        // 漏一个就会让那一项解析成 StatKey.None（求值恒 0），而文本上看不出来。
        "handcount" => StatKey.HandCount,
        "deckcount" => StatKey.DeckCount,
        "boardcount" => StatKey.BoardCount,
        "boardspace" => StatKey.BoardSpace,
        "cemeterycount" => StatKey.CemeteryCount,
        "banishedcount" => StatKey.BanishedCount,
        "playpoint" => StatKey.PlayPoint,
        "maxplaypoint" => StatKey.MaxPlayPoint,
        "evolvepoint" => StatKey.EvolvePoint,
        "maxevolvepoint" => StatKey.MaxEvolvePoint,

        // 本局累计
        "turnindex" => StatKey.TurnIndex,
        "damagedealtthisturn" => StatKey.DamageDealtThisTurn,
        "cardsplayedthisturn" => StatKey.CardsPlayedThisTurn,
        "cardsplayedthismatch" => StatKey.CardsPlayedThisMatch,

        _ => StatKey.None,
    };

    // ============================================================
    // 递归下降布尔解析器（206 号文档方案 3）
    // 优先级：or < and < not < 原子
    // ============================================================

    private BoolExpr ParseBoolExpr() => ParseBoolOr();

    private BoolExpr ParseBoolOr()
    {
        var items = new List<BoolExpr> { ParseBoolAnd() };
        while (MatchIdent("or")) items.Add(ParseBoolAnd());
        return items.Count == 1 ? items[0] : new OrExpr(items);
    }

    private BoolExpr ParseBoolAnd()
    {
        var items = new List<BoolExpr> { ParseBoolUnary() };
        while (MatchIdent("and")) items.Add(ParseBoolUnary());
        return items.Count == 1 ? items[0] : new AndExpr(items);
    }

    private BoolExpr ParseBoolUnary()
    {
        if (MatchIdent("not")) return new NotExpr(ParseBoolUnary());
        if (Current.Kind == PyTokKind.LParen)
        {
            // 括号可能是布尔分组 (A and B)，也可能是算术左操作数 ((a + b) >= 3)。
            int save = _pos, errorCount = Errors.Count;
            Advance();
            var inner = ParseBoolExpr();
            if (Match(PyTokKind.RParen) && (_pos == _statValueStart || (!IsCompareOp(Current.Kind)
                && Current.Kind is not (PyTokKind.Plus or PyTokKind.Minus or PyTokKind.Star or PyTokKind.Slash or PyTokKind.Percent)))) return inner;
            _pos = save;
            if (Errors.Count > errorCount) Errors.RemoveRange(errorCount, Errors.Count - errorCount);
        }
        return ParseBoolAtom();
    }

    private static bool IsCompareOp(PyTokKind k)
        => k == PyTokKind.Assign || k == PyTokKind.Eq || k == PyTokKind.Ne
        || k == PyTokKind.Ge || k == PyTokKind.Le || k == PyTokKind.Gt || k == PyTokKind.Lt;


    /// <summary>游戏术语对应的状态或固定阈值条件。</summary>
    private BoolExpr TermCondition(string word)
    {
        var k = (word ?? "").Replace("_", "").ToLowerInvariant();
        return k switch
        {
            "overflow" => new CompareExpr { Left = NumExpr.Ctr(_schema.Counter("max_pp")), Op = CompareOp.Ge, Right = NumExpr.Const(_schema.Rules.OverflowThreshold) },
            "wrath" => new HasStateExpr { State = UnitState.Wrath, Of = TargetSpec.SelfLeader },
            "avarice" => new HasStateExpr { State = UnitState.Avarice, Of = TargetSpec.SelfLeader },
            "evolveunlocked" => new HasStateExpr { State = UnitState.EvolveUnlocked, Of = TargetSpec.SelfLeader },
            "superevolveunlocked" => new HasStateExpr { State = UnitState.SuperEvolveUnlocked, Of = TargetSpec.SelfLeader },
            "skyboundart" => new CompareExpr { Left = NumExpr.Ctr(_schema.Counter("skybound_gauge")), Op = CompareOp.Ge, Right = NumExpr.Const(10) },
            "superskyboundart" => new CompareExpr { Left = NumExpr.Ctr(_schema.Counter("skybound_gauge")), Op = CompareOp.Ge, Right = NumExpr.Const(15) },
            _ => null,
        };
    }


    /// <summary>
    /// 读取可选的主语后缀 (<Target>)。
    ///
    /// 打印器在 Of 不是当前上下文默认主语时会打出 (…) 后缀；
    /// 没有括号就取当前上下文的默认主语。
    /// </summary>
    private TargetSpec TryParseOfSuffix()
    {
        if (!Match(PyTokKind.LParen)) return DefaultSubject;
        var t = ParseTarget();
        Expect(PyTokKind.RParen, "主语后缀缺少右括号");
        return t;
    }
    private BoolExpr ParseBoolAtom()
    {
        if (MatchIdent("true")) return BoolExpr.True;
        if (MatchIdent("false")) return BoolExpr.False;
        if (MatchIdent("keyword_gained"))
        {
            Expect(PyTokKind.LParen, "keyword_gained 后缺少左括号");
            var keyword = ReadKeyword(Current.Kind == PyTokKind.String ? TakeString() : TakeIdent());
            Expect(PyTokKind.RParen, "keyword_gained 后缺少右括号");
            return new GainedKeywordExpr { Keyword = keyword };
        }
        if (MatchIdent("union_burst"))
        {
            Expect(PyTokKind.LParen, "union_burst 后缺少左括号");
            int threshold = TakeNumber();
            Expect(PyTokKind.RParen, "union_burst 后缺少右括号");
            if (threshold < 1)
            {
                Error("union_burst 的回合数必须为正整数");
                return BoolExpr.False;
            }
            return new CompareExpr { Left = NumExpr.Ctr(_schema.Counter("union_burst_gauge")),
                Op = CompareOp.Ge, Right = NumExpr.Const(threshold) };
        }

        // 游戏术语条件糖允许用短词表达赛制条件和主战者状态。
        if (Current.Kind == PyTokKind.Ident)
        {
            var term = TermCondition(Current.Text);
            if (term != null) { Advance(); return term; }
        }

        // is selected | is <CardKind>[(Of)] | is <UnitState>[(Of)]
        if (MatchIdent("is"))
        {
            if (MatchIdent("selected")) return new IsPreviousExpr { Slot = TargetSpec.SlotSelected };
            string what = TakeIdent();
            TargetSpec of = DefaultSubject;
            if (Match(PyTokKind.LParen)) { of = ParseTarget(); Expect(PyTokKind.RParen, "is(...) 缺少右括号"); }
            if (Enum.TryParse<CardKind>(what, true, out var ck))
                return new HasKindExpr { Kind = ck, Of = of };
            if (Enum.TryParse<UnitState>(what, true, out var us))
                return new HasStateExpr { State = us, Of = of };
            Error("未知的卡种或状态：" + what);
            return BoolExpr.False;
        }

        // has trait <Name> | has clan <C|$self> | has <Keyword>
        if (MatchIdent("has"))
        {
            if (MatchIdent("accelerate"))
                return new HasAccelerateExpr { Of = TryParseOfSuffix() };
            if (MatchIdent("crystallize"))
                return new HasStateExpr { State = UnitState.HasCrystallize, Of = TryParseOfSuffix() };
            if (MatchIdent("fanfare"))
                return new HasFanfareExpr { Of = TryParseOfSuffix() };
            if (MatchIdent("necromancy"))
                return new HasStateExpr { State = UnitState.HasNecromancy, Of = TryParseOfSuffix() };
            if (MatchIdent("earth_rite"))
                return new HasStateExpr { State = UnitState.HasEarthRite, Of = TryParseOfSuffix() };
            if (MatchIdent("enhance"))
                return new HasStateExpr { State = UnitState.HasEnhance, Of = TryParseOfSuffix() };
            if (MatchIdent("skybound_art"))
                return new HasStateExpr { State = UnitState.HasSkyboundArt, Of = TryParseOfSuffix() };
            if (MatchIdent("super_skybound_art"))
                return new HasStateExpr { State = UnitState.HasSuperSkyboundArt, Of = TryParseOfSuffix() };
            if (MatchIdent("printed_ability"))
                return new HasStateExpr { State = UnitState.HasPrintedAbility, Of = TryParseOfSuffix() };
            if (MatchIdent("any_trait"))
                return new HasStateExpr { State = UnitState.HasAnyTrait, Of = TryParseOfSuffix() };
            if (MatchIdent("kind"))
            {
                string name = TakeIdent();
                if (Enum.TryParse<CardKind>(name, true, out var kind) && Enum.IsDefined(kind))
                    return new HasKindExpr { Kind = kind, Of = TryParseOfSuffix() };
                Error("未知的卡种：" + name);
                return BoolExpr.False;
            }
            if (MatchIdent("state"))
            {
                string name = TakeIdent();
                if (Enum.TryParse<UnitState>(name, true, out var state) && Enum.IsDefined(state))
                    return new HasStateExpr { State = state, Of = TryParseOfSuffix() };
                Error("未知的状态：" + name);
                return BoolExpr.False;
            }
            // 打印器在 Of 是非默认槽位时会打出 has ward($trigger) 这种后缀，
            // 不消费它会让括号残留在行尾报错。
            if (MatchIdent("trait"))
                return new HasTraitExpr
                {
                    Trait = _schema.Trait(Current.Kind == PyTokKind.String ? TakeString() : ReadMultiWordUntilBoundary()),
                    Of = TryParseOfSuffix(),
                };
            if (MatchIdent("clan"))
            {
                if (Current.Kind == PyTokKind.Slot && Current.Text == TargetSpec.SlotSelf)
                {
                    Advance();
                    return new HasClanExpr { IsSelfClan = true, Of = TryParseOfSuffix() };
                }
                var clans = new List<SymbolId<ClanTag>> { _schema.Clan(TakeIdent()) };
                while (Match(PyTokKind.Pipe)) clans.Add(_schema.Clan(TakeIdent()));
                var ofC = TryParseOfSuffix();
                if (clans.Count == 1) return new HasClanExpr { Clan = clans[0], Of = ofC };
                return new HasClanExpr { Clans = clans, Of = ofC };
            }
            return new HasKeywordExpr { Keyword = _schema.Keyword(ReadMultiWordUntilBoundary()), Of = TryParseOfSuffix() };
        }

        // in pack <id>
        if (MatchIdent("in") && MatchIdent("pack"))
            return new HasPackExpr { PackId = ReadMultiWordUntilBoundary(), Of = DefaultSubject };

        // same name as <Target> | same trait as <Target> | named <Name>
        if (Current.Kind == PyTokKind.Ident && Current.Text == "same")
        {
            if (PeekText(1) == "as")
            {
                Advance(); Advance();
                if (Current.Kind != PyTokKind.Slot)
                {
                    Error("same as 后需要目标槽位");
                    return BoolExpr.False;
                }
                return new SameEntityExpr { Slot = TakeSlot(), Of = TryParseOfSuffix() };
            }
            if (PeekText(1) == "name" && PeekText(2) == "as")
            {
                Advance(); Advance(); Advance();
                return new HasCardNameExpr { Of = ParseTarget() };
            }
            if (PeekText(1) == "trait" && PeekText(2) == "as")
            {
                Advance(); Advance(); Advance();
                return new SharesTraitExpr { Reference = ParseTarget(), Of = DefaultSubject };
            }
        }
        if (MatchIdent("named"))
        {
            // 新语法：named #12345 —— 只写卡号，名字由反查补回。
            if (Current.Kind == PyTokKind.Hash)
            {
                Advance();
                int nid = TakeNumber();
                string nnm = "";
                if (_lex != null) _lex.TryGetCardName(nid, out nnm);
                // Of 必须按上下文默认：漏设会让 named #N 的判定对象落到 null，
                // 运行期 VmEval 走默认分支，能力级条件判错主体。
                return new HasCardNameExpr { CardId = nid, CardName = nnm ?? "", Of = TryParseOfSuffix() };
            }

            // named "卡名"（引号形式，纹章与历史数据用）
            if (Current.Kind == PyTokKind.String)
            {
                // 不按名字反查 Id：打印端只在 CardId==0 时才打引号卡名，
                // 反查会让重打印变成 #N，两边不对称。
                return new HasCardNameExpr { CardId = 0, CardName = TakeString(), Of = DefaultSubject };
            }

            // 裸卡名（逐词收集，兼容更早的写法）
            var nameParts2 = new List<string>();
            while (!IsAtEnd)
            {
                if (Current.Kind == PyTokKind.Newline || Current.Kind == PyTokKind.Dedent
                    || Current.Kind == PyTokKind.Eof || Current.Kind == PyTokKind.RParen) break;
                if (Current.Kind == PyTokKind.Comma) { if (nameParts2.Count > 0) nameParts2[^1] += ","; Advance(); continue; }
                if (Current.Kind == PyTokKind.Ident
                    && (Current.Text == "by" || Current.Text == "to" || Current.Text == "from"
                        || Current.Text == "and" || Current.Text == "or")) break;
                if (Current.Kind == PyTokKind.Ident || Current.Kind == PyTokKind.Number) { nameParts2.Add(TakeIdent()); continue; }
                break;
            }
            string cname = string.Join(" ", nameParts2);
            int cid = 0;
            // 同上：不按名字反查 Id。
            return new HasCardNameExpr { CardId = cid, CardName = cname, Of = DefaultSubject };
        }

        // other than ($trigger | $opposing | $chooseN | itself)
        if (MatchIdent("other") && MatchIdent("than"))
        {
            // 179 号文档 5-定位2：where 子句里的 "other than itself" 必须与
            // ParseTarget 的内联 other 同口径 —— 触发主语语境下它指 $self，
            // 而不是全局的 $excludeTriggerOrSelf。
            if (MatchIdent("itself"))
                return new NotSameEntityExpr
                {
                    ExcludeSlot = _inTriggerSubject
                        ? TargetSpec.SlotSelf
                        : TargetSpec.SlotExcludeTriggerOrSelf,
                    Of = TryParseOfSuffix(),
                };
            string slot = Current.Kind == PyTokKind.Slot ? TakeSlot() : TakeIdent();
            return new NotSameEntityExpr { ExcludeSlot = slot, Of = TryParseOfSuffix() };
        }

        // exists(<Target>)
        if (MatchIdent("exists") && Match(PyTokKind.LParen))
        {
            var tgt = ParseTarget();
            Expect(PyTokKind.RParen, "exists 缺少右括号");
            return new ExistsExpr { Target = tgt, Op = CompareOp.Ge, Count = NumExpr.Const(1) };
        }

        // 牌库规则（兼容 self deck 与 self:deck 两种写法）
        if (MatchIdent("no") && MatchIdent("duplicates") && MatchIdent("in"))
        {
            var ow = ParseOwnerWord(); Match(PyTokKind.Colon); EatIdent("deck");
            return new DeckRuleExpr { Rule = DeckRule.NoDuplicates, Owner = ow };
        }
        if (MatchIdent("only"))
        {
            string parity = TakeIdent();
            if (Match(PyTokKind.Minus)) EatIdent("cost");
            EatIdent("cards"); EatIdent("in");
            var ow = ParseOwnerWord(); Match(PyTokKind.Colon); EatIdent("deck");
            return new DeckRuleExpr
            {
                Rule = parity == "even" ? DeckRule.EvenCostOnly : DeckRule.OddCostOnly,
                Owner = ow,
            };
        }

        // 通用数值比较
        var left = ParseNumExpr();
        CompareOp? op = null;
        if (Match(PyTokKind.Assign) || Match(PyTokKind.Eq)) op = CompareOp.Eq;
        else if (Match(PyTokKind.Ne)) op = CompareOp.Ne;
        else if (Match(PyTokKind.Ge)) op = CompareOp.Ge;
        else if (Match(PyTokKind.Le)) op = CompareOp.Le;
        else if (Match(PyTokKind.Gt)) op = CompareOp.Gt;
        else if (Match(PyTokKind.Lt)) op = CompareOp.Lt;
        if (op == null)
        {
            Error("条件需要布尔谓词或比较运算符");
            return BoolExpr.False;
        }
        var right = ParseNumExpr();
        return new CompareExpr { Left = left, Op = op.Value, Right = right };
    }

    /// <summary>读一个可能含空格的词条名，遇到布尔/括号边界即停。</summary>
    private string ReadMultiWordUntilBoundary(params string[] stops)
    {
        var parts = new List<string>();
        while (!IsAtEnd)
        {
            if (Current.Kind == PyTokKind.Newline || Current.Kind == PyTokKind.Dedent
                || Current.Kind == PyTokKind.Eof || Current.Kind == PyTokKind.RParen
                || Current.Kind == PyTokKind.Comma || Current.Kind == PyTokKind.Colon) break;
            if (Current.Kind == PyTokKind.Ident)
            {
                string w = Current.Text;
                if (w == "and" || w == "or") break;
                // 这些是后续子句的起始词，绝不属于词条名。
                // 不在这里停，「has trait Mysteria by -1」会把 by 吞进名字，
                // 于是 by 被消费两次（打印成 "by by -1"）。
                if (parts.Count > 0 && (w == "by" || w == "to" || w == "from"
                    || w == "into" || w == "where" || w == "with" || w == "on" || w == "offer")) break;
                bool hit = false;
                foreach (var sw in stops) if (w == sw && parts.Count > 0) { hit = true; break; }
                if (hit) break;
                parts.Add(TakeIdent());
                continue;
            }
            if (Current.Kind == PyTokKind.Number) { parts.Add(TakeIdent()); continue; }
            break;
        }
        return string.Join(" ", parts);
    }

    private ZoneScope ParseOwnerWord()
    {
        string w = TakeIdent();
        return w == "enemy" ? ZoneScope.Opponent : w == "either" ? ZoneScope.Any : ZoneScope.Self;
    }

    private DurationKind TryDur(bool grantWindow = false)
    {
        if (Current.Kind == PyTokKind.LBracket)
        {
            int save = _pos;
            Advance();
            if (MatchIdent("dur"))
            {
                Match(PyTokKind.Assign);
                string d = TakeIdent();
                Expect(PyTokKind.RBracket, "dur 缺少右方括号");
                if (Enum.TryParse<DurationKind>(d, out var duration) && Enum.IsDefined(duration))
                {
                    if (duration != DurationKind.NextOwnTurnOnly || grantWindow) return duration;
                    Error("NextOwnTurnOnly 只用于授予能力");
                    return DurationKind.Permanent;
                }
                Error("未知的持续时间 dur=" + d);
                return DurationKind.Permanent;
            }
            _pos = save;
        }
        return DurationKind.Permanent;
    }

    private string TryOutSlot(string fallback)
    {
        if (Current.Kind == PyTokKind.Arrow)
        {
            Advance();
            return Current.Kind == PyTokKind.Slot ? TakeSlot() : TakeIdent();
        }
        return fallback;
    }



    private ZoneScope ParseSingleOwner(string verb)
    {
        if (!MatchIdent("owner")) return ZoneScope.Self;
        Expect(PyTokKind.Assign, verb + " 缺少 owner 的等号");
        string token = TakeIdent().ToLowerInvariant();
        if (token is "opponent" or "opp" or "enemy") return ZoneScope.Opponent;
        if (token is not ("self" or "ally")) Error(verb + " 的 owner 必须是 Self 或 Opponent");
        return ZoneScope.Self;
    }

    private static ZoneScope OwnerOf(string s)
    {
        var k = (s ?? "").Replace("_", "").ToLowerInvariant();
        // ally / enemy 是人类更习惯的写法，与 self / opponent 等价。
        if (k == "opponent" || k == "opp" || k == "enemy") return ZoneScope.Opponent;
        if (k == "any") return ZoneScope.Any;
        return ZoneScope.Self;
    }

    private static ActiveZoneScope ZoneOf(string s)
    {
        var k = (s ?? "").Replace("_", "").ToLowerInvariant();
        return k == "hand" ? ActiveZoneScope.Hand : k == "deck" ? ActiveZoneScope.Deck
             : k == "exarea" ? ActiveZoneScope.ExArea : ActiveZoneScope.Board;
    }

    private static TurnOwnerScope TurnOf(string s)
    {
        var k = (s ?? "").Replace("_", "").ToLowerInvariant();
        return k == "self" || k == "ally" ? TurnOwnerScope.Self
             : k == "opponent" || k == "enemy" ? TurnOwnerScope.Opponent : TurnOwnerScope.Any;
    }

    private static ZoneRef ZoneRefOf(string s) => (s ?? "").ToLowerInvariant() switch
    {
        "leader" => ZoneRef.Leader,
        "hand" => ZoneRef.Hand,
        "deck" => ZoneRef.Deck,
        "cemetery" => ZoneRef.Cemetery,
        "banished" => ZoneRef.Banished,
        "exarea" => ZoneRef.ExArea,
        "crestarea" => ZoneRef.CrestArea,
        "cardpool" => ZoneRef.CardPool,
        "globalpool" => ZoneRef.GlobalPool,
        _ => ZoneRef.Board,
    };


    private static DamageSourceMask ParseMask(string s)
        => s == "Combat" ? DamageSourceMask.Combat : s == "Ability" ? DamageSourceMask.Ability
         : s == "OwnAbility" ? DamageSourceMask.OwnAbility : s == "SpellAndLeader" ? DamageSourceMask.SpellAndLeader
         : s == "None" ? DamageSourceMask.None : DamageSourceMask.All;

    private static CoreEvent? EventOf(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        string key = s.StartsWith("On", StringComparison.OrdinalIgnoreCase) && s.Length > 2 ? s.Substring(2) : s;
        key = key.Replace("_", "").ToLowerInvariant();
        return key switch
        {
            "play" or "onplay" or "fanfare" => CoreEvent.OnPlay,
            "destroy" or "ondestroy" or "lastwords" => CoreEvent.OnDestroy,
            "evolve" or "onevolve" => CoreEvent.OnEvolve,
            "superevolve" or "onsuperevolve" => CoreEvent.OnSuperEvolve,
            "attack" or "onattack" or "strike" => CoreEvent.OnAttack,
            "clash" or "onclash" => CoreEvent.OnClash,
            "engage" or "onengage" => CoreEvent.OnEngage,
            "aura" or "passiveaura" => CoreEvent.PassiveAura,
            "turnstart" => CoreEvent.TurnStart,
            "turnend" => CoreEvent.TurnEnd,
            "battlestart" or "onbattlestart" => CoreEvent.BattleStart,
            "enter" or "enterfield" or "onenter" or "onenterfield" => CoreEvent.OnEnterField,
            "leave" or "leavefield" or "onleave" or "onleavefield" => CoreEvent.OnLeaveField,
            "summon" or "onsummon" => CoreEvent.OnSummon,
            "draw" or "ondraw" => CoreEvent.OnDraw,
            "discard" or "ondiscard" => CoreEvent.OnDiscard,
            "returntohand" or "onreturntohand" => CoreEvent.OnReturnToHand,
            "addtohand" or "onaddtohand" => CoreEvent.OnAddToHand,
            "damaged" or "ondamaged" => CoreEvent.OnDamaged,
            "healed" or "onhealed" => CoreEvent.OnHealed,
            "buff" or "onbuff" => CoreEvent.OnBuff,
            "banish" or "onbanish" => CoreEvent.OnBanish,
            "fuse" or "onfuse" => CoreEvent.OnFuse,
            "spellboost" or "onspellboost" => CoreEvent.OnSpellboost,
            "transform" or "ontransform" => CoreEvent.OnTransform,
            "selectmode" or "onselectmode" => CoreEvent.OnSelectMode,
            "earthrite" or "onearthrite" => CoreEvent.OnEarthRite,
            "burialrite" or "onburialrite" => CoreEvent.OnBurialRite,
            "necromancy" or "onnecromancy" => CoreEvent.OnNecromancy,
            "spendpp" or "onspendpp" => CoreEvent.OnSpendPp,
            "spendep" or "onspendep" => CoreEvent.OnSpendEp,
            "maneuver" or "onmaneuver" => CoreEvent.OnManeuver,
            "dismount" or "ondismount" => CoreEvent.OnDismount,
            "boardmerge" or "onboardmerge" => CoreEvent.OnBoardMerge,
            "deckout" or "ondeckout" => CoreEvent.OnDeckOut,
            "countdownexpire" or "oncountdownexpire" => CoreEvent.OnCountdownExpire,
            "counterchange" or "oncounterchange" => CoreEvent.OnCounterChange,
            "statsmodified" or "onstatsmodified" => CoreEvent.OnStatsModified,
            "accelerate" => CoreEvent.OnAccelerate,
            "crystallize" => CoreEvent.OnCrystallize,
            "enhance" => CoreEvent.OnEnhance,
            "decktohand" => CoreEvent.OnDeckToHand,
            "addtodeck" or "onaddtodeck" => CoreEvent.OnAddToDeck,
            "countdownchange" or "oncountdownchange" => CoreEvent.OnCountdownChange,
            "reanimate" or "onreanimate" => CoreEvent.OnReanimate,
            "attacked" or "onattacked" => CoreEvent.OnAttacked,
            "attackdestroy" or "onattackdestroy" => CoreEvent.OnAttackDestroy,
            "attackdamage" or "onattackdamage" => CoreEvent.OnAttackDamage,
            "afterattack" or "onafterattack" => CoreEvent.OnAfterAttack,
            "keywordmodified" or "onkeywordmodified" => CoreEvent.OnKeywordModified,
            "discardability" or "ondiscardability" => CoreEvent.OnDiscardAbility,
            "fusedmaterial" or "onfusedmaterial" => CoreEvent.OnFusedMaterial,
            "healgroup" or "onhealgroup" => CoreEvent.OnHealGroup,
            "resonance" or "onresonance" => CoreEvent.OnResonance,
            "invoke" or "oninvoke" => CoreEvent.OnInvoke,
            _ => !char.IsDigit(s[0]) && (Enum.TryParse<CoreEvent>(s, true, out var ev)
                 || Enum.TryParse<CoreEvent>("on" + key, true, out ev)) && Enum.IsDefined(ev) ? ev : null,
        };
    }


    // ---------------------------------------------------------------- 游标

    /// <summary>解析步数预算：超过 token 数的 50 倍就判定为失控，直接抛错。</summary>
    /// <remarks>
    /// 起因：初版解析器缺少「无进展」保护，某个分支返回 null 却没消费 token 时，
    /// 外层 while 会永远停在同一位置 —— 整机卡死而不是报错。
    /// 预算是最外层兜底：即使某处护栏漏了，也只会失败不会挂死。
    /// </remarks>
    private int _budget;
    private void ConsumeBudget()
    {
        if (_budget-- <= 0) throw new LangException("AST 解析超出步数预算，疑似死循环");
    }

    private bool IsAtEnd => _pos >= _tokens.Count;
    private PyToken Current => _pos < _tokens.Count ? _tokens[_pos] : new PyToken(PyTokKind.Eof, "<eof>", 0, 0);
    private string PeekText(int n) => _pos + n < _tokens.Count ? _tokens[_pos + n].Text : "";

    private void Advance() { ConsumeBudget(); if (_pos < _tokens.Count) _pos++; }
    private bool Match(PyTokKind k) { if (!IsAtEnd && Current.Kind == k) { _pos++; return true; } return false; }
    private bool MatchIdent(string s) { if (!IsAtEnd && Current.Kind == PyTokKind.Ident && Current.Text == s) { _pos++; return true; } return false; }
    private void EatIdent(string s) { MatchIdent(s); }
    private void SkipNewlines() { while (!IsAtEnd && Current.Kind == PyTokKind.Newline) _pos++; }

    private void Expect(PyTokKind k, string msg) { if (!Match(k)) Error(msg); }

    private int TakeNumber() { if (Current.Kind == PyTokKind.Number) { int v = Current.IntVal; Advance(); return v; } return 0; }
    private string TakeString() { if (Current.Kind == PyTokKind.String) { string s = Current.Text; Advance(); return s; } return ""; }
    private string TakeSlot() { if (Current.Kind == PyTokKind.Slot) { string s = Current.Text; Advance(); return s; } return TakeIdent(); }
    private string TakeIdent()
    {
        if (!IsAtEnd && (Current.Kind == PyTokKind.Ident || Current.Kind == PyTokKind.Slot)) { string s = Current.Text; Advance(); return s; }
        if (!IsAtEnd && Current.Kind == PyTokKind.Number) { string s = Current.Text; Advance(); return s; }
        return "";
    }

    private void Error(string msg) { Errors.Add("第 " + Current.Line + " 行：" + msg); }
}

/// <summary>子卡段（crest/faith/accelerate/crystallize）不是能力，遇到时用它退出能力解析。</summary>
public sealed class SubDefException : Exception { }
