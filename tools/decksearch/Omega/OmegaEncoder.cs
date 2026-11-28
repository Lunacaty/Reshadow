using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Lang;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record ExportedAstToken(int TypeId, int Depth, int ParentIdx, float Value);
internal sealed record ExportedCardEntry(
    int Index,
    int CardId,
    string Name,
    string Clan,
    int ClanIdx,
    int KindIdx,
    int BaseCost,
    int BaseAtk,
    int BaseLife,
    bool IsToken,
    double PaceRole,
    double BurstRole,
    ExportedAstToken[] Tokens,
    string OrderedRules,
    string RuleDescription);

internal sealed record ExportedAstBank(
    string PoolId,
    string[] Clans,
    Dictionary<string, int> TokenVocab,
    ExportedCardEntry[] Cards);

/// <summary>
/// 符号 AST 词表构建与全阶段状态张量编码器（覆盖 MainPhase / Mulligan / PendingChoice）：
/// C# 与 PyTorch 共享严格一致的固定步幅张量契约，零隐藏信息泄露，零具体卡号硬编码。
/// </summary>
internal sealed class OmegaEncoder
{
    public const int MaxEntityTokens = 48;
    /// <summary>
    /// 实体特征维度。槽 0..27 是原契约（24..27 为暗牌槽位专用，feats[0,24] 兼作阶段标志）；
    /// 槽 28/29 是第十轮新增的信仰/纹章面板特征，**必须追加在 28 之后** ——
    /// 挪动 24..27 会让暗牌槽位与阶段判定静默错位。
    /// 与 omega_core.py 的 FEAT_DIM 严格对应，改一处必须同步改另一处。
    /// </summary>
    public const int EntityFeatureDim = 30;
    /// <summary>暗牌槽位特征区的起始下标（与 omega_core.py 的 SLOT_FEAT_START 对应）。</summary>
    public const int SlotFeatStart = 24;
    /// <summary>信仰/纹章面板当前值（信仰值、纹章层数/倒计时）。</summary>
    public const int FeatCrestPanelValue = 28;
    /// <summary>信仰/纹章区分位：1 = 信仰，0 = 纹章（仅对纹章区实体有意义）。</summary>
    public const int FeatCrestIsFaith = 29;
    public const int MaxActions = 64;
    public const int ActionFeatureDim = 8;

    public const byte KindSelectTarget = 8;
    public const byte KindSelectModeOrCard = 9;
    public const byte KindMulliganKeep = 10;
    public const byte KindMulliganToss = 11;

    public static readonly string[] CanonicalClans =
        ["中立", "精灵", "皇家护卫", "巫师", "龙族", "梦魇", "主教", "超越者"];

    private readonly CardPoolRuntime _pool;
    private readonly Dictionary<int, int> _cardIdToIdx = new();
    private readonly int[] _idxToCardId;
    private readonly CardDef[] _idxToDef;
    private readonly Dictionary<string, int> _vocab = new(StringComparer.Ordinal);
    private readonly ExportedCardEntry[] _entries;
    private readonly Dictionary<int, CardSemanticProfile> _profiles = new();

    public int NumCards => _entries.Length;
    public IReadOnlyDictionary<int, int> CardIdToIndex => _cardIdToIdx;
    public IReadOnlyList<int> IndexToCardId => _idxToCardId;
    public IReadOnlyList<CardDef> IndexToDef => _idxToDef;
    public IReadOnlyDictionary<int, CardSemanticProfile> SemanticProfiles => _profiles;

    public OmegaEncoder(CardPoolRuntime pool, IReadOnlyDictionary<string, int> baseTokenVocab = null)
    {
        _pool = pool;
        _vocab["PAD"] = 0;
        _vocab["UNK"] = 1;

        var seedVocab = baseTokenVocab ?? TryLoadCanonicalBaseVocab();
        if (seedVocab != null)
        {
            foreach (var kv in seedVocab.OrderBy(x => x.Value))
                if (!_vocab.ContainsKey(kv.Key))
                    _vocab[kv.Key] = kv.Value;
        }

        // 新 Token 的 ID 必须严格大于所有已存在 ID。
        // 旧实现用 _vocab.Count 分配，这在种子词表编号连续时恰好成立；
        // 一旦种子词表存在任何空洞（max(Values) >= Count），新 Token 就会
        // 直接占用已有 ID 的嵌入槽位，把两个不同 Token 悄悄映射成同一个向量。
        int nextTid = _vocab.Count == 0 ? 0 : _vocab.Values.Max() + 1;

        var orderedCards = pool.AllCards.Values
            .OrderBy(c => c.CardId)
            .ToArray();

        _idxToCardId = new int[orderedCards.Length];
        _idxToDef = new CardDef[orderedCards.Length];
        _entries = new ExportedCardEntry[orderedCards.Length];

        for (int i = 0; i < orderedCards.Length; i++)
        {
            var c = orderedCards[i];
            _cardIdToIdx[c.CardId] = i;
            _idxToCardId[i] = c.CardId;
            _idxToDef[i] = c;

            var prof = AstCardRoleScanner.AnalyzeCard(c, pool);
            _profiles[c.CardId] = prof;

            var expTokens = new ExportedAstToken[prof.AstTokens.Count];
            for (int t = 0; t < prof.AstTokens.Count; t++)
            {
                var tk = prof.AstTokens[t];
                if (!_vocab.TryGetValue(tk.TokenKind, out int tid))
                {
                    tid = nextTid++;
                    _vocab[tk.TokenKind] = tid;
                }
                expTokens[t] = new ExportedAstToken(tid, Math.Clamp(tk.Depth, 0, 15), tk.ParentIndex, tk.NumericValue);
            }

            string clanName = c.Clan.IsValid ? (c.Clan.Name ?? "中立") : "中立";
            int clanIdx = Math.Max(0, Array.FindIndex(CanonicalClans, x => string.Equals(x, clanName, StringComparison.OrdinalIgnoreCase)));
            double pace = Math.Clamp((c.BaseCost - 1.5) / 7.0, 0.0, 1.0);
            double burst = ((prof.Roles & (TacticalRole.ComboScaling | TacticalRole.SpellboostPayoff
                | TacticalRole.RefillsPlayPoints | TacticalRole.TerminalBoss | TacticalRole.HasStorm)) != 0) ? 1.0 : 0.0;

            _entries[i] = new ExportedCardEntry(
                i, c.CardId, Arena.CardName(c) ?? c.Name, clanName, clanIdx, (int)c.Kind,
                c.BaseCost, c.BaseAttack, c.BaseLife, c.IsToken, pace, burst, expTokens, OrderedRules(c), null);
        }
    }

    internal static string OrderedRules(CardDef card)
    {
        string rules = AstCanonicalPrinter.PrintCard(card).Replace("\r\n", "\n", StringComparison.Ordinal);
        int body = rules.IndexOf('\n');
        int attributes = rules.LastIndexOf(" (", (body < 0 ? rules.Length : body) - 1, StringComparison.Ordinal);
        if (attributes < 0) throw new InvalidDataException($"Canonical card {card.CardId} has no attribute header.");
        // The outer name and card number are identity, not executable semantics.
        rules = rules[attributes..].Trim();
        return System.Text.RegularExpressions.Regex.Replace(rules,
            @"(?m)^(\s+(?:crest|faith|accelerate|crystallize)) #\d+(?= \(cost=)", "$1");
    }

    public ExportedAstBank BuildAstBank()
    {
        var printer = new ChineseCardPrinter(_pool.Glossary);
        return new(_pool.PoolId, CanonicalClans, _vocab, _entries.Select((entry, i) =>
            entry with { RuleDescription = printer.PrintCardBody(_idxToDef[i]) }).ToArray());
    }

    public void SaveAstBankJson(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        File.WriteAllText(filePath, JsonSerializer.Serialize(BuildAstBank(), SearchSettings.JsonOptions));
    }

    public void SaveBaseVocabJson(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        var payload = new
        {
            poolId = _pool.PoolId,
            tokenVocab = _vocab,
            baseCardIds = _idxToCardId,
        };
        File.WriteAllText(filePath, JsonSerializer.Serialize(payload, SearchSettings.JsonOptions));
    }

    public EncodedObservation EncodeMainPhase(
        MatchRunner runner,
        IReadOnlyList<PlayerAction> legalActions,
        int viewer,
        PublicHandTracker handTracker = null,
        HashSet<int> maskedZeroShotCardIds = null)
    {
        var s = runner.State;
        var own = s.Players[viewer];
        var foe = s.Players[1 - viewer];

        var (cardIndices, padMask, feats, entityIdToToken, ownDeckBag, obsOppBag, foeClanIdx, _) =
            EncodeCommonTokens(s, runner, viewer, phaseCode: 0f, handTracker, maskedZeroShotCardIds);

        int availPp = s.ReadCounter(viewer, s.Schema.Counter("pp")) + own.BonusPp;
        bool has(RuntimeEntity e, string k) => e != null && s.HasEffectiveKeyword(e, s.Schema.Keyword(k));
        bool foeDamageReduced = has(foe.Leader, "immune_damage") || has(foe.Leader, "immune_combat_damage")
            || has(foe.Leader, "damage_cap") || s.QueryDamageModifiers(foe.Leader).Any();
        bool foeLeaderBarrier = has(foe.Leader, "barrier");
        int foeFollowerCount = foe.Board.Count(e => e.Def?.Kind == CardKind.Follower);
        int foeBoardAtk = foe.Board.Where(e => e.Def?.Kind == CardKind.Follower && !has(e, "cannot_attack"))
            .Sum(e => Math.Max(0, e.Attack));
        int ownWardLife = own.Board.Where(e => e.Def?.Kind == CardKind.Follower && has(e, "ward"))
            .Sum(e => Math.Max(0, e.Life));
        bool underLethalThreat = foeBoardAtk - ownWardLife >= own.Leader.Life || own.Leader.Life <= 7;

        bool hasUnplayedBoss = own.Hand.Concat(own.Deck)
            .Any(e => e.Def != null && _profiles.TryGetValue(e.Def.CardId, out var pr) && pr.Roles.HasFlag(TacticalRole.TerminalBoss));
        bool hasComboStormInHandOrDeck = own.Hand.Concat(own.Deck)
            .Any(e => e.Def != null && _profiles.TryGetValue(e.Def.CardId, out var pr)
                && pr.Roles.HasFlag(TacticalRole.ComboScaling) && pr.Roles.HasFlag(TacticalRole.HasStorm));
        int playableCards = legalActions.Count(a => a.Kind == PlayerActionKind.PlayCard);
        int readyAttacks = legalActions.Count(a => a.Kind == PlayerActionKind.Attack);

        // 计算场面多随从合力斩杀可见度（完全基于当前合法动作的公开场面算术，消除0搜索单步网络看不到多随从总场攻斩杀的盲区）
        var faceAttackDamages = legalActions
            .Where(a => a.Kind == PlayerActionKind.Attack && a.Target?.Zone == ZoneRef.Leader && a.Subject != null)
            .Select(a => has(a.Subject, "combat_damage_by_life") ? Math.Max(0, a.Subject.Life) : Math.Max(0, a.Subject.Attack))
            .OrderBy(d => d)
            .ToArray();
        int totalVisibleFaceDmg = faceAttackDamages.Sum();
        if (foeLeaderBarrier && faceAttackDamages.Length > 0)
            totalVisibleFaceDmg -= faceAttackDamages[0];
        bool teamHasImmediateFaceLethal = !foeDamageReduced && faceAttackDamages.Length > 0 && totalVisibleFaceDmg >= foe.Leader.Life;
        int minFacePopDmg = faceAttackDamages.Length > 0 ? faceAttackDamages[0] : 0;

        // 若敌方有守护挡脸，估算过墙后剩余可打脸总伤害
        int enemyWardEffectiveHp = foe.Board
            .Where(e => e.Def?.Kind == CardKind.Follower && has(e, "ward") && !has(e, "ambush") && !has(e, "intimidate"))
            .Sum(e => e.Life + (has(e, "barrier") ? 2 : 0));
        int allReadyCanHitFaceSum = own.Board
            .Where(e => e.Def?.Kind == CardKind.Follower && runner.Combat.CanAttackIgnoringWard(e, foe.Leader))
            .Sum(e => has(e, "combat_damage_by_life") ? Math.Max(0, e.Life) : Math.Max(0, e.Attack));
        bool teamHasThroughWardLethal = !foeDamageReduced && enemyWardEffectiveHp > 0
            && (allReadyCanHitFaceSum - enemyWardEffectiveHp) >= foe.Leader.Life;

        feats[25] = Math.Clamp((float)Math.Max(totalVisibleFaceDmg, allReadyCanHitFaceSum - enemyWardEffectiveHp) / Math.Max(1, foe.Leader.Life), 0f, 1.5f);

        int actCount = Math.Min(legalActions.Count, MaxActions);
        var actKind = new byte[MaxActions];
        var actSrc = new byte[MaxActions];
        var actDst = new byte[MaxActions];
        var actValid = new bool[MaxActions];
        var actFeats = new float[MaxActions * ActionFeatureDim];
        int nonReservedPlayable = 0;

        for (int a = 0; a < actCount; a++)
        {
            var act = legalActions[a];
            actValid[a] = true;
            actKind[a] = (byte)act.Kind;
            actSrc[a] = (byte)(act.Subject != null && entityIdToToken.TryGetValue(act.Subject.EntityId, out int st) ? st : 0);
            if (act.Target != null && entityIdToToken.TryGetValue(act.Target.EntityId, out int dt))
                actDst[a] = (byte)dt;
            else if (act.Materials is { Count: > 0 } && entityIdToToken.TryGetValue(act.Materials[0].EntityId, out int mt))
                actDst[a] = (byte)mt;
            else
                actDst[a] = 0;

            int af = a * ActionFeatureDim;
            var subj = act.Subject;
            var targ = act.Target;
            var subjRoles = subj?.Def != null && _profiles.TryGetValue(subj.Def.CardId, out var sp)
                ? sp.Roles : TacticalRole.None;

            switch (act.Kind)
            {
                case PlayerActionKind.PlayCard when subj != null:
                {
                    var (playMode, dispCost) = runner.EvaluateHandCardPresentation(viewer, subj, isMyActiveTurn: true);
                    int cost = playMode != TurnRunner.HandPlayMode.Unplayable ? dispCost : s.EffectiveCost(subj);
                    bool playedAsAltNonFollower = playMode is TurnRunner.HandPlayMode.Accelerate or TurnRunner.HandPlayMode.Crystallize;
                    actFeats[af + 0] = cost / 10f;
                    actFeats[af + 6] = availPp > 0 ? Math.Clamp((float)cost / availPp, 0f, 1.2f) : 1f;
                    if (!playedAsAltNonFollower && subjRoles.HasFlag(TacticalRole.HasStorm))
                        actFeats[af + 1] = Math.Clamp((float)Math.Max(1, subj.Attack + s.ReadCounter(viewer, s.Schema.Counter("combo")) * (subjRoles.HasFlag(TacticalRole.ComboScaling) ? 1 : 0)) / Math.Max(1, foe.Leader.Life), 0f, 1.5f);
                    if (subjRoles.HasFlag(TacticalRole.SingleRemoval) || subjRoles.HasFlag(TacticalRole.BoardAoeClear))
                        actFeats[af + 2] = foeFollowerCount > 0 ? Math.Min(1.2f, foeFollowerCount * 0.35f) : -0.6f;

                    // 通用符号 AST 角色保留/释放特征（完全基于 CardDef AST 扫描角色，无任何卡号硬编码）
                    bool bossPlayableInHand = own.Hand.Any(h => h != subj && h.Def != null && s.EffectiveCost(h) <= availPp
                        && _profiles.TryGetValue(h.Def.CardId, out var hp) && hp.Roles.HasFlag(TacticalRole.TerminalBoss));
                    bool zeroRefillInHand = own.Hand.Any(h => h != subj && h.Def != null && s.EffectiveCost(h) == 0
                        && _profiles.TryGetValue(h.Def.CardId, out var rp) && rp.Roles.HasFlag(TacticalRole.RefillsPlayPoints));

                    float retention = 0f;
                    if (cost == 0 && hasComboStormInHandOrDeck && foe.Leader.Life > 10 && !subjRoles.HasFlag(TacticalRole.RefillsPlayPoints))
                        retention -= 0.9f; // 早期手握0费连击组件倾向保留蓄爆
                    if (!playedAsAltNonFollower && subjRoles.HasFlag(TacticalRole.ComboScaling) && subjRoles.HasFlag(TacticalRole.HasStorm) && foe.Leader.Life > 9 && s.ReadCounter(viewer, s.Schema.Counter("combo")) < 3)
                        retention -= 0.8f;
                    if (!playedAsAltNonFollower && subjRoles.HasFlag(TacticalRole.TerminalBoss) && zeroRefillInHand)
                        retention += 1.2f; // 手握0费回费法术时优先拍下高费终端再回费续航
                    if (subjRoles.HasFlag(TacticalRole.RefillsPlayPoints))
                    {
                        if (bossPlayableInHand || (hasUnplayedBoss && s.ReadCounter(viewer, s.Schema.Counter("max_pp")) < 10 && !own.Board.Any(b => b.Def != null && _profiles.TryGetValue(b.Def.CardId, out var bp) && bp.Roles.HasFlag(TacticalRole.TerminalBoss))))
                            retention -= 1.2f;
                        else if (availPp <= 2 && s.ReadCounter(viewer, s.Schema.Counter("max_pp")) >= 8)
                            retention += 1.15f;
                    }
                    if (subjRoles.HasFlag(TacticalRole.BoardAoeClear) && (subj.Def?.BaseCost ?? 0) >= 5 && foeFollowerCount <= 1 && !underLethalThreat)
                        retention -= 0.95f;
                    if (underLethalThreat && (subjRoles.HasFlag(TacticalRole.HasWard) || subjRoles.HasFlag(TacticalRole.HealsLeader) || subjRoles.HasFlag(TacticalRole.BoardAoeClear)))
                        retention += 1.1f;
                    if (subjRoles.HasFlag(TacticalRole.SetsEnemyLeaderLowLife) && foe.Leader.Life > 5)
                        retention += 1.2f;
                    if (retention >= -0.4f) nonReservedPlayable++;
                    else actFeats[af + 6] = -0.5f;
                    actFeats[af + 5] = retention;
                    actFeats[af + 7] = (!playedAsAltNonFollower && subj.Def?.Kind == CardKind.Follower)
                        ? Math.Clamp((subj.Attack * 0.8f + subj.Life * 0.5f + cost * 0.35f) / 10f, 0f, 1.4f)
                        : (foeFollowerCount > 0 ? 0.65f : 0.2f);
                    break;
                }
                case PlayerActionKind.Attack when subj != null && targ != null:
                {
                    int dmg = has(subj, "combat_damage_by_life") ? Math.Max(0, subj.Life) : Math.Max(0, subj.Attack);
                    actFeats[af + 0] = dmg / 10f;
                    if (targ.Zone == ZoneRef.Leader)
                    {
                        float effDmg = (foeLeaderBarrier || foeDamageReduced) ? 0f : dmg;
                        if (teamHasImmediateFaceLethal)
                        {
                            // 多随从合力斩杀已成立：若有屏障先用最小攻击随从破盾，否则全员直击主战者
                            actFeats[af + 1] = (!foeLeaderBarrier || dmg == minFacePopDmg) ? 1.5f : 0.9f;
                        }
                        else
                        {
                            actFeats[af + 1] = Math.Clamp(effDmg / Math.Max(1f, foe.Leader.Life), 0f, 1.5f);
                        }
                        actFeats[af + 4] = foeLeaderBarrier ? (dmg <= 2 ? 0.8f : 0.2f) : 0f;
                    }
                    else
                    {
                        bool tBarrier = has(targ, "barrier");
                        bool tWard = has(targ, "ward");
                        bool sBane = has(subj, "bane");
                        bool tBane = has(targ, "bane");
                        bool sBarrier = has(subj, "barrier");
                        int tDmg = has(targ, "combat_damage_by_life") ? Math.Max(0, targ.Life) : Math.Max(0, targ.Attack);

                        bool kills = !tBarrier && (sBane || dmg >= targ.Life);
                        bool survives = subj.IsSuperEvolved || sBarrier || (!tBane && subj.Life > tDmg);
                        float tradeNet = ((kills ? (tDmg * 0.8f + targ.Life * 0.5f + 1.5f) : dmg * 0.25f)
                                        - (survives ? 0.2f : (dmg * 0.8f + subj.Life * 0.5f + 1.0f))) / 8f;
                        actFeats[af + 2] = kills ? 1f : (tBarrier ? 0f : Math.Clamp((float)dmg / Math.Max(1, targ.Life), 0f, 0.9f));
                        actFeats[af + 3] = survives ? 1f : Math.Clamp(tradeNet, -1f, 0.85f);
                        actFeats[af + 4] = (tWard ? (teamHasThroughWardLethal ? 1.3f : 0.65f) : 0f)
                            + (tBarrier ? (dmg <= 2 ? 0.75f : 0.15f) : 0f)
                            + (kills && sBane && targ.Life >= 5 ? 0.65f : 0f);
                        if (teamHasImmediateFaceLethal && !tWard)
                            actFeats[af + 5] = -1.1f; // 已具备直接打脸斩杀时，严防误去解无关随从！
                        // 二代超进化击破随从溢出 1 点主战者伤害信号
                        if (kills && subj.IsSuperEvolved && !foeLeaderBarrier && !foeDamageReduced)
                            actFeats[af + 1] = Math.Clamp(1f / Math.Max(1f, foe.Leader.Life), 0f, 1.5f);
                    }
                    break;
                }
                case PlayerActionKind.Evolve:
                case PlayerActionKind.SuperEvolve:
                {
                    bool isSep = act.Kind == PlayerActionKind.SuperEvolve;
                    actFeats[af + 0] = isSep ? 0.3f : 0.2f;
                    bool canAlreadyHitFace = subj != null && runner.Combat.CanAttack(subj, foe.Leader, out _);
                    int boost = isSep ? 3 : 2;
                    if (canAlreadyHitFace && !foeLeaderBarrier && !foeDamageReduced)
                        actFeats[af + 1] = Math.Clamp((Math.Max(0, subj!.Attack) + boost) / Math.Max(1f, foe.Leader.Life), 0f, 1.5f);
                    else if (isSep && foeFollowerCount > 0 && foe.Leader.Life == 1 && !foeLeaderBarrier)
                        actFeats[af + 1] = 1.1f; // 超进化突进撞墙飞脸1血斩杀信号
                    actFeats[af + 7] = (foeFollowerCount > 0 ? 0.5f : 0f)
                        + (isSep && subjRoles.HasFlag(TacticalRole.HasSuperEvolveSkill) ? 0.6f : 0f)
                        + (canAlreadyHitFace ? 0.4f : 0f);
                    break;
                }
                case PlayerActionKind.UseExtraPp:
                {
                    int nextPp = availPp + 1;
                    bool unlocksPlay = own.Hand.Any(h => h.Def != null && s.EffectiveCost(h) == nextPp)
                        || own.Hand.Count(h => h.Def != null && s.EffectiveCost(h) <= nextPp / 2) >= 2;
                    actFeats[af + 0] = 0.5f;
                    actFeats[af + 6] = unlocksPlay ? 0.85f : -0.3f;
                    break;
                }
                case PlayerActionKind.FuseCards:
                {
                    int mCnt = act.Materials?.Count ?? 1;
                    actFeats[af + 0] = Math.Min(4, mCnt) / 4f;
                    int playableMat = act.Materials?.Count(m => m.Def != null && m.Def.Kind == CardKind.Follower && s.EffectiveCost(m) <= availPp) ?? 0;
                    actFeats[af + 6] = playableMat == 0 ? 0.5f : -0.4f * playableMat;
                    break;
                }
                case PlayerActionKind.EngageAmulet:
                {
                    actFeats[af + 0] = 0.25f;
                    actFeats[af + 6] = 0.5f;
                    break;
                }
                case PlayerActionKind.EndTurn:
                    break;
            }
        }

        // 在所有 PlayCard 的保留/释放信号统计完毕后再回填 EndTurn 边特征，消除对 EndTurn 排列位置的隐式依赖
        for (int a = 0; a < actCount; a++)
        {
            if (legalActions[a].Kind != PlayerActionKind.EndTurn) continue;
            int af = a * ActionFeatureDim;
            actFeats[af + 0] = availPp / 10f;
            if (nonReservedPlayable == 0 && readyAttacks == 0 && playableCards > 0)
            {
                actFeats[af + 5] = 0.95f;
                actFeats[af + 6] = 0.55f;
            }
            else
            {
                actFeats[af + 6] = -Math.Min(5, nonReservedPlayable + readyAttacks) / 5f;
            }
        }

        return new EncodedObservation(
            CardIndices: cardIndices,
            PadMask: padMask,
            EntityFeatures: feats,
            OwnDeckBag: ownDeckBag,
            ObservedOppBag: obsOppBag,
            OpponentClanIdx: (byte)foeClanIdx,
            ActionCount: actCount,
            ActionKinds: actKind,
            ActionSrcTokens: actSrc,
            ActionDstTokens: actDst,
            ActionFeatures: actFeats,
            LegalActionMask: actValid);
    }

    /// <summary>
    /// 编码起手换牌阶段（Mulligan）：每张起手牌生成一对指针动作 [Keep_k, Toss_k] 指向 [MY_DECK_CTX]，
    /// 使 ReshadowOmegaModel 基于整副牌库构成上下文原生决策非对称留牌（如增幅套留 18 费超越换 10 费深渊）。
    /// </summary>
    public EncodedObservation EncodeMulligan(
        BattleState s,
        int viewer,
        HashSet<int> maskedZeroShotCardIds = null)
    {
        var own = s.Players[viewer];
        var (cardIndices, padMask, feats, entityIdToToken, ownDeckBag, obsOppBag, foeClanIdx, _) =
            EncodeCommonTokens(s, null, viewer, phaseCode: 1f, null, maskedZeroShotCardIds);

        bool hasEarlyFollower = own.Hand.Any(e => e.Def is { Kind: CardKind.Follower, BaseCost: <= 2 });
        bool deckHasSpellboost = own.Hand.Concat(own.Deck).Count(e => e.Def != null && _profiles.TryGetValue(e.Def.CardId, out var p) && p.Roles.HasFlag(TacticalRole.SpellboostDriver)) >= 6;
        bool deckHasComboStorm = own.Hand.Concat(own.Deck).Any(e => e.Def != null && _profiles.TryGetValue(e.Def.CardId, out var p) && p.Roles.HasFlag(TacticalRole.ComboScaling) && p.Roles.HasFlag(TacticalRole.HasStorm));

        int handCount = Math.Min(own.Hand.Count, MaxActions / 2);
        int actCount = handCount * 2;
        var actKind = new byte[MaxActions];
        var actSrc = new byte[MaxActions];
        var actDst = new byte[MaxActions];
        var actValid = new bool[MaxActions];
        var actFeats = new float[MaxActions * ActionFeatureDim];

        var seenIds = new HashSet<int>();
        for (int k = 0; k < handCount; k++)
        {
            var h = own.Hand[k];
            byte hTok = (byte)(entityIdToToken.TryGetValue(h.EntityId, out int t) ? t : 0);
            var roles = h.Def != null && _profiles.TryGetValue(h.Def.CardId, out var pr) ? pr.Roles : TacticalRole.None;
            int baseCost = h.Def?.BaseCost ?? 0;
            bool isDup = h.Def != null && !seenIds.Add(h.Def.CardId);

            float keepCurveSignal = baseCost <= 2 && h.Def?.Kind == CardKind.Follower ? 0.9f
                : baseCost == 3 && h.Def?.Kind == CardKind.Follower && !hasEarlyFollower && !roles.HasFlag(TacticalRole.ComboScaling) ? 0.35f
                : -0.6f;
            float keepSynergySignal = (!isDup && roles.HasFlag(TacticalRole.SpellboostPayoff)) ? 1.2f
                : (baseCost <= 2 && roles.HasFlag(TacticalRole.SpellboostDriver) && deckHasSpellboost) ? 0.7f
                : (baseCost <= 2 && roles.HasFlag(TacticalRole.SpawnsCheapTokens) && deckHasComboStorm) ? 0.65f
                : roles.HasFlag(TacticalRole.TerminalBoss) ? -1.1f
                : 0f;

            // Keep_k action at 2*k
            int iKeep = 2 * k;
            actValid[iKeep] = true;
            actKind[iKeep] = KindMulliganKeep;
            actSrc[iKeep] = hTok;
            actDst[iKeep] = 2; // [MY_DECK_CTX]
            actFeats[iKeep * ActionFeatureDim + 0] = baseCost / 10f;
            actFeats[iKeep * ActionFeatureDim + 5] = keepSynergySignal;
            actFeats[iKeep * ActionFeatureDim + 6] = keepCurveSignal;

            // Toss_k action at 2*k + 1
            int iToss = 2 * k + 1;
            actValid[iToss] = true;
            actKind[iToss] = KindMulliganToss;
            actSrc[iToss] = hTok;
            actDst[iToss] = 2;
            actFeats[iToss * ActionFeatureDim + 0] = baseCost / 10f;
            actFeats[iToss * ActionFeatureDim + 5] = -keepSynergySignal;
            actFeats[iToss * ActionFeatureDim + 6] = -keepCurveSignal;
        }

        return new EncodedObservation(
            cardIndices, padMask, feats, ownDeckBag, obsOppBag, (byte)foeClanIdx,
            actCount, actKind, actSrc, actDst, actFeats, actValid);
    }

    /// <summary>
    /// 编码结算期抉择/选目标阶段（PendingChoice）：
    /// 为非场面分支（SelectMode / DiscoverCard / PlayVariant）动态注入 [CHOICE_CANDS] 虚拟 Token，
    /// 由统一指针注意力动作头直接对各候选评分。
    /// </summary>
    public EncodedObservation EncodePendingChoice(
        MatchRunner runner,
        PendingChoice prompt,
        IReadOnlyList<int> distinctCandidates,
        HashSet<int> maskedZeroShotCardIds = null,
        PublicHandTracker handTracker = null)
    {
        var s = runner.State;
        int viewer = prompt.PlayerId;
        var own = s.Players[viewer];
        var foe = s.Players[1 - viewer];

        var (cardIndices, padMask, feats, entityIdToToken, ownDeckBag, obsOppBag, foeClanIdx, cursor) =
            EncodeCommonTokens(s, runner, viewer, phaseCode: 2f, handTracker, maskedZeroShotCardIds);

        var sourceEntity = runner.PreAction?.Subject;
        if (sourceEntity == null && runner.Vm.Frames.LastOrDefault()?.Scope.Source is { } srcRef)
            sourceEntity = s.GetLive(srcRef.EntityId, srcRef.EntrySerial);
        byte srcTok = (byte)(sourceEntity != null && entityIdToToken.TryGetValue(sourceEntity.EntityId, out int st) ? st : 0);
        var srcRoles = sourceEntity?.Def != null && _profiles.TryGetValue(sourceEntity.Def.CardId, out var sp) ? sp.Roles : TacticalRole.None;

        // 模式分支候选的选择界面有两套来源，必须都覆盖：
        //   · VM 结算中途（Vm.Frames 非空）：当前帧 IP 指向的 BranchModeNode；
        //   · 发动前预选（PreAction，Vm.Frames 为空）：由 PreChoiceInspector 从卡面 AST 直接扫出来的
        //     BranchModeNode —— 这里若只看 Vm.Frames，所有预选模式候选的 aid/harm/aoe 特征会整体退化为 0，
        //     网络在「先选模式再扣费上场」这条主路径上完全看不到分支效果差异。
        var frame = runner.Vm.Frames.LastOrDefault();
        var branches = (frame != null && frame.Ip >= 0 && frame.Ip < frame.Code.Count
            ? frame.Code[frame.Ip] as BranchModeNode : null)?.Options
            ?? ResolvePreActionModeOptions(runner, sourceEntity, prompt.Kind);

        // 必须包含 ZoneRef.Deck：牌库定向检索（「检视牌库选一张」）的候选实体就住在牌库里，
        // 漏掉它会让 allZoneEntities.TryGetValue 恒为 false，所有检索候选的 dstTok=0、
        // actFeats 全 0 —— 网络与教师看到的是一堆完全相同的空候选，只能盲拿第一张。
        var allZoneEntities = new[] { ZoneRef.Board, ZoneRef.Hand, ZoneRef.Cemetery, ZoneRef.Banished, ZoneRef.Leader, ZoneRef.ExArea, ZoneRef.CrestArea, ZoneRef.Deck }
            .SelectMany(z => s.EnumerateZone(z, -1))
            .GroupBy(e => e.EntityId)
            .ToDictionary(g => g.Key, g => g.First());

        // 现在牌库进入了查找表，可见性守卫就成了硬要求：敌方牌库/暗手牌/未公开 ExArea
        // 的实体绝不能被当成「可见目标」去读真实卡号与攻防。
        // 这里预取 handTracker 已合法锚定的敌方明牌实体（公开回手 / 公开衍生入手）。
        var foeKnownEntityIds = new HashSet<int>();
        if (handTracker != null)
        {
            var views = handTracker.SnapshotHandViews(s, runner?.IsWaitingForInput == true && runner.PreAction == null);
            var foeHand = s.Players[1 - viewer].Hand;
            for (int i = 0; i < foeHand.Count && i < views.Length; i++)
                if (views[i]?.KnownCardId != null)
                    foeKnownEntityIds.Add(foeHand[i].EntityId);
        }

        int availPp = s.ReadCounter(viewer, s.Schema.Counter("pp")) + own.BonusPp;
        bool has(RuntimeEntity e, string k) => e != null && s.HasEffectiveKeyword(e, s.Schema.Keyword(k));
        int foeBoardAtk = foe.Board.Where(e => e.Def?.Kind == CardKind.Follower && !has(e, "cannot_attack")).Sum(e => Math.Max(0, e.Attack));
        int ownWardLife = own.Board.Where(e => e.Def?.Kind == CardKind.Follower && has(e, "ward")).Sum(e => Math.Max(0, e.Life));

        int actCount = Math.Min(distinctCandidates.Count, MaxActions);
        var actKind = new byte[MaxActions];
        var actSrc = new byte[MaxActions];
        var actDst = new byte[MaxActions];
        var actValid = new bool[MaxActions];
        var actFeats = new float[MaxActions * ActionFeatureDim];

        for (int a = 0; a < actCount; a++)
        {
            int cid = distinctCandidates[a];
            actValid[a] = true;
            actSrc[a] = srcTok;
            int af = a * ActionFeatureDim;

            if (prompt.Kind is ChoiceKind.SelectMode or ChoiceKind.DiscoverCard or ChoiceKind.PlayVariant)
            {
                actKind[a] = KindSelectModeOrCard;
                int candTok = cursor < MaxEntityTokens ? cursor++ : 0;
                actDst[a] = (byte)candTok;
                if (candTok > 0)
                {
                    padMask[candTok] = false;
                    int co = candTok * EntityFeatureDim;
                    feats[co + 0] = 10f; // [CHOICE_CAND]
                    if (prompt.Kind != ChoiceKind.SelectMode && _cardIdToIdx.TryGetValue(cid, out int dIdx))
                    {
                        cardIndices[candTok] = MapCardIdx(cid, dIdx, maskedZeroShotCardIds);
                        var def = _idxToDef[dIdx];
                        feats[co + 2] = def.BaseCost / 10f;
                        feats[co + 4] = def.BaseAttack / 10f;
                        feats[co + 5] = def.BaseLife / 10f;
                    }
                    else if (branches != null && cid >= 0 && cid < branches.Count)
                    {
                        var (aid, harm, _, _, _) = AnalyzeModeBranch(s, viewer, sourceEntity, branches[cid]);
                        feats[co + 4] = (float)(harm / 10.0);
                        feats[co + 5] = (float)(aid / 10.0);
                    }
                }

                // 无论候选是否溢出 48 实体槽上限，均在边特征 actFeats 中写入完整战术属性，杜绝溢出至 Token 0 时多候选塌缩为同向量
                if (prompt.Kind != ChoiceKind.SelectMode && _cardIdToIdx.TryGetValue(cid, out int cardIdxForFeat))
                {
                    var def = _idxToDef[cardIdxForFeat];
                    var dRoles = _profiles.TryGetValue(cid, out var dp) ? dp.Roles : TacticalRole.None;
                    actFeats[af + 0] = 1f;
                    actFeats[af + 1] = def.BaseCost / 10f;
                    actFeats[af + 2] = def.BaseAttack / 10f;
                    actFeats[af + 3] = def.BaseLife / 10f;
                    actFeats[af + 4] = (int)def.Kind / 4f;
                    actFeats[af + 5] = def.BaseCost <= availPp ? 0.8f : -0.25f;
                    actFeats[af + 6] = (dRoles & (TacticalRole.HasStorm | TacticalRole.TerminalBoss | TacticalRole.SetsEnemyLeaderLowLife)) != 0 ? 1f : 0f;
                    // 战术角色位必须全部压在 ActionFeatureDim = 8 的边特征槽内：
                    // 越界写到 af+8..af+15 会串进下一个动作的 af+0..af+7，并在 a = 63 时直接抛 IndexOutOfRangeException。
                    actFeats[af + 7] = PackRoleFlags(dRoles);
                }
                else if (branches != null && cid >= 0 && cid < branches.Count)
                {
                    var (aid, harm, aoeDmg, singleDmg, healAmt) = AnalyzeModeBranch(s, viewer, sourceEntity, branches[cid]);
                    // AOE 清场：按真实「全场」语义统计能被清掉的敌方随从。
                    int clearedByAoe = aoeDmg > 0
                        ? foe.Board.Where(e => e.Def?.Kind == CardKind.Follower && e.Life <= aoeDmg && !has(e, "barrier")).Count()
                        : 0;
                    // 单体解场：最多只能解掉 **1 个** 敌方随从（旧实现把它当全场 AOE 统计）。
                    int clearedBySingle = singleDmg > 0
                        ? (foe.Board.Any(e => e.Def?.Kind == CardKind.Follower && e.Life <= singleDmg && !has(e, "barrier")) ? 1 : 0)
                        : 0;
                    int clearedCount = Math.Min(foe.Board.Count, clearedByAoe + clearedBySingle);
                    actFeats[af + 2] = foe.Board.Count > 0 ? clearedCount / 4f : 0f;
                    int clearedAtk = aoeDmg > 0
                        ? foe.Board.Where(e => e.Def?.Kind == CardKind.Follower && e.Life <= aoeDmg && !has(e, "barrier")).Sum(e => Math.Max(0, e.Attack))
                        : 0;
                    if (aoeDmg <= 0 && singleDmg > 0)
                    {
                        // 单解只抵消「一个」目标：取血量够得着的最高攻随从。
                        clearedAtk = foe.Board
                            .Where(e => e.Def?.Kind == CardKind.Follower && e.Life <= singleDmg && !has(e, "barrier"))
                            .Select(e => Math.Max(0, e.Attack))
                            .DefaultIfEmpty(0).Max();
                    }
                    bool survivesNextTurn = (own.Leader.Life + healAmt) > (foeBoardAtk - clearedAtk - ownWardLife);
                    actFeats[af + 3] = survivesNextTurn ? 1f : -0.8f;
                    actFeats[af + 5] = (float)((aid + harm) / 10.0);
                    if (candTok == 0)
                    {
                        actFeats[af + 0] = (float)(harm / 10.0);
                        actFeats[af + 1] = (float)(aid / 10.0);
                        // 候选溢出 48 实体槽时靠位置编码消歧（同样只能落在 af+0..af+7 内）
                        actFeats[af + 7] = (a + 1f) / MaxActions;
                    }
                }
            }
            else
            {
                actKind[a] = KindSelectTarget;
                int dstTok = 0;
                if (allZoneEntities.TryGetValue(cid, out var ent))
                {
                    // 战争迷雾可见性守卫。只有这些情况观察者才允许读真实卡面与属性：
                    //   · 己方实体（含己方牌库检索候选：内核只把候选下发给本人，见 FogOfWarSanitizer）；
                    //   · 已明牌；
                    //   · 公开区域（战场 / 墓地 / 消失区 / 主战者 / 纹章区）；
                    //   · handTracker 已合法锚定的敌方明牌（公开回手 / 公开衍生入手）。
                    // 敌方牌库、未公开手牌、未公开 ExArea 一律走匿名掩码分支。
                    bool isVisibleToViewer = ent.PlayerId == viewer
                        || ent.IsRevealed
                        || ent.Zone is ZoneRef.Board or ZoneRef.Cemetery or ZoneRef.Banished or ZoneRef.Leader or ZoneRef.CrestArea
                        || foeKnownEntityIds.Contains(ent.EntityId);

                    if (!isVisibleToViewer)
                    {
                        // 匿名槽：只告诉网络「这里有这么一个候选、它属于哪个区域」，
                        // 绝不写真实卡号/费用/攻防/关键词。若该实体尚未占槽，也不为它新建
                        // 可见 Token（那会把暗牌属性带进实体序列）。
                        actFeats[af + 0] = (int)ent.Zone / 8f;
                        actDst[a] = 0;
                        continue;
                    }

                    if (!entityIdToToken.TryGetValue(cid, out dstTok) && cursor < MaxEntityTokens)
                    {
                        WriteVisibleEntityToken(s, ent, viewer, cursor, zoneCode: 10f, 0, maskedZeroShotCardIds, cardIndices, padMask, feats);
                        dstTok = cursor++;
                        entityIdToToken[cid] = dstTok;
                    }
                    var tRoles = ent.Def != null && _profiles.TryGetValue(ent.Def.CardId, out var tp) ? tp.Roles : TacticalRole.None;
                    if (ent.PlayerId == viewer && ent.Zone == ZoneRef.Board && srcRoles.HasFlag(TacticalRole.SelfBounce))
                    {
                        actFeats[af + 5] = (tRoles.HasFlag(TacticalRole.ComboScaling) ? 1.2f : 0f)
                            + (ent.AttackedThisTurn ? 0.5f : 0f)
                            - ((ent.IsEvolved || ent.IsSuperEvolved) ? 0.8f : 0f);
                    }
                    else if (ent.PlayerId != viewer)
                    {
                        actFeats[af + 2] = ent.Zone == ZoneRef.Board ? (ent.Attack + ent.Life * 0.5f) / 10f : 0f;
                        actFeats[af + 4] = has(ent, "ward") ? 0.7f : 0f;
                    }
                    else if (ent.PlayerId == viewer && ent.Zone == ZoneRef.Hand && srcRoles.HasFlag(TacticalRole.SpellboostDriver))
                    {
                        actFeats[af + 5] = tRoles.HasFlag(TacticalRole.SpellboostPayoff) ? 1.1f : -0.2f;
                    }

                    // 墓地/牌库/消失区检索或超出 48 槽上限的目标：补充完整属性与角色边特征，防止多候选溢出到 dstTok=0 后不可区分
                    if (dstTok == 0 || ent.Zone is not (ZoneRef.Board or ZoneRef.Hand))
                    {
                        actFeats[af + 0] = (int)ent.Zone / 8f;
                        actFeats[af + 1] = ent.Cost / 10f;
                        actFeats[af + 2] = ent.Attack / 10f;
                        actFeats[af + 3] = ent.Life / 10f;
                        actFeats[af + 4] = has(ent, "ward") ? 0.7f : 0f;
                        actFeats[af + 6] = (tRoles & (TacticalRole.HasStorm | TacticalRole.TerminalBoss | TacticalRole.SetsEnemyLeaderLowLife)) != 0 ? 1f : 0f;
                        actFeats[af + 7] = PackRoleFlags(tRoles);
                    }
                }
                actDst[a] = (byte)dstTok;
            }
        }

        return new EncodedObservation(
            cardIndices, padMask, feats, ownDeckBag, obsOppBag, (byte)foeClanIdx,
            actCount, actKind, actSrc, actDst, actFeats, actValid);
    }

    /// <summary>
    /// 预选阶段（PreAction）没有 VM 帧可查，改为按卡面 AST 定位本次操作会命中的模式分支：[0]
    /// 与 PreChoiceInspector.Walk 的判据保持一致（只认自身能力、只认 Choose 型模式派发），
    /// 保证编码器看到的分支列表和玩家真正会看到的选项一一对应。
    /// </summary>
    /// <remarks>internal 而非 private：BootstrapBeamTeacher 在挂起态给模式候选排序时
    /// 必须复用**同一套**分支解析，否则两份实现会各自漂移（曾导致教师看不到分支、
    /// 三个模式候选同分而恒选第 0 项）。</remarks>
    internal static IReadOnlyList<IReadOnlyList<EffectNode>> ResolvePreActionModeOptions(
        MatchRunner runner, RuntimeEntity sourceEntity, ChoiceKind kind)
    {
        if (kind != ChoiceKind.SelectMode || runner.PreAction is not { } pre) return null;
        if (sourceEntity?.Def == null) return null;

        // 预选阶段卡片仍持有本体定义；若这次是以激奏 / 结晶 / PlayVariant 形态打出，
        // 模式分支写在**替代定义**里，必须按同一套选形逻辑取到真正会被结算的那份 def。
        var def = ResolvePreActionEffectiveDef(runner, sourceEntity, pre);
        if (def?.Abilities == null) return null;

        foreach (var ab in def.Abilities)
        {
            if (ab?.Trigger == null || ab.Body == null) continue;
            bool trigMatch = pre.ActionKind switch
            {
                PlayerActionKind.Evolve => ab.Trigger.Event == CoreEvent.OnEvolve,
                PlayerActionKind.SuperEvolve => ab.Trigger.Event == CoreEvent.OnEvolve || ab.Trigger.Event == CoreEvent.OnSuperEvolve,
                PlayerActionKind.EngageAmulet => ab.Trigger.Event == CoreEvent.OnEngage,
                _ => ab.Trigger.Event == CoreEvent.OnPlay,
            };
            if (!trigMatch) continue;
            if (!EvalPreActionCondition(runner, sourceEntity, ab.Condition)) continue;
            var found = FindFirstChooseMode(runner, sourceEntity, ab.Body, 0);
            if (found != null) return found.Options;
        }
        return null;
    }

    /// <summary>按 PreAction 的实际打法（本体 / 变体 / 激奏 / 结晶）取到真正会被结算的卡面定义。</summary>
    private static CardDef ResolvePreActionEffectiveDef(MatchRunner runner, RuntimeEntity card, PreActionSession pre)
    {
        if (pre.PlayVariantId > 0 && runner.State.CardDefOf(pre.PlayVariantId) is { } variantDef)
            return variantDef;
        if (pre.ActionKind != PlayerActionKind.PlayCard) return card.Def;
        var state = runner.State;
        var turns = new TurnRunner(state, state.Schema);
        try
        {
            var quote = turns.PlayCost(card.PlayerId, card);
            int ppNow = state.ReadCounter(card.PlayerId, state.Schema.Counter("pp"))
                        + state.Players[card.PlayerId].BonusPp;
            bool boardFull = state.Players[card.PlayerId].Board.Count >= state.Rules.MaxBoardSize;
            var alt = turns.SelectAlternatePlayForm(card, ppNow, quote.Cost, boardFull);
            return alt ?? card.Def;
        }
        catch { return card.Def; }
    }

    /// <summary>保守求值能力级条件：无法判定时按「成立」处理，宁可多给分支特征也不凭空丢整段。</summary>
    private static bool EvalPreActionCondition(MatchRunner runner, RuntimeEntity card, BoolExpr cond)
    {
        if (cond == null) return true;
        try
        {
            var scope = new VmScope
            {
                Owner = ZoneScope.Self,
                Controller = card.PlayerId,
                Source = EntityRef.From(card),
                Trigger = EntityRef.From(card),
            };
            return new VmEval(runner.State).EvalBool(cond, scope);
        }
        catch { return true; }
    }

    private static BranchModeNode FindFirstChooseMode(
        MatchRunner runner, RuntimeEntity card, IReadOnlyList<EffectNode> body, int depth)
    {
        if (body == null || depth > 6) return null;
        foreach (var node in body)
        {
            switch (node)
            {
                case BranchModeNode bm when bm.Kind == ModeDispatchKind.Choose && bm.Options is { Count: > 0 }:
                    return bm;
                case BranchModeNode bm2 when bm2.Options != null:
                    foreach (var opt in bm2.Options)
                        if (FindFirstChooseMode(runner, card, opt, depth + 1) is { } nested) return nested;
                    break;
                case ConditionalNode cond:
                {
                    // 必须按当前局面真实求值：爆能强化 / 连击 / 奥义等条件下 Then 与 Else 的
                    // 抉择语义完全不同，静态取 Then 会把特征张冠李戴。
                    bool takeThen = EvalPreActionCondition(runner, card, cond.Condition);
                    var branch = takeThen ? cond.Then : cond.Else;
                    if (FindFirstChooseMode(runner, card, branch, depth + 1) is { } sub) return sub;
                    // 另一支也找一遍：条件在预选期可能不可判（例如依赖本次打出才写入的计数器）。
                    var other = takeThen ? cond.Else : cond.Then;
                    if (FindFirstChooseMode(runner, card, other, depth + 1) is { } fb) return fb;
                    break;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 解析模式分支的战术收益。**必须带状态上下文**，否则会给出与真实结算相反的信号。
    ///
    /// 旧实现是纯静态 AST 扫描，有三个致命偏差：
    ///   1. 不看条件与支付能力：《理光的证明》模式 2 需要「土之秘术 3」，
    ///      0 土印时运行时会空过，而旧实现照样报「全场打 4 清场 + 苟活」；
    ///   2. 把任何 DealDamageNode 都当敌方全场 AOE：单体解场或打主战者直伤
    ///      会被谎报为「清掉敌方所有低血随从」；
    ///   3. 把给随从回血当成给主战者回血，虚增苟活线。
    ///
    /// 现按真实语义拆成 AoEDmg / SingleDmg / HealAmt 三项，并在条件或支付不可行时
    /// 提前终止该分支的收益计算。
    /// </summary>
    private (double Aid, double Harm, int AoeDmg, int SingleDmg, int HealAmt) AnalyzeModeBranch(
        BattleState s, int viewer, RuntimeEntity source, IEnumerable<EffectNode> nodes)
    {
        double aid = 0, harm = 0;
        int aoeDmg = 0, singleDmg = 0, healAmt = 0;

        var scope = new VmScope
        {
            Owner = ZoneScope.Self,
            Controller = viewer,
            Source = source != null ? EntityRef.From(source) : default,
            Trigger = source != null ? EntityRef.From(source) : default,
        };
        var own = s.Players[viewer];

        bool ResourcePayable(ModifyCounterNode mc)
        {
            // 只处理「消耗类」计数器：不足即整支不可行。
            string name = mc.Counter.Name ?? "";
            if (mc.Op is not (CounterOp.SpendEarthRite or CounterOp.SpendNecromancy
                or CounterOp.SpendPlayPoints or CounterOp.SpendEvolutionPoints)) return true;
            int need = mc.Delta is { Op: NumOp.Const } d ? Math.Max(0, d.Value) : 1;
            int have = name switch
            {
                "earth_sigil" => s.ReadCounter(viewer, s.Schema.Counter("earth_sigil")),
                "shadow" => s.ReadCounter(viewer, s.Schema.Counter("shadow")),
                "pp" => s.ReadCounter(viewer, s.Schema.Counter("pp")) + own.BonusPp,
                "ep" => s.ReadCounter(viewer, s.Schema.Counter("ep")),
                "sep" => s.ReadCounter(viewer, s.Schema.Counter("sep")),
                _ => int.MaxValue,
            };
            return have >= need;
        }

        foreach (var n in nodes ?? Enumerable.Empty<EffectNode>())
        {
            if (n == null) continue;
            // 条件不成立的分支不产生收益（不可判时保守按成立，与 FindFirstChooseMode 同策）。
            if (n.If != null && !EvalBoolSafe(s, scope, n.If)) continue;

            switch (n)
            {
                case ModifyCounterNode mc:
                    if (!ResourcePayable(mc))
                        return (aid, harm, aoeDmg, singleDmg, healAmt);   // 支付失败：后续效果全不生效
                    aid += 1.4;
                    break;

                case DealDamageNode d:
                {
                    int dv = d.Amount is { Op: NumOp.Const } c ? c.Value : 3;
                    harm += dv * 0.8;
                    bool hitsFoeBoard = d.Target == null
                        || (d.Target.Owner != ZoneScope.Self && d.Target.Zone == ZoneRef.Board);
                    if (!hitsFoeBoard) break;      // 打主战者 / 打自己：不算解场
                    bool isAll = d.Target?.Mode == SelectMode.All && !d.IsSplit;
                    if (isAll) aoeDmg = Math.Max(aoeDmg, dv);
                    else singleDmg = Math.Max(singleDmg, dv);
                    break;
                }

                case RestoreLifeNode r:
                {
                    int rv = r.Amount is { Op: NumOp.Const } rc ? rc.Value : 3;
                    aid += rv * 0.6;
                    // 只有能落到主战者身上的回血才算苟活线；给随从回血只计入 aid。
                    bool healsLeader = r.Target == null
                        || (r.Target.Owner != ZoneScope.Opponent
                            && (r.Target.Zone == ZoneRef.Leader || r.Target.IncludeLeader));
                    if (healsLeader) healAmt += rv;
                    break;
                }

                case MoveZoneNode m when m.IsDestroy || m.ToZone == ZoneRef.Banished:
                    harm += 3.0;
                    break;
                case SpawnCardNode:
                    aid += 2.0;
                    break;
                case ModifyStatsNode:
                    aid += 1.8;
                    break;

                case ConditionalNode cond:
                {
                    // 按当前真实局面求值，只递归真正会走到的那一支。
                    bool takeThen = EvalBoolSafe(s, scope, cond.Condition);
                    var sub = AnalyzeModeBranch(s, viewer, source, takeThen ? cond.Then : cond.Else);
                    aid += sub.Aid;
                    harm += sub.Harm;
                    aoeDmg = Math.Max(aoeDmg, sub.AoeDmg);
                    singleDmg = Math.Max(singleDmg, sub.SingleDmg);
                    healAmt += sub.HealAmt;
                    break;
                }

                case LoopNode lp when lp.Count is { Op: NumOp.Const, Value: > 0 and <= 10 } lc:
                {
                    for (int k = 0; k < lc.Value; k++)
                    {
                        var sub = AnalyzeModeBranch(s, viewer, source, lp.Body);
                        aid += sub.Aid;
                        harm += sub.Harm;
                        aoeDmg = Math.Max(aoeDmg, sub.AoeDmg);
                        singleDmg = Math.Max(singleDmg, sub.SingleDmg);
                        healAmt += sub.HealAmt;
                    }
                    break;
                }
            }
        }
        return (aid, harm, aoeDmg, singleDmg, healAmt);
    }

    /// <summary>条件求值：不可判（缺上下文/求值异常）时保守按成立，避免误删整段特征。</summary>
    private static bool EvalBoolSafe(BattleState s, VmScope scope, BoolExpr cond)
    {
        if (cond == null) return true;
        try { return new VmEval(s).EvalBool(cond, scope); }
        catch { return true; }
    }

    private (
        short[] CardIndices,
        bool[] PadMask,
        float[] Feats,
        Dictionary<int, int> EntityIdToToken,
        byte[] OwnDeckBag,
        byte[] ObsOppBag,
        int FoeClanIdx,
        int Cursor)
        EncodeCommonTokens(
            BattleState s,
            MatchRunner runner,
            int viewer,
            float phaseCode,
            PublicHandTracker handTracker,
            HashSet<int> maskedZeroShotCardIds)
    {
        var own = s.Players[viewer];
        var foe = s.Players[1 - viewer];

        var cardIndices = new short[MaxEntityTokens];
        Array.Fill(cardIndices, (short)-1);
        var padMask = new bool[MaxEntityTokens];
        Array.Fill(padMask, true);
        var feats = new float[MaxEntityTokens * EntityFeatureDim];
        var entityIdToToken = new Dictionary<int, int>(36);

        // Token 0: [CLS_GLOBAL]
        padMask[0] = false;
        feats[0] = 1f;
        feats[1] = Math.Min(20, s.PlayerTurnNumber(viewer)) / 10f;
        feats[2] = s.FirstPlayer == viewer ? 1f : 0f;
        feats[3] = own.Leader.Life / 20f;
        feats[4] = foe.Leader.Life / 20f;
        feats[5] = (s.ReadCounter(viewer, s.Schema.Counter("pp")) + own.BonusPp) / 10f;
        feats[6] = s.ReadCounter(viewer, s.Schema.Counter("max_pp")) / 10f;
        feats[7] = s.ReadCounter(1 - viewer, s.Schema.Counter("max_pp")) / 10f;
        feats[8] = s.ReadCounter(viewer, s.Schema.Counter("ep")) / 2f;
        feats[9] = s.ReadCounter(viewer, s.Schema.Counter("sep")) / 2f;
        feats[10] = s.ReadCounter(1 - viewer, s.Schema.Counter("ep")) / 2f;
        feats[11] = s.ReadCounter(1 - viewer, s.Schema.Counter("sep")) / 2f;
        feats[12] = Math.Min(15, s.ReadCounter(viewer, s.Schema.Counter("combo"))) / 10f;
        feats[13] = Math.Min(30, s.ReadCounter(viewer, s.Schema.Counter("shadow"))) / 20f;
        feats[14] = Math.Min(20, s.ReadCounter(viewer, s.Schema.Counter("rally"))) / 15f;
        feats[15] = Math.Min(10, s.ReadCounter(viewer, s.Schema.Counter("earth_sigil"))) / 6f;
        feats[16] = own.Deck.Count / 40f;
        feats[17] = foe.Deck.Count / 40f;
        feats[18] = own.Hand.Count / 9f;
        feats[19] = foe.Hand.Count / 9f;
        feats[20] = s.IsEvolveUnlocked(viewer) && !own.ManualEvolvedThisTurn ? 1f : 0f;
        feats[21] = s.IsSuperEvolveUnlocked(viewer) && !own.ManualEvolvedThisTurn ? 1f : 0f;
        feats[22] = s.HasEffectiveKeyword(foe.Leader, s.Schema.Keyword("barrier")) ? 1f : 0f;
        bool canUseExtraPp = s.Rules.EnableExtraPpForSecondPlayer
            && viewer != s.FirstPlayer
            && !own.UsedExtraPpThisTurn
            && (s.PlayerTurnNumber(viewer) <= s.Rules.ExtraPpEarlyPhaseLastTurn ? !own.UsedEarlyExtraPp : !own.UsedLateExtraPp);
        feats[23] = canUseExtraPp ? 1f : 0f;
        feats[24] = phaseCode / 2f;
        entityIdToToken[own.Leader.EntityId] = 0;

        // Token 1: [FOE_LEADER_TARGET_TOKEN]
        padMask[1] = false;
        int o1 = EntityFeatureDim;
        feats[o1 + 0] = 2f;
        feats[o1 + 3] = foe.Leader.Life / 20f;
        feats[o1 + 4] = own.Leader.Life / 20f;
        feats[o1 + 22] = s.HasEffectiveKeyword(foe.Leader, s.Schema.Keyword("barrier")) ? 1f : 0f;
        entityIdToToken[foe.Leader.EntityId] = 1;

        // Token 2: [MY_DECK_CTX]
        padMask[2] = false;
        feats[2 * EntityFeatureDim + 0] = 3f;

        int cursor = 3;
        int availPp = s.ReadCounter(viewer, s.Schema.Counter("pp")) + own.BonusPp;

        foreach (var h in own.Hand)
        {
            if (cursor >= MaxEntityTokens) break;
            WriteVisibleEntityToken(s, h, viewer, cursor, zoneCode: 4f, availPp, maskedZeroShotCardIds, cardIndices, padMask, feats, runner);
            entityIdToToken[h.EntityId] = cursor++;
        }

        var foeSlots = handTracker?.SnapshotHandViews(s, runner?.IsWaitingForInput == true && runner.PreAction == null);
        for (int i = 0; i < foe.Hand.Count && cursor < MaxEntityTokens; i++)
        {
            var fh = foe.Hand[i];
            padMask[cursor] = false;
            int off = cursor * EntityFeatureDim;
            feats[off + 0] = 5f;
            var sv = foeSlots != null && i < foeSlots.Length ? foeSlots[i] : null;
            if (sv?.KnownCardId is { } knownCid && _cardIdToIdx.TryGetValue(knownCid, out int kIdx))
                cardIndices[cursor] = MapCardIdx(knownCid, kIdx, maskedZeroShotCardIds);
            else if (fh.IsRevealed && fh.Def != null && _cardIdToIdx.TryGetValue(fh.Def.CardId, out int rIdx))
                cardIndices[cursor] = MapCardIdx(fh.Def.CardId, rIdx, maskedZeroShotCardIds);
            else
                cardIndices[cursor] = -1;

            feats[off + 24] = Math.Min(10, sv?.TurnsHeld ?? 0) / 8f;
            feats[off + 25] = (sv?.KeptInMulligan ?? false) ? 1f : 0f;
            feats[off + 26] = Math.Min(15, sv?.SpellboostCountReceived ?? 0) / 10f;
            feats[off + 27] = Math.Min(6, sv?.FuseCountOnSlot ?? 0) / 4f;
            entityIdToToken[fh.EntityId] = cursor++;
        }

        foreach (var b in own.Board)
        {
            if (cursor >= MaxEntityTokens) break;
            WriteVisibleEntityToken(s, b, viewer, cursor, zoneCode: 6f, availPp, maskedZeroShotCardIds, cardIndices, padMask, feats, runner);
            entityIdToToken[b.EntityId] = cursor++;
        }

        foreach (var b in foe.Board)
        {
            if (cursor >= MaxEntityTokens) break;
            WriteVisibleEntityToken(s, b, viewer, cursor, zoneCode: 7f, availPp, maskedZeroShotCardIds, cardIndices, padMask, feats, runner);
            entityIdToToken[b.EntityId] = cursor++;
        }

        foreach (var c in own.CrestArea)
        {
            if (cursor >= MaxEntityTokens) break;
            WriteVisibleEntityToken(s, c, viewer, cursor, zoneCode: 8f, availPp, maskedZeroShotCardIds, cardIndices, padMask, feats);
            entityIdToToken[c.EntityId] = cursor++;
        }
        foreach (var c in foe.CrestArea)
        {
            if (cursor >= MaxEntityTokens) break;
            WriteVisibleEntityToken(s, c, viewer, cursor, zoneCode: 9f, availPp, maskedZeroShotCardIds, cardIndices, padMask, feats);
            entityIdToToken[c.EntityId] = cursor++;
        }

        var ownDeckBag = new byte[NumCards];
        foreach (var d in own.Deck)
            if (d.Def != null && _cardIdToIdx.TryGetValue(d.Def.CardId, out int idx) && ownDeckBag[idx] < 250)
                ownDeckBag[idx]++;

        var obsOppBag = new byte[NumCards];
        int maxCopyCap = Math.Clamp(s.Rules?.MaxCopiesPerCard ?? 3, 1, 3);
        var seenFoeEntityIds = new HashSet<int>(32);
        var untrackedFoeHandIds = new HashSet<int>(foe.Hand.Count);
        for (int i = 0; i < foe.Hand.Count; i++)
        {
            var fh = foe.Hand[i];
            var sv = foeSlots != null && i < foeSlots.Length ? foeSlots[i] : null;
            if (sv?.KnownCardId is { } kCid)
            {
                if (_cardIdToIdx.TryGetValue(kCid, out int kIdx) && !_idxToDef[kIdx].IsToken
                    && seenFoeEntityIds.Add(fh.EntityId) && obsOppBag[kIdx] < maxCopyCap)
                    obsOppBag[kIdx]++;
            }
            else if (fh.IsRevealed && fh.Def != null)
            {
                if (!fh.Def.IsToken && _cardIdToIdx.TryGetValue(fh.Def.CardId, out int rIdx)
                    && seenFoeEntityIds.Add(fh.EntityId) && obsOppBag[rIdx] < maxCopyCap)
                    obsOppBag[rIdx]++;
            }
            else
            {
                untrackedFoeHandIds.Add(fh.EntityId);
            }
        }

        void CountPublicZone(List<RuntimeEntity> zone, bool requireRevealed = false, bool skipCrestAndFaith = false)
        {
            for (int i = 0; i < zone.Count; i++)
            {
                var e = zone[i];
                if (e == null || (requireRevealed && !e.IsRevealed)) continue;
                // 纹章 / 信仰不是构筑卡，不能计入「对手已消耗的构筑副本数」。
                //
                // 纹章实体的 CardId 与**主人卡相同**（GainCrest 刻意复用主人卡号），
                // 所以一旦把它扫进来，同一张卡会被记两遍：打出本体算 1 次、
                // 它生成的纹章又算 1 次。3 张同名卡很快被记满 3，信念后验里
                // 「还剩几张」直接归零，决定化采样再也补不出第 2、3 张。
                // 信仰走 900000+卡号 的独立号段，本来查不到卡表，这里一并排除以免后续改号段时复发。
                if (skipCrestAndFaith && (e.IsFaith || e.Def?.Kind is CardKind.Crest or CardKind.Faith)) continue;
                var baseDef = e.OriginalDef ?? e.Def;
                if (baseDef == null || baseDef.IsToken || !seenFoeEntityIds.Add(e.EntityId)) continue;
                if (_cardIdToIdx.TryGetValue(baseDef.CardId, out int idx) && obsOppBag[idx] < maxCopyCap)
                    obsOppBag[idx]++;
            }
        }
        CountPublicZone(foe.Board);
        CountPublicZone(foe.Cemetery);
        CountPublicZone(foe.Banished);
        CountPublicZone(foe.ExArea, requireRevealed: true);
        CountPublicZone(foe.CrestArea, skipCrestAndFaith: true);

        for (int i = 0; i < foe.PlayedSnapshotsThisMatch.Count; i++)
        {
            var snap = foe.PlayedSnapshotsThisMatch[i];
            if (snap == null || untrackedFoeHandIds.Contains(snap.EntityId)) continue;
            var snapBaseDef = snap.BaseCardId > 0 && (snap.Def == null || snap.Def.CardId != snap.BaseCardId)
                ? s.CardDefOf(snap.BaseCardId) ?? snap.Def
                : snap.Def;
            if (snapBaseDef == null || snapBaseDef.IsToken) continue;
            if (seenFoeEntityIds.Add(snap.EntityId) && _cardIdToIdx.TryGetValue(snapBaseDef.CardId, out int idx) && obsOppBag[idx] < maxCopyCap)
                obsOppBag[idx]++;
        }

        string foeClanName = foe.Leader?.Def?.Clan.Name ?? "中立";
        int foeClanIdx = Math.Max(0, Array.FindIndex(CanonicalClans, x => string.Equals(x, foeClanName, StringComparison.OrdinalIgnoreCase)));

        return (cardIndices, padMask, feats, entityIdToToken, ownDeckBag, obsOppBag, foeClanIdx, cursor);
    }

    private void WriteVisibleEntityToken(
        BattleState s, RuntimeEntity e, int viewer, int slot, float zoneCode, int availPp,
        HashSet<int> maskedZeroShotCardIds, short[] cardIndices, bool[] padMask, float[] feats,
        MatchRunner runner = null)
    {
        padMask[slot] = false;
        int effectiveCardId = 0;
        if (e.Def != null)
        {
            if (_cardIdToIdx.ContainsKey(e.Def.CardId))
                effectiveCardId = e.Def.CardId;
            else if (e.OriginalDef != null && _cardIdToIdx.ContainsKey(e.OriginalDef.CardId))
                effectiveCardId = e.OriginalDef.CardId;
            else if (e.Def.ArtCardId > 0 && _cardIdToIdx.ContainsKey(e.Def.ArtCardId))
                effectiveCardId = e.Def.ArtCardId;
        }
        if (effectiveCardId > 0 && _cardIdToIdx.TryGetValue(effectiveCardId, out int cIdx))
            cardIndices[slot] = MapCardIdx(effectiveCardId, cIdx, maskedZeroShotCardIds);

        int o = slot * EntityFeatureDim;
        int effCost;
        bool isPlayableNow;
        if (e.Zone == ZoneRef.Hand && e.PlayerId == viewer && runner != null)
        {
            var (playMode, dispCost) = runner.EvaluateHandCardPresentation(viewer, e, isMyActiveTurn: s.ActivePlayer == viewer);
            isPlayableNow = playMode != TurnRunner.HandPlayMode.Unplayable;
            effCost = isPlayableNow ? dispCost : s.EffectiveCost(e);
        }
        else
        {
            effCost = e.Zone == ZoneRef.Hand ? s.EffectiveCost(e) : (e.Def?.BaseCost ?? 0);
            isPlayableNow = e.Zone == ZoneRef.Hand && effCost <= availPp;
        }
        int baseRefCost = e.OriginalDef?.BaseCost ?? e.Def?.BaseCost ?? 0;
        bool has(string k) => s.HasEffectiveKeyword(e, s.Schema.Keyword(k));

        feats[o + 0] = zoneCode;
        feats[o + 1] = e.PlayerId == viewer ? 1f : -1f;
        feats[o + 2] = effCost / 10f;
        feats[o + 3] = (baseRefCost - effCost) / 10f;
        feats[o + 4] = Math.Max(0, e.Attack) / 10f;
        feats[o + 5] = Math.Max(0, e.Life) / 10f;
        feats[o + 6] = Math.Max(0, e.MaxLife) / 10f;
        feats[o + 7] = e.Def?.Kind == CardKind.Follower ? 1f : 0f;
        feats[o + 8] = e.Def?.Kind == CardKind.Spell ? 1f : 0f;
        feats[o + 9] = e.Def?.Kind == CardKind.Amulet ? 1f : 0f;
        feats[o + 10] = e.IsEvolved ? 1f : 0f;
        feats[o + 11] = e.IsSuperEvolved ? 1f : 0f;
        feats[o + 12] = has("ward") ? 1f : 0f;
        feats[o + 13] = has("storm") ? 1f : 0f;
        feats[o + 14] = has("rush") ? 1f : 0f;
        feats[o + 15] = has("bane") ? 1f : 0f;
        feats[o + 16] = has("barrier") ? 1f : 0f;
        feats[o + 17] = has("drain") ? 1f : 0f;
        feats[o + 18] = (has("ambush") || has("intimidate")) ? 1f : 0f;
        feats[o + 19] = isPlayableNow ? 1f : 0f;
        feats[o + 20] = Math.Min(15, s.ReadEntityCounter(e, s.Schema.Counter("spellboost"))) / 10f;
        feats[o + 21] = Math.Min(6, s.ReadEntityCounter(e, s.Schema.Counter("fuse_count"))) / 4f;
        feats[o + 22] = Math.Min(10, s.ReadEntityCounter(e, s.Schema.Counter("countdown"))) / 5f;
        if (runner != null && e.Zone == ZoneRef.Board && e.PlayerId == viewer)
            feats[o + 23] = runner.Combat.CanAttack(e, s.Players[1 - viewer].Leader, out _) ? 1f : 0f;

        // 槽 28/29：纹章区的面板资源（信仰值 / 纹章层数），以及信仰与纹章的区分位。
        //
        // 为什么必须单独给：信仰与纹章都住在纹章区、有各自的计数与能力，
        // 但在槽 0..27 里它们只能通过 zoneCode 表现为「纹章区的一个实体」，
        // 既不暴露自身当前值（信仰值满 10 才能 pay faith(10)，纹章层数决定效果强度），
        // 也与普通纹章完全同形 —— 网络无法判断对手手牌里那些 pay faith 的卡是否已具备条件。
        if (e.Zone == ZoneRef.CrestArea)
        {
            feats[o + FeatCrestIsFaith] = e.IsFaith || e.Def?.Kind == CardKind.Faith ? 1f : 0f;
            // 信仰：取信仰实体自身的 faith 计数；纹章：取吟唱/层数计数。
            // 两者都是公开信息（纹章与信仰实体在纹章区对双方可见）。
            int panel = e.IsFaith || e.Def?.Kind == CardKind.Faith
                ? s.ReadEntityCounter(e, s.Schema.Counter("faith"))
                : s.ReadEntityCounter(e, s.Schema.Counter("countdown"));
            feats[o + FeatCrestPanelValue] = Math.Clamp(panel, 0, 20) / 20f;
        }
    }

    private static short MapCardIdx(int cardId, int normalIdx, HashSet<int> maskedIds)
        => maskedIds != null && maskedIds.Contains(cardId) ? (short)(-2 - normalIdx) : (short)normalIdx;

    /// <summary>
    /// 把候选卡的战术角色压缩进单个 float 边特征槽（ActionFeatureDim = 8 的硬上限约束）。
    /// 4 个角色组按位编码成 0..15 的整数，再归一到 [0, 1]：既保住「多候选即便溢出到 Token 0 也可区分」，
    /// 又绝不越过边特征数组边界串进下一个动作。
    /// 注意「HasStorm / TerminalBoss / SetsEnemyLeaderLowLife」这一组已由 af+6 单独承载，这里不再重复编码。
    /// </summary>
    private static float PackRoleFlags(TacticalRole roles)
    {
        int bits = 0;
        if ((roles & (TacticalRole.HasWard | TacticalRole.HealsLeader)) != 0) bits |= 1;
        if ((roles & (TacticalRole.DrawsCards | TacticalRole.SpawnsCheapTokens)) != 0) bits |= 2;
        if ((roles & (TacticalRole.ComboScaling | TacticalRole.SpellboostPayoff | TacticalRole.RefillsPlayPoints)) != 0) bits |= 4;
        if ((roles & (TacticalRole.BoardAoeClear | TacticalRole.SingleRemoval | TacticalRole.HasSuperEvolveSkill)) != 0) bits |= 8;
        return bits / 15f;
    }

    private static IReadOnlyDictionary<string, int> TryLoadCanonicalBaseVocab()
    {
        try
        {
            string gameRoot = Stage1SelfTest.FindGameRoot();
            string[] candidates =
            [
                Path.Combine(gameRoot, "tools", "decksearch", "models", "sv2_01_base_vocab.json"),
                Path.Combine(AppContext.BaseDirectory, "models", "sv2_01_base_vocab.json"),
                Path.Combine(Directory.GetCurrentDirectory(), "tools", "decksearch", "models", "sv2_01_base_vocab.json"),
            ];
            string vocabFile = candidates.FirstOrDefault(File.Exists);
            if (vocabFile == null) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(vocabFile));
            if (!doc.RootElement.TryGetProperty("tokenVocab", out var tv) || tv.ValueKind != JsonValueKind.Object)
                return null;
            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var prop in tv.EnumerateObject())
                if (prop.Value.TryGetInt32(out int v))
                    dict[prop.Name] = v;
            return dict;
        }
        catch
        {
            return null;
        }
    }
}

internal sealed record EncodedObservation(
    short[] CardIndices,
    bool[] PadMask,
    float[] EntityFeatures,
    byte[] OwnDeckBag,
    byte[] ObservedOppBag,
    byte OpponentClanIdx,
    int ActionCount,
    byte[] ActionKinds,
    byte[] ActionSrcTokens,
    byte[] ActionDstTokens,
    float[] ActionFeatures,
    bool[] LegalActionMask);
