using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch;

[Flags]
internal enum TacticalRole
{
    None                    = 0,
    ComboScaling            = 1 << 0,
    ComboConditioned        = 1 << 1,
    SpellboostPayoff        = 1 << 2,
    SpellboostDriver        = 1 << 3,
    RefillsPlayPoints       = 1 << 4,
    TerminalBoss            = 1 << 5,
    SelfBounce              = 1 << 6,
    BoardAoeClear           = 1 << 7,
    SingleRemoval           = 1 << 8,
    HasStorm                = 1 << 9,
    HasWard                 = 1 << 10,
    HealsLeader             = 1 << 11,
    DrawsCards              = 1 << 12,
    SpawnsCheapTokens       = 1 << 13,
    EarthSigilProducer      = 1 << 14,
    EarthRiteConsumer       = 1 << 15,
    ShadowProducer          = 1 << 16,
    ShadowConsumer          = 1 << 17,
    HasSuperEvolveSkill     = 1 << 18,
    SetsEnemyLeaderLowLife  = 1 << 19,
}

internal sealed record AstTokenNode(
    string TokenKind,
    int Depth,
    int ParentIndex,
    float NumericValue);

internal sealed record CardSemanticProfile(
    int CardId,
    TacticalRole Roles,
    IReadOnlyList<string> ReferencedTraits,
    IReadOnlyList<string> ProducedCounters,
    IReadOnlyList<string> ConsumedCounters,
    IReadOnlyList<AstTokenNode> AstTokens);

internal sealed record DeckSemanticSummary(
    IReadOnlyDictionary<int, TacticalRole> CardRoles,
    bool HasComboStormCore,
    bool HasSpellboostCore,
    bool HasBossPlusRefillCombo,
    double AverageCost,
    double PaceIndex,
    double SynergyBurstIndex);

/// <summary>
/// 零硬编码卡号的符号 AST 扫描器：
///   1. 提取单卡战术角色与生产/消费耦合图（服务于 Bootstrap 教师与协同变异）；
///   2. 将 CardDef 序列化为规范化树节点序列（服务于 PyTorch SymbolicAstEncoder 零样本泛化）。
/// </summary>
internal static class AstCardRoleScanner
{
    public static CardSemanticProfile AnalyzeCard(CardDef card, CardPoolRuntime pool = null)
    {
        var roles = TacticalRole.None;
        var traits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prodCtr = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var consCtr = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = new List<AstTokenNode>(48);

        int rootIdx = AddToken(tokens, $"Header_{card.Kind}", 0, -1, card.BaseCost);
        AddToken(tokens, "BaseAttack", 1, rootIdx, card.BaseAttack);
        AddToken(tokens, "BaseLife", 1, rootIdx, card.BaseLife);

        foreach (var tr in card.Traits ?? Array.Empty<SymbolId<TraitTag>>())
            if (tr.IsValid && !string.IsNullOrEmpty(tr.Name))
            {
                traits.Add(tr.Name);
                AddToken(tokens, $"Trait_{tr.Name}", 1, rootIdx, 1f);
            }

        foreach (var kw in card.InnateKeywords ?? Array.Empty<SymbolId<KeywordTag>>())
        {
            if (!kw.IsValid) continue;
            string kName = kw.Name?.ToLowerInvariant() ?? "";
            AddToken(tokens, $"Kw_{kName}", 1, rootIdx, 1f);
            if (kName == "storm") roles |= TacticalRole.HasStorm;
            if (kName == "ward") roles |= TacticalRole.HasWard;
        }

        if (card.Kind == CardKind.Spell && card.BaseCost <= 3)
            roles |= TacticalRole.SpellboostDriver;
        if (card.BaseCost >= 9 && card.Kind == CardKind.Follower)
            roles |= TacticalRole.TerminalBoss;

        void ScanSubCard(CardDef sub, int parentIdx, int depth)
        {
            if (sub == null) return;
            foreach (var ab in sub.Abilities ?? Array.Empty<AbilityDef>())
                ScanAbility(ab, parentIdx, depth);
        }

        void ScanAbility(AbilityDef ab, int parentIdx, int depth)
        {
            if (ab == null || tokens.Count >= 96) return;
            var ev = ab.Trigger?.Event ?? CoreEvent.OnPlay;
            int abIdx = AddToken(tokens, $"Trig_{ev}", depth, parentIdx, ab.Trigger?.MaxTriggersPerTurn ?? 0);

            if (ev == CoreEvent.OnSpellboost)
            {
                consCtr.Add("spellboost");
                if (card.BaseCost >= 5 || (ab.Body?.OfType<ModifyCostNode>().Any() ?? false))
                    roles |= TacticalRole.SpellboostPayoff;
            }
            if (ev == CoreEvent.OnSuperEvolve)
                roles |= TacticalRole.HasSuperEvolveSkill;

            foreach (var cost in ab.Costs ?? Array.Empty<CostSpec>())
            {
                AddToken(tokens, $"Cost_{cost.Kind}", depth + 1, abIdx, EvalConst(cost.Amount));
                if (cost.Kind == CostKind.TurnPlayCount) { roles |= TacticalRole.ComboConditioned; consCtr.Add("combo"); }
                if (cost.Kind == CostKind.DestroyAlly) { roles |= TacticalRole.EarthRiteConsumer; consCtr.Add("earth_sigil"); }
                if (cost.Kind == CostKind.Necromance) { roles |= TacticalRole.ShadowConsumer; consCtr.Add("shadow"); }
            }

            ScanBool(ab.Condition, abIdx, depth + 1);
            foreach (var node in ab.Body ?? Array.Empty<EffectNode>())
                ScanNode(node, ev, abIdx, depth + 1);
        }

        void ScanNode(EffectNode node, CoreEvent trigEv, int parentIdx, int depth)
        {
            if (node == null || tokens.Count >= 96) return;
            ScanBool(node.If, parentIdx, depth);
            switch (node)
            {
                case DealDamageNode dmg:
                {
                    int idx = AddToken(tokens, $"Act_Damage_{dmg.Target?.Owner}_{dmg.Target?.Mode}", depth, parentIdx, EvalConst(dmg.Amount));
                    ScanNum(dmg.Amount, idx, depth + 1);
                    ScanTarget(dmg.Target, idx, depth + 1);
                    if (dmg.Target?.Owner == ZoneScope.Opponent)
                    {
                        if (dmg.Target.Mode == SelectMode.All && dmg.Target.Zone == ZoneRef.Board)
                            roles |= TacticalRole.BoardAoeClear;
                        else
                            roles |= TacticalRole.SingleRemoval;
                    }
                    break;
                }
                case RestoreLifeNode heal:
                {
                    int idx = AddToken(tokens, "Act_Heal", depth, parentIdx, EvalConst(heal.Amount));
                    ScanNum(heal.Amount, idx, depth + 1);
                    if (heal.Target?.Zone == ZoneRef.Leader || heal.Target?.IncludeLeader == true)
                        roles |= TacticalRole.HealsLeader;
                    break;
                }
                case ModifyStatsNode stats:
                {
                    int idx = AddToken(tokens, $"Act_Stats_{stats.Op}", depth, parentIdx, EvalConst(stats.Attack));
                    bool atkRefsCombo = ScanNum(stats.Attack, idx, depth + 1);
                    ScanNum(stats.Life, idx, depth + 1);
                    if (atkRefsCombo) roles |= TacticalRole.ComboScaling;
                    if (stats.Op == StatModOp.Set && stats.Target?.Owner == ZoneScope.Opponent
                        && (stats.Target.Zone == ZoneRef.Leader || stats.Target.IncludeLeader)
                        && stats.Life is { Op: NumOp.Const, Value: <= 2 })
                        roles |= TacticalRole.SetsEnemyLeaderLowLife;
                    break;
                }
                case ModifyCostNode costMod:
                {
                    int idx = AddToken(tokens, $"Act_Cost_{costMod.Op}", depth, parentIdx, EvalConst(costMod.Value));
                    ScanNum(costMod.Value, idx, depth + 1);
                    if (trigEv == CoreEvent.OnSpellboost)
                        roles |= TacticalRole.SpellboostPayoff;
                    break;
                }
                case ModifyKeywordNode kwMod:
                {
                    string kn = kwMod.Keyword.Name?.ToLowerInvariant() ?? "";
                    AddToken(tokens, $"Act_Kw_{kwMod.Op}_{kn}", depth, parentIdx, 1f);
                    if (kwMod.Op == KeywordOp.Grant && kn == "storm") roles |= TacticalRole.HasStorm;
                    if (kwMod.Op == KeywordOp.Grant && kn == "ward") roles |= TacticalRole.HasWard;
                    break;
                }
                case MoveZoneNode mv:
                {
                    int idx = AddToken(tokens, $"Act_Move_{mv.ToZone}_{mv.IsDestroy}", depth, parentIdx, EvalConst(mv.Target?.Count));
                    ScanTarget(mv.Target, idx, depth + 1);
                    if (mv.ToZone == ZoneRef.Hand && mv.Target?.Zone == ZoneRef.Deck && mv.Target.Owner == ZoneScope.Self)
                        roles |= TacticalRole.DrawsCards;
                    if (mv.ToZone == ZoneRef.Hand && mv.Target?.Zone == ZoneRef.Board && mv.Target.Owner == ZoneScope.Self)
                        roles |= TacticalRole.SelfBounce;
                    if ((mv.IsDestroy || mv.ToZone == ZoneRef.Banished) && mv.Target?.Owner == ZoneScope.Opponent)
                    {
                        if (mv.Target.Mode == SelectMode.All) roles |= TacticalRole.BoardAoeClear;
                        else roles |= TacticalRole.SingleRemoval;
                    }
                    break;
                }
                case SpawnCardNode sp:
                {
                    int idx = AddToken(tokens, $"Act_Spawn_{sp.ToZone}_{sp.IsCrest}", depth, parentIdx, EvalConst(sp.Count));
                    if (sp.CardId > 0 && pool != null && pool.AllCards.TryGetValue(sp.CardId, out var tokDef))
                    {
                        if (sp.ToZone == ZoneRef.Hand && tokDef.BaseCost <= 1)
                        {
                            roles |= TacticalRole.SpawnsCheapTokens;
                            prodCtr.Add("combo");
                        }
                        if (tokDef.InnateKeywords.Any(k => string.Equals(k.Name, "storm", StringComparison.OrdinalIgnoreCase)))
                            roles |= TacticalRole.HasStorm;
                        if (tokDef.InnateKeywords.Any(k => string.Equals(k.Name, "ward", StringComparison.OrdinalIgnoreCase)))
                            roles |= TacticalRole.HasWard;
                    }
                    if (sp.CrestDef != null) ScanSubCard(sp.CrestDef, idx, depth + 1);
                    break;
                }
                case ModifyCounterNode ctrNode:
                {
                    string cName = ctrNode.Counter.Name?.ToLowerInvariant() ?? "";
                    int idx = AddToken(tokens, $"Act_Ctr_{ctrNode.Op}_{cName}", depth, parentIdx, EvalConst(ctrNode.Delta));
                    ScanNum(ctrNode.Delta, idx, depth + 1);
                    if (cName == "pp")
                    {
                        if (ctrNode.Op is CounterOp.Set or CounterOp.Fill
                            || (ctrNode.Op == CounterOp.Add && EvalConst(ctrNode.Delta) >= 3)
                            || (ctrNode.Delta is { Op: NumOp.Counter } dCtr && string.Equals(dCtr.Counter.Name, "max_pp", StringComparison.OrdinalIgnoreCase)))
                        {
                            if (trigEv == CoreEvent.OnSuperEvolve) roles |= TacticalRole.HasSuperEvolveSkill;
                            else roles |= TacticalRole.RefillsPlayPoints;
                        }
                    }
                    if (cName == "spellboost") { roles |= TacticalRole.SpellboostDriver; prodCtr.Add("spellboost"); }
                    if (cName == "earth_sigil")
                    {
                        if (ctrNode.Op == CounterOp.SpendEarthRite || EvalConst(ctrNode.Delta) < 0)
                        { roles |= TacticalRole.EarthRiteConsumer; consCtr.Add("earth_sigil"); }
                        else
                        { roles |= TacticalRole.EarthSigilProducer; prodCtr.Add("earth_sigil"); }
                    }
                    if (cName == "shadow")
                    {
                        if (ctrNode.Op == CounterOp.SpendNecromancy || EvalConst(ctrNode.Delta) < 0)
                        { roles |= TacticalRole.ShadowConsumer; consCtr.Add("shadow"); }
                        else
                        { roles |= TacticalRole.ShadowProducer; prodCtr.Add("shadow"); }
                    }
                    break;
                }
                case ReplaceDeckNode rep:
                {
                    AddToken(tokens, "Act_ReplaceDeck", depth, parentIdx, 10f);
                    roles |= TacticalRole.TerminalBoss;
                    break;
                }
                case GrantExtraTurnNode:
                {
                    AddToken(tokens, "Act_ExtraTurn", depth, parentIdx, 10f);
                    roles |= TacticalRole.RefillsPlayPoints | TacticalRole.TerminalBoss;
                    break;
                }
                case WinMatchNode:
                {
                    AddToken(tokens, "Act_WinMatch", depth, parentIdx, 20f);
                    roles |= TacticalRole.TerminalBoss;
                    break;
                }
                case MacroNode mac:
                {
                    string mName = mac.Macro.Name?.ToLowerInvariant() ?? "";
                    AddToken(tokens, $"Act_Macro_{mName}", depth, parentIdx, mac.Args.Count > 0 ? EvalConst(mac.Args[0]) : 1f);
                    if (mName.Contains("spellboost")) { roles |= TacticalRole.SpellboostDriver; prodCtr.Add("spellboost"); }
                    if (mName.Contains("earth")) { roles |= TacticalRole.EarthSigilProducer; prodCtr.Add("earth_sigil"); }
                    if (mName.Contains("reanimate")) { roles |= TacticalRole.ShadowConsumer; consCtr.Add("shadow"); }
                    break;
                }
                case ConditionalNode cond:
                {
                    int idx = AddToken(tokens, "Ctrl_If", depth, parentIdx, 0f);
                    ScanBool(cond.Condition, idx, depth + 1);
                    foreach (var t in cond.Then ?? Array.Empty<EffectNode>()) ScanNode(t, trigEv, idx, depth + 1);
                    foreach (var e in cond.Else ?? Array.Empty<EffectNode>()) ScanNode(e, trigEv, idx, depth + 1);
                    break;
                }
                case BranchModeNode branch:
                {
                    int idx = AddToken(tokens, $"Ctrl_Mode_{branch.Kind}", depth, parentIdx, branch.Options.Count);
                    foreach (var opt in branch.Options ?? Array.Empty<IReadOnlyList<EffectNode>>())
                        foreach (var sub in opt ?? Array.Empty<EffectNode>())
                            ScanNode(sub, trigEv, idx, depth + 1);
                    break;
                }
                case LoopNode loop:
                {
                    int idx = AddToken(tokens, $"Ctrl_Loop_{loop.Kind}", depth, parentIdx, EvalConst(loop.Count));
                    ScanNum(loop.Count, idx, depth + 1);
                    foreach (var sub in loop.Body ?? Array.Empty<EffectNode>()) ScanNode(sub, trigEv, idx, depth + 1);
                    break;
                }
                case GrantAbilityNode grant:
                {
                    int idx = AddToken(tokens, "Act_GrantAbility", depth, parentIdx, 1f);
                    ScanAbility(grant.Granted, idx, depth + 1);
                    break;
                }
                default:
                {
                    AddToken(tokens, $"Act_{node.GetType().Name}", depth, parentIdx, 0f);
                    break;
                }
            }
        }

        bool ScanNum(NumExpr expr, int parentIdx, int depth)
        {
            if (expr == null || tokens.Count >= 96) return false;
            bool refsCombo = false;
            if (expr.Op == NumOp.Counter && expr.Counter.IsValid)
            {
                string cn = expr.Counter.Name?.ToLowerInvariant() ?? "";
                AddToken(tokens, $"Num_Ctr_{cn}", depth, parentIdx, 1f);
                consCtr.Add(cn);
                if (cn == "combo") refsCombo = true;
            }
            else if (expr.Op != NumOp.Const)
            {
                AddToken(tokens, $"Num_{expr.Op}", depth, parentIdx, expr.Value);
            }
            foreach (var arg in expr.Args ?? Array.Empty<NumExpr>())
                if (ScanNum(arg, parentIdx, depth + 1)) refsCombo = true;
            if (ScanNum(expr.Then, parentIdx, depth + 1)) refsCombo = true;
            if (ScanNum(expr.Else, parentIdx, depth + 1)) refsCombo = true;
            ScanBool(expr.Cond, parentIdx, depth + 1);
            return refsCombo;
        }

        void ScanBool(BoolExpr b, int parentIdx, int depth)
        {
            if (b == null || b is ConstBoolExpr || tokens.Count >= 96) return;
            switch (b)
            {
                case CompareExpr cmp:
                    int idx = AddToken(tokens, $"Bool_Cmp_{cmp.Op}", depth, parentIdx, EvalConst(cmp.Right));
                    if (ScanNum(cmp.Left, idx, depth + 1) || ScanNum(cmp.Right, idx, depth + 1))
                        roles |= TacticalRole.ComboConditioned;
                    break;
                case AndExpr and:
                    foreach (var it in and.Items) ScanBool(it, parentIdx, depth);
                    break;
                case OrExpr or:
                    foreach (var it in or.Items) ScanBool(it, parentIdx, depth);
                    break;
                case NotExpr not:
                    ScanBool(not.Inner, parentIdx, depth);
                    break;
            }
        }

        void ScanTarget(TargetSpec t, int parentIdx, int depth)
        {
            if (t?.Where == null) return;
            ScanBool(t.Where, parentIdx, depth);
        }

        ScanSubCard(card, rootIdx, 1);
        foreach (var acc in card.AccelerateDefs ?? Array.Empty<CardDef>()) ScanSubCard(acc, rootIdx, 1);
        ScanSubCard(card.CrystallizeDef, rootIdx, 1);
        ScanSubCard(card.CrestDef, rootIdx, 1);
        ScanSubCard(card.FaithDef, rootIdx, 1);

        if (card.BaseCost <= 1) prodCtr.Add("combo");

        return new CardSemanticProfile(
            card.CardId,
            roles,
            traits.ToArray(),
            prodCtr.ToArray(),
            consCtr.ToArray(),
            tokens);
    }

    public static DeckSemanticSummary SummarizeDeck(ConstructedDeck deck, CardPoolRuntime pool,
        IReadOnlyDictionary<int, CardSemanticProfile> cache = null)
    {
        var roleMap = new Dictionary<int, TacticalRole>();
        int totalCards = 0;
        double costSum = 0;
        int comboStormCopies = 0, spellboostPayoffCopies = 0, refillCopies = 0, bossCopies = 0, followerCopies = 0;

        foreach (var (cid, count) in deck.Cards)
        {
            if (!pool.AllCards.TryGetValue(cid, out var def)) continue;
            var prof = cache != null && cache.TryGetValue(cid, out var cached)
                ? cached : AnalyzeCard(def, pool);
            roleMap[cid] = prof.Roles;
            totalCards += count;
            costSum += def.BaseCost * count;
            if (def.Kind == CardKind.Follower) followerCopies += count;
            if (prof.Roles.HasFlag(TacticalRole.ComboScaling) && prof.Roles.HasFlag(TacticalRole.HasStorm))
                comboStormCopies += count;
            if (prof.Roles.HasFlag(TacticalRole.SpellboostPayoff))
                spellboostPayoffCopies += count;
            if (prof.Roles.HasFlag(TacticalRole.RefillsPlayPoints))
                refillCopies += count;
            if (prof.Roles.HasFlag(TacticalRole.TerminalBoss))
                bossCopies += count;
        }

        double avgCost = totalCards > 0 ? costSum / totalCards : 3.5;
        bool hasComboStorm = comboStormCopies >= 2;
        bool hasSpellboost = spellboostPayoffCopies >= 2;
        bool hasBossRefill = bossCopies >= 1 && refillCopies >= 1;

        // 归一化二维行为特征描述符 [0, 1]^2，供 MAP-Elites / CMA-MAE 生态位归档使用
        double paceIdx = Math.Clamp((avgCost - 1.8) / 4.2, 0.0, 1.0);
        double nonFollowerRatio = totalCards > 0 ? 1.0 - (double)followerCopies / totalCards : 0.0;
        double burstIdx = Math.Clamp(nonFollowerRatio * 0.85
            + (comboStormCopies + spellboostPayoffCopies + bossCopies) / 18.0, 0.0, 1.0);

        return new DeckSemanticSummary(roleMap, hasComboStorm, hasSpellboost, hasBossRefill, avgCost, paceIdx, burstIdx);
    }

    public static double ComputePairSynergy(CardSemanticProfile a, CardDef defA, CardSemanticProfile b, CardDef defB)
    {
        if (a.CardId == b.CardId) return 0.35;
        double syn = 0;

        // 生产-消费计数器耦合（增幅、连击、土之印、墓地）
        foreach (var p in a.ProducedCounters)
            if (b.ConsumedCounters.Contains(p, StringComparer.OrdinalIgnoreCase)) syn += 1.4;
        foreach (var p in b.ProducedCounters)
            if (a.ConsumedCounters.Contains(p, StringComparer.OrdinalIgnoreCase)) syn += 1.4;

        // 回手 <-> 连击核心 / 低费入场曲
        if ((a.Roles.HasFlag(TacticalRole.SelfBounce) && b.Roles.HasFlag(TacticalRole.ComboScaling))
            || (b.Roles.HasFlag(TacticalRole.SelfBounce) && a.Roles.HasFlag(TacticalRole.ComboScaling)))
            syn += 2.2;

        // 回满能量点 / 额外回合 <-> 高费制胜终端（深渊之主 + 超越次元天然高耦合！）
        if ((a.Roles.HasFlag(TacticalRole.RefillsPlayPoints) && b.Roles.HasFlag(TacticalRole.TerminalBoss))
            || (b.Roles.HasFlag(TacticalRole.RefillsPlayPoints) && a.Roles.HasFlag(TacticalRole.TerminalBoss)))
            syn += 2.4;

        // 同兵种协同（玛纳利亚、士兵/指挥官、妖精、创造物等）
        if (a.ReferencedTraits.Intersect(b.ReferencedTraits, StringComparer.OrdinalIgnoreCase).Any())
            syn += 0.65;

        return syn;
    }

    private static int AddToken(List<AstTokenNode> list, string kind, int depth, int parent, float val)
    {
        int idx = list.Count;
        list.Add(new AstTokenNode(kind, depth, parent, val));
        return idx;
    }

    private static float EvalConst(NumExpr expr)
        => expr is { Op: NumOp.Const } ? expr.Value : 0f;
}
