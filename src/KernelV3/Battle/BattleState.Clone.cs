using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.KernelV3.Battle;

public sealed record HiddenSlotBelief(
    int HandIndex,
    int SpellboostReceived,
    IReadOnlyList<(CardDef Card, double Weight)> Candidates,
    CardDef PinnedKnownCard = null,
    int FuseReceived = 0);

public sealed record OmegaHiddenHand(int Index, CardDef Card, int Spellboosts, int FuseCount, int DrawnFromDeckEpoch = 0);
public sealed record OmegaHiddenWorld(IReadOnlyList<OmegaHiddenHand> Hand, IReadOnlyList<CardDef> Deck);

public sealed partial class BattleState
{
    /// <summary>
    /// 在主阶段空闲边界生成不泄露未知牌序与暗牌身份的决定化克隆状态。
    /// 若提供 opponentCandidatePool / slotBeliefs，则按贝叶斯信念后验采样重构对手未知区域，彻底杜绝透视对手真实构筑。
    /// </summary>
    private BattleState(BattleState src, int rolloutSeed)
    {
        _loadInstalledContent = false;
        CaptureBattleLogs = false;
        Schema = src.Schema;
        Rules = src.Rules;
        Rng = rolloutSeed == 0 ? new Random() : new Random(rolloutSeed);
        Players[0] = new PlayerState { PlayerId = 0 };
        Players[1] = new PlayerState { PlayerId = 1 };
        ActivePlayer = src.ActivePlayer;
        TurnNumber = src.TurnNumber;
        FirstPlayer = src.FirstPlayer;
        DeckDefs = src.DeckDefs;
        PoolCounterDefs = src.PoolCounterDefs;
        Pool = src.Pool;
        UnresolvedSpawnCount = src.UnresolvedSpawnCount;
    }

    public BattleState CloneFastExact(int rolloutSeed)
        => CloneInternal(0, rolloutSeed, reDeterminizeHiddenZones: false, null, null);

    public BattleState CloneDeterminized(
        int viewerPlayerId,
        int rolloutSeed,
        IReadOnlyList<(CardDef Card, double ExpectedCopies)> opponentDeckPosterior = null,
        IReadOnlyList<HiddenSlotBelief> opponentSlotBeliefs = null)
        => CloneInternal(viewerPlayerId, rolloutSeed, reDeterminizeHiddenZones: true, opponentDeckPosterior, opponentSlotBeliefs);

    public BattleState CloneExplicitHiddenWorld(int viewerPlayerId, int rolloutSeed, OmegaHiddenWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (viewerPlayerId is not (0 or 1) || rolloutSeed == 0)
            throw new ArgumentException("An explicit world needs a valid observer and nonzero seed.");
        return CloneInternal(viewerPlayerId, rolloutSeed, true, null, null, world);
    }

    private BattleState CloneInternal(
        int viewerPlayerId,
        int rolloutSeed,
        bool reDeterminizeHiddenZones,
        IReadOnlyList<(CardDef Card, double ExpectedCopies)> opponentDeckPosterior,
        IReadOnlyList<HiddenSlotBelief> opponentSlotBeliefs,
        OmegaHiddenWorld explicitWorld = null)
    {
        if (CurrentCombatAttacker != null || CurrentCombatDefender != null || CurrentCombat != null)
            throw new InvalidOperationException("禁止在战斗结算中途克隆 BattleState。");

        var clone = new BattleState(this, rolloutSeed);
        clone._winnerByEffect = _winnerByEffect;
        clone._nextEntityId = _nextEntityId;
        clone._nextBoardEntryOrder = _nextBoardEntryOrder;

        foreach (var kv in _cardPool) clone._cardPool[kv.Key] = kv.Value;
        foreach (var kv in _crestNameToCardId) clone._crestNameToCardId[kv.Key] = kv.Value;
        foreach (var id in _deferRallyFor) clone._deferRallyFor.Add(id);

        var entityMap = new Dictionary<int, RuntimeEntity>(_all.Count);
        for (int i = 0; i < _all.Count; i++)
        {
            var dst = _all[i].CloneDetached();
            clone._all.Add(dst);
            entityMap[dst.EntityId] = dst;
        }

        for (int pid = 0; pid < 2; pid++)
        {
            var sp = Players[pid];
            var dp = clone.Players[pid];
            dp.CopyMetadataAndSnapshotsFrom(sp);
            dp.Leader = sp.Leader != null ? entityMap[sp.Leader.EntityId] : null;
            CopyZoneEntities(sp.Board, dp.Board, entityMap);
            CopyZoneEntities(sp.Hand, dp.Hand, entityMap);
            CopyZoneEntities(sp.Deck, dp.Deck, entityMap);
            CopyZoneEntities(sp.Cemetery, dp.Cemetery, entityMap);
            CopyZoneEntities(sp.Banished, dp.Banished, entityMap);
            CopyZoneEntities(sp.ExArea, dp.ExArea, entityMap);
            CopyZoneEntities(sp.CrestArea, dp.CrestArea, entityMap);
            CopyZoneEntities(sp.FuseMaterial, dp.FuseMaterial, entityMap);
        }

        foreach (var (k, v) in _maneuvers)
        {
            if (v.Pilot == null) continue;
            var pEnt = entityMap.TryGetValue(v.Pilot.EntityId, out var existingPilot)
                ? existingPilot
                : v.Pilot.CloneDetached();
            clone._maneuvers[k] = (pEnt, v.PreserveState);
        }

        for (int i = 0; i < _granted.Count; i++)
        {
            var g = _granted[i];
            if (g.e != null && entityMap.TryGetValue(g.e.EntityId, out var gEnt))
                clone._granted.Add((gEnt, CloneGrantedAbility(g.ab), g.dur, g.casterPid));
        }
        for (int i = 0; i < _grantedCounters.Count; i++)
        {
            var gc = _grantedCounters[i];
            clone._grantedCounters.Add((gc.playerId, gc.ctr, CloneGrantedAbility(gc.ab)));
        }

        if (!reDeterminizeHiddenZones)
            return clone;

        // 1. 己方未知牌序：保留真实剩余卡集合（合法记牌器信息），用 rolloutSeed 重新洗牌消除牌序透视
        ShuffleZoneInPlace(clone.Players[viewerPlayerId].Deck, clone.Rng);

        // 2. 对手隐藏区域（未明牌手牌 + 牌库）：先剥离未公开融合素材与隐藏历史快照，再按信念后验或洗牌重构未知实体
        var foe = clone.Players[1 - viewerPlayerId];
        StripOpponentHiddenFuseMaterials(clone, foe);
        // 只要调用方**明确给出了**后验列表（哪怕其 Count 为 0），就必须走信念采样：
        // 空列表意味着「网络认为没有可采信的候选」，此时回退到 DeterminizeShuffleOpponent
        // 会直接拿对手真实的暗牌手牌与牌库洗牌，突破战争迷雾隔离。
        // 只有调用方真的传 null（无信念可用，例如不带模型的确定性推演）才允许退回纯洗牌。
        if (explicitWorld != null)
        {
            var slots = foe.Hand.Select((e, i) => (e, i)).Where(x => !x.e.IsRevealed).Select(x => x.i);
            if (explicitWorld.Deck.Count != foe.Deck.Count ||
                !slots.SequenceEqual(explicitWorld.Hand.Select(h => h.Index)) ||
                explicitWorld.Hand.Any(h => h.Card == null) ||
                explicitWorld.Deck.Any(c => c == null) ||
                foe.ExArea.Any(e => !e.IsRevealed))
                throw new ArgumentException("The explicit world does not fit the supported hidden zones.");
            foreach (var hand in explicitWorld.Hand)
            {
                RebindHiddenEntity(clone, foe.Hand[hand.Index], hand.Card, ZoneRef.Hand, hand.Spellboosts, hand.FuseCount);
                foe.Hand[hand.Index].DrawnFromReplacedDeckEpoch = hand.DrawnFromDeckEpoch;
            }
            for (int i = 0; i < foe.Deck.Count; i++)
            {
                RebindHiddenEntity(clone, foe.Deck[i], explicitWorld.Deck[i], ZoneRef.Deck, 0);
                foe.Deck[i].DrawnFromReplacedDeckEpoch = 0;
            }
        }
        else if (opponentDeckPosterior != null)
        {
            SampleOpponentFromBelief(clone, foe, opponentDeckPosterior, opponentSlotBeliefs, clone.Rng);
            SampleUnrevealedExArea(clone, foe);
        }
        else
            DeterminizeShuffleOpponent(clone, foe, clone.Rng, opponentSlotBeliefs);
        ReconcileOpponentHiddenHistory(clone, foe);

        return clone;
    }

    private static void SampleUnrevealedExArea(BattleState clone, PlayerState foe)
    {
        if (!foe.ExArea.Any(e => !e.IsRevealed)) return;
        string clan = foe.Leader?.Def?.Clan.Name;
        var candidates = clone._cardPool.Values
            .Where(c => c.Kind is CardKind.Follower or CardKind.Spell or CardKind.Amulet)
            .Where(c => string.IsNullOrEmpty(clan) || !c.Clan.IsValid || c.Clan.Name == "中立" || c.Clan.Name == clan)
            .OrderBy(c => c.CardId).ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException("Cannot sample an unrevealed extra-area card without public candidates.");
        foreach (var entity in foe.ExArea)
            if (!entity.IsRevealed)
                RebindHiddenEntity(clone, entity, candidates[clone.Rng.Next(candidates.Length)], ZoneRef.ExArea, 0);
    }

    private static void StripOpponentHiddenFuseMaterials(BattleState clone, PlayerState foe)
    {
        for (int i = foe.FuseMaterial.Count - 1; i >= 0; i--)
        {
            var m = foe.FuseMaterial[i];
            foe.FuseMaterial.RemoveAt(i);
            if (m != null)
            {
                m.Zone = ZoneRef.None;
                clone._all.Remove(m);
            }
        }
        // 融合素材始终来自手牌暗牌，绝不可在决定化推演中保留真实隐藏素材快照
        foe.FusedSnapshotsThisMatch.Clear();
    }

    private static void ReconcileOpponentHiddenHistory(BattleState clone, PlayerState foe)
    {
        if (foe.AddedToDeckThisMatch.Count > 0)
        {
            var hiddenByEntity = new Dictionary<int, RuntimeEntity>(foe.Deck.Count + foe.Hand.Count);
            foreach (var d in foe.Deck)
                if (d != null) hiddenByEntity[d.EntityId] = d;
            foreach (var h in foe.Hand)
                if (h is { IsRevealed: false }) hiddenByEntity[h.EntityId] = h;

            for (int i = 0; i < foe.AddedToDeckThisMatch.Count; i++)
            {
                var snap = foe.AddedToDeckThisMatch[i];
                if (snap != null && hiddenByEntity.TryGetValue(snap.EntityId, out var detEnt))
                    foe.AddedToDeckThisMatch[i] = detEnt.TakeSnapshot();
            }
        }

        // 「本局加入牌堆的创造物随从数」是从**对手暗牌操作**推导出来的私密资源：
        // 副本里它随 CopyMetadataAndSnapshotsFrom 原样搬过来，就等于把真实值直接塞给搜索方。
        // 既然历史快照已按本决定化世界重写，这个计数器必须一起按同一批快照重算，
        // 既消除信息泄漏，也避免「计数器说是 3 张创造物、历史快照里一张都没有」的自相矛盾。
        var artKey = clone.Schema.Counter("artifacts_added_to_deck");
        if (artKey.IsValid)
        {
            var artifactTrait = clone.Schema.Trait("创造物");
            int artifacts = 0;
            // 口径必须与内核唯一写入点 BattleState.NotifyAddedToDeck 完全一致：
            //   if (e.Def?.Kind == CardKind.Follower && e.Traits.Contains(Trait("创造物")))
            // 内核统计的是**任何**带「创造物」兵种的随从，不论是否衍生卡。
            // 而 sv1/sv2 复仇者体系里洗入牌堆的创造物（解析/古老/神秘/璀璨的创造物 #9007xxxx）
            // 几乎全是 IsToken == true —— 旧代码多了 IsToken: false 这一条，
            // 会把它们全部跳过，导致决定化副本里该计数器恒为 0，
            // 依赖它计数的复仇者卡在搜索推演中直接失效。
            foreach (var snap in foe.AddedToDeckThisMatch)
                if (snap?.Def is { Kind: CardKind.Follower }
                    && (snap.Traits.Contains(artifactTrait)
                        || (snap.Def.Traits != null && snap.Def.Traits.Contains(artifactTrait))))
                    artifacts++;
            foe.Counters[artKey.Id] = artifacts;
        }
    }

    // 决定化克隆必须**保留身份**（CloneIsolatingMutableState），不能用 NewGrantedInstance：
    // 后者是「首次授予」，会给出全新身份，导致 _triggerCounts 与 LostAbilities
    // 这两张按身份记账的表在克隆后查不到（见 AbilityDef.Identity 的说明）。
    private static AbilityDef CloneGrantedAbility(AbilityDef ab)
        => ab?.CloneIsolatingMutableState();

    private static void CopyZoneEntities(List<RuntimeEntity> src, List<RuntimeEntity> dst, Dictionary<int, RuntimeEntity> map)
    {
        if (src.Count == 0) return;
        dst.Capacity = Math.Max(dst.Capacity, src.Count);
        for (int i = 0; i < src.Count; i++)
            dst.Add(map[src[i].EntityId]);
    }

    private static void DeterminizeShuffleOpponent(
        BattleState clone,
        PlayerState foe,
        Random rng,
        IReadOnlyList<HiddenSlotBelief> slotBeliefs = null)
    {
        var slotMap = slotBeliefs?
            .GroupBy(s => s.HandIndex)
            .ToDictionary(g => g.Key, g => g.First());
        bool hasReplacedDeck = foe.ReplacedDeckEpoch > 0 && foe.ReplacedDeckBaseCardIds.Count > 0;
        var preRepHandIndices = new List<int>(foe.Hand.Count);
        var preRepEntities = new List<RuntimeEntity>(foe.Hand.Count);
        var preRepDefs = new List<CardDef>(foe.Hand.Count);
        var hiddenHandIndices = new List<int>(foe.Hand.Count);
        var mixedEntities = new List<RuntimeEntity>(foe.Deck.Count + foe.Hand.Count);
        var mixedDefs = new List<CardDef>(foe.Deck.Count + foe.Hand.Count);

        foreach (var d in foe.Deck)
        {
            mixedEntities.Add(d);
            mixedDefs.Add(d.OriginalDef ?? d.Def);
        }

        for (int i = 0; i < foe.Hand.Count; i++)
        {
            if (foe.Hand[i].IsRevealed) continue;
            if (slotMap != null && slotMap.TryGetValue(i, out var pinned) && pinned.PinnedKnownCard != null)
            {
                RebindHiddenEntity(clone, foe.Hand[i], pinned.PinnedKnownCard, ZoneRef.Hand, pinned.SpellboostReceived, pinned.FuseReceived);
                continue;
            }
            if (hasReplacedDeck && foe.Hand[i].DrawnFromReplacedDeckEpoch < foe.ReplacedDeckEpoch)
            {
                preRepHandIndices.Add(i);
                preRepEntities.Add(foe.Hand[i]);
                preRepDefs.Add(foe.Hand[i].OriginalDef ?? foe.Hand[i].Def);
            }
            else
            {
                hiddenHandIndices.Add(i);
                mixedEntities.Add(foe.Hand[i]);
                mixedDefs.Add(foe.Hand[i].OriginalDef ?? foe.Hand[i].Def);
            }
        }

        if (preRepEntities.Count > 0)
        {
            ShuffleZoneInPlace(preRepDefs, rng);
            for (int i = 0; i < preRepHandIndices.Count; i++)
            {
                int hIdx = preRepHandIndices[i];
                var ent = preRepEntities[i];
                int sb = slotMap != null && slotMap.TryGetValue(hIdx, out var sbSlot) ? sbSlot.SpellboostReceived : 0;
                int fc = slotMap != null && slotMap.TryGetValue(hIdx, out var fbSlot) ? fbSlot.FuseReceived : 0;
                RebindHiddenEntity(clone, ent, preRepDefs[i], ZoneRef.Hand, sb, fc);
                foe.Hand[hIdx] = ent;
            }
        }

        ShuffleZoneInPlace(mixedDefs, rng);
        int cursor = 0;
        for (int i = 0; i < hiddenHandIndices.Count; i++)
        {
            int hIdx = hiddenHandIndices[i];
            var ent = mixedEntities[cursor];
            var chosenDef = mixedDefs[cursor++];
            int sb = slotMap != null && slotMap.TryGetValue(hIdx, out var sbSlot) ? sbSlot.SpellboostReceived : 0;
            int fc = slotMap != null && slotMap.TryGetValue(hIdx, out var fbSlot) ? fbSlot.FuseReceived : 0;
            RebindHiddenEntity(clone, ent, chosenDef, ZoneRef.Hand, sb, fc);
            foe.Hand[hIdx] = ent;
        }
        foe.Deck.Clear();
        while (cursor < mixedEntities.Count)
        {
            var ent = mixedEntities[cursor];
            var chosenDef = mixedDefs[cursor++];
            RebindHiddenEntity(clone, ent, chosenDef, ZoneRef.Deck, spellboosts: 0);
            foe.Deck.Add(ent);
        }
    }

    private static void SampleOpponentFromBelief(
        BattleState clone,
        PlayerState foe,
        IReadOnlyList<(CardDef Card, double ExpectedCopies)> deckPosterior,
        IReadOnlyList<HiddenSlotBelief> slotBeliefs,
        Random rng)
    {
        var slotMap = slotBeliefs?
            .GroupBy(s => s.HandIndex)
            .ToDictionary(g => g.Key, g => g.First());

        int maxCopies = Math.Max(1, clone.Rules.MaxCopiesPerCard);
        var observedCopies = new Dictionary<int, int>(32);
        var seenPublicEntityIds = new HashSet<int>(32);
        var untrackedHandEntityIds = new HashSet<int>(foe.Hand.Count);

        void RecordObservedCard(int entityId, CardDef def)
        {
            if (def == null || def.IsToken || !seenPublicEntityIds.Add(entityId)) return;
            observedCopies[def.CardId] = Math.Min(maxCopies, observedCopies.GetValueOrDefault(def.CardId) + 1);
        }

        bool hasReplacedDeck = foe.ReplacedDeckEpoch > 0 && foe.ReplacedDeckBaseCardIds.Count > 0;
        var replacedObsCounts = hasReplacedDeck ? new Dictionary<int, int>(16) : null;
        var seenReplacedEntityIds = hasReplacedDeck ? new HashSet<int>(16) : null;
        void RecordReplacedPublic(int entityId, CardDef def)
        {
            if (!hasReplacedDeck || def == null || entityId < foe.ReplacedDeckMinEntityId || !seenReplacedEntityIds!.Add(entityId))
                return;
            replacedObsCounts![def.CardId] = replacedObsCounts.GetValueOrDefault(def.CardId) + 1;
        }

        var preRepHiddenSlots = new List<int>(foe.Hand.Count);
        var postRepHiddenSlots = new List<int>(foe.Hand.Count);
        var preRepUnknownEntities = new List<RuntimeEntity>(foe.Deck.Count + foe.Hand.Count);
        var postRepUnknownEntities = new List<RuntimeEntity>(foe.Deck.Count + foe.Hand.Count);

        for (int i = 0; i < foe.Hand.Count; i++)
        {
            if (foe.Hand[i].IsRevealed)
            {
                var revDef = foe.Hand[i].OriginalDef ?? foe.Hand[i].Def;
                RecordObservedCard(foe.Hand[i].EntityId, revDef);
                RecordReplacedPublic(foe.Hand[i].EntityId, revDef);
                continue;
            }
            if (slotMap != null && slotMap.TryGetValue(i, out var pinned) && pinned.PinnedKnownCard != null)
            {
                // 公开回手或公开衍生入手法术/随从属于 100% 合法公开记忆，严格锚定原卡定义与增幅状态
                RecordObservedCard(foe.Hand[i].EntityId, pinned.PinnedKnownCard);
                RecordReplacedPublic(foe.Hand[i].EntityId, pinned.PinnedKnownCard);
                RebindHiddenEntity(clone, foe.Hand[i], pinned.PinnedKnownCard, ZoneRef.Hand, pinned.SpellboostReceived, pinned.FuseReceived);
                continue;
            }
            untrackedHandEntityIds.Add(foe.Hand[i].EntityId);
            if (hasReplacedDeck && foe.Hand[i].DrawnFromReplacedDeckEpoch >= foe.ReplacedDeckEpoch)
            {
                postRepHiddenSlots.Add(i);
                postRepUnknownEntities.Add(foe.Hand[i]);
            }
            else
            {
                preRepHiddenSlots.Add(i);
                preRepUnknownEntities.Add(foe.Hand[i]);
            }
        }

        if (hasReplacedDeck)
            postRepUnknownEntities.AddRange(foe.Deck);
        else
            preRepUnknownEntities.AddRange(foe.Deck);

        if (preRepUnknownEntities.Count == 0 && postRepUnknownEntities.Count == 0) return;

        void CountPublicZone(List<RuntimeEntity> zone, bool requireRevealed = false, bool skipCrestAndFaith = false)
        {
            for (int i = 0; i < zone.Count; i++)
            {
                var ent = zone[i];
                if (ent == null || (requireRevealed && !ent.IsRevealed)) continue;
                // 纹章 / 信仰不是构筑卡。纹章与主人卡同卡号，若计入，
                // 同一张卡会被「本体 + 它生成的纹章」重复记成 2 张已消耗副本，
                // 决定化采样据此压低该卡的剩余张数，把合法的第 2、3 张判成非法。
                if (skipCrestAndFaith && (ent.IsFaith || ent.Def?.Kind is CardKind.Crest or CardKind.Faith)) continue;
                var baseDef = ent.OriginalDef ?? ent.Def;
                RecordObservedCard(ent.EntityId, baseDef);
                RecordReplacedPublic(ent.EntityId, baseDef);
            }
        }
        CountPublicZone(foe.Board);
        CountPublicZone(foe.Cemetery);
        CountPublicZone(foe.Banished);
        CountPublicZone(foe.CrestArea, skipCrestAndFaith: true);
        CountPublicZone(foe.ExArea, requireRevealed: true);

        for (int i = 0; i < foe.PlayedSnapshotsThisMatch.Count; i++)
        {
            var snap = foe.PlayedSnapshotsThisMatch[i];
            if (snap != null && !untrackedHandEntityIds.Contains(snap.EntityId))
            {
                var snapBaseDef = snap.BaseCardId > 0 && (snap.Def == null || snap.Def.CardId != snap.BaseCardId)
                    ? clone.CardDefOf(snap.BaseCardId) ?? snap.Def
                    : snap.Def;
                RecordObservedCard(snap.EntityId, snapBaseDef);
                RecordReplacedPublic(snap.EntityId, snapBaseDef);
            }
        }

        List<CardDef> remNamedDefs = null;
        int postRepNormalShortfall = 0;
        if (hasReplacedDeck && postRepUnknownEntities.Count > 0)
        {
            remNamedDefs = new List<CardDef>(foe.ReplacedDeckBaseCardIds.Count);
            var deduct = new Dictionary<int, int>(replacedObsCounts!);
            foreach (int cid in foe.ReplacedDeckBaseCardIds)
            {
                if (deduct.TryGetValue(cid, out int used) && used > 0)
                {
                    deduct[cid] = used - 1;
                    continue;
                }
                if (clone.CardDefOf(cid) is { } rDef)
                    remNamedDefs.Add(rDef);
            }
            postRepNormalShortfall = Math.Max(0, postRepUnknownEntities.Count - remNamedDefs.Count);
        }

        int totalNormalNeeded = preRepUnknownEntities.Count + postRepNormalShortfall;
        var sampledDefs = new List<CardDef>(totalNormalNeeded);
        if (totalNormalNeeded > 0)
        {
            // 按期望张数展开加权无放回签池（严格遵守 maxCopies - observedCopies 上限，杜绝有放回造出第 4 张同名卡）
            var ticketPool = new List<(CardDef Card, double Weight)>(deckPosterior.Count * 3);
            var ticketCounts = new Dictionary<int, int>(deckPosterior.Count);

            // 公开信仰面板给出的双向硬约束（SV2 规则：开局 SetupFaith 会为套牌里每一张信仰卡
            // 在**公开可见**的 CrestArea 生成一枚 IsFaith 面板）。因此：
            //   · 面板里没有某信仰卡 => 对手整副套牌 0 张该卡，绝不能被采样进来；
            //   · 面板里有某信仰卡 => 对手套牌必然至少带着它，必须保底出现。
            // 缺了前者会给无信仰对手塞废卡，缺了后者会让「必然存在的关键卡」在搜索里消失，
            // 两者都会让跨卡包的战争迷雾失真。
            var activeFaithCardIds = new HashSet<int>();
            foreach (var crest in foe.CrestArea)
                if (crest is { IsFaith: true, Def.ArtCardId: > 0 })
                    activeFaithCardIds.Add(crest.Def.ArtCardId);


            void AddTicketsUpToCap(CardDef card, double expectedOrWeight, bool decayCopies)
            {
                if (card == null || card.IsToken) return;
                // 未在公开信仰面板中激活的信仰卡，其拷贝数上限直接视为 0。
                if (BattleState.DefinesFaith(card) && !activeFaithCardIds.Contains(card.CardId)) return;
                int cardMax = card.DeckModifiers?.FirstOrDefault(m => m.Kind == DeckModKind.OverrideSelfCopyLimit)?.Value ?? maxCopies;
                int remCap = Math.Max(0, cardMax - observedCopies.GetValueOrDefault(card.CardId) - ticketCounts.GetValueOrDefault(card.CardId));
                if (remCap <= 0) return;
                for (int c = 0; c < remCap; c++)
                {
                    double w = decayCopies
                        ? Math.Clamp(expectedOrWeight - c * 0.45, 0.005, 3.0)
                        : Math.Clamp(expectedOrWeight * Math.Pow(0.6, c), 0.002, 3.0);
                    ticketPool.Add((card, w));
                    ticketCounts[card.CardId] = ticketCounts.GetValueOrDefault(card.CardId) + 1;
                }
            }

            foreach (var (card, expected) in deckPosterior)
                if (expected > 1e-4)
                    AddTicketsUpToCap(card, expected, decayCopies: true);

            if (slotBeliefs != null)
            {
                foreach (var sb in slotBeliefs)
                    foreach (var (card, weight) in sb.Candidates ?? Array.Empty<(CardDef, double)>())
                        if (weight > 1e-4)
                            AddTicketsUpToCap(card, weight, decayCopies: false);
            }

            // 若稀疏后验签池仍不足未知实体数，从对手职业+中立合法构筑卡池中按低先验无放回补齐，绝不突破单卡上限
            if (ticketPool.Count < totalNormalNeeded)
            {
                string foeClan = foe.Leader?.Def?.Clan.IsValid == true ? foe.Leader.Def.Clan.Name : null;
                IEnumerable<CardDef> allKnown = clone._cardPool.Values;
                foreach (var c in allKnown)
                {
                    if (c == null || c.IsToken || c.Kind is not (CardKind.Follower or CardKind.Spell or CardKind.Amulet)) continue;
                    string cClan = c.Clan.IsValid ? c.Clan.Name : "中立";
                    if (!string.IsNullOrEmpty(foeClan) && cClan != "中立" && !string.Equals(cClan, foeClan, StringComparison.OrdinalIgnoreCase))
                        continue;
                    AddTicketsUpToCap(c, 0.002, decayCopies: false);
                }
            }

            if (ticketPool.Count == 0 && !hasReplacedDeck)
            {
                // 可达性：上面的「按职业+中立卡池低先验补齐」已经把 ticketPool 填满，
                // 只有连对手职业卡池都为空（退化夹具）时才会走到这里。
                // 此时若回退 DeterminizeShuffleOpponent 会直接洗对手真实暗牌区 —— 仍然要堵死，
                // 改为从中性先验兜底（该函数本身也不读任何未公开实体）。
                FillOpponentFromPublicPrior(clone, foe, slotBeliefs, rng);
                return;
            }

            if (ticketPool.Count > 0)
            {
                sampledDefs = ticketPool
                    .OrderByDescending(t => Math.Log(Math.Max(1e-9, t.Weight)) - Math.Log(-Math.Log(Math.Clamp(rng.NextDouble(), 1e-9, 1.0 - 1e-9))))
                    .Take(totalNormalNeeded)
                    .Select(t => t.Card)
                    .ToList();

                // 已激活信仰卡的保底：公开面板证明它必然在套牌里，但若对手一张都还没打出，
                // observedCopies 为 0、后验也未必给它高权重，采样很容易把它整个漏掉。
                // 这里逐个检查，缺的第 1 张强制替换进 sampledDefs（该卡上限已由 ticket 机制计入）。
                // 用递减游标，每张信仰卡占一个**不同**的低权重槽位。
                // 旧写法对每个 fid 都写 sampledDefs[Count-1]：当公开面板里有 >= 2 张
                // 未现身的信仰卡时，第 2 张会无条件覆盖第 1 张刚保底放入的位置，
                // 直接打破「面板里每张信仰卡都必然在套牌中」这条不变量。
                // 跳过已经是信仰卡的槽位，避免把刚写入的又换掉。
                int replaceIdx = sampledDefs.Count - 1;
                foreach (int fid in activeFaithCardIds)
                {
                    if (observedCopies.GetValueOrDefault(fid) > 0) continue;
                    if (sampledDefs.Any(d => d.CardId == fid)) continue;
                    var faithDef = clone.CardDefOf(fid);
                    if (faithDef == null) continue;
                    while (replaceIdx >= 0 && activeFaithCardIds.Contains(sampledDefs[replaceIdx].CardId))
                        replaceIdx--;
                    if (replaceIdx < 0) break;
                    sampledDefs[replaceIdx--] = faithDef;
                }

                // A sparse pool can require synthetic copies, but must never recover a real hidden identity.
                for (int fallbackIdx = 0; sampledDefs.Count < totalNormalNeeded; fallbackIdx++)
                    sampledDefs.Add(ticketPool[fallbackIdx % ticketPool.Count].Card);
            }
        }

        // A. 若对手已公开替换牌库（如《深渊之主》替换为启示录牌组），基于公开具名牌组扣减已暴露张数；
        //    若换牌库后又将普通暗牌洗回牌库（如深渊后开《超越次元》），缺口从普通信念池无放回补齐后混合洗匀，杜绝凭空复制第 2 张宣判！
        if (hasReplacedDeck && postRepUnknownEntities.Count > 0 && remNamedDefs != null)
        {
            while (remNamedDefs.Count < postRepUnknownEntities.Count && sampledDefs.Count > 0)
            {
                int takeIdx = sampledDefs.Count - 1;
                remNamedDefs.Add(sampledDefs[takeIdx]);
                sampledDefs.RemoveAt(takeIdx);
            }
            ShuffleZoneInPlace(remNamedDefs, rng);
            int repCursor = 0;
            foreach (int hIdx in postRepHiddenSlots)
            {
                var ent = postRepUnknownEntities[repCursor];
                var chosen = repCursor < remNamedDefs.Count ? remNamedDefs[repCursor] : ent.Def;
                repCursor++;
                int sbCount = slotMap != null && slotMap.TryGetValue(hIdx, out var sb) ? sb.SpellboostReceived : 0;
                int fuseCount = slotMap != null && slotMap.TryGetValue(hIdx, out var fb) ? fb.FuseReceived : 0;
                RebindHiddenEntity(clone, ent, chosen, ZoneRef.Hand, sbCount, fuseCount);
                foe.Hand[hIdx] = ent;
            }
            foe.Deck.Clear();
            while (repCursor < postRepUnknownEntities.Count)
            {
                var ent = postRepUnknownEntities[repCursor];
                var chosen = repCursor < remNamedDefs.Count ? remNamedDefs[repCursor] : ent.Def;
                repCursor++;
                RebindHiddenEntity(clone, ent, chosen, ZoneRef.Deck, spellboosts: 0);
                foe.Deck.Add(ent);
            }
        }

        if (preRepUnknownEntities.Count == 0 || sampledDefs.Count == 0) return;

        int entCursor = 0;
        foreach (int hIdx in preRepHiddenSlots)
        {
            var ent = preRepUnknownEntities[entCursor++];
            CardDef chosenDef;
            int spellboosts = slotMap != null && slotMap.TryGetValue(hIdx, out var rawSb) ? rawSb.SpellboostReceived : 0;
            int fuseCount = slotMap != null && slotMap.TryGetValue(hIdx, out var rawFb) ? rawFb.FuseReceived : 0;
            if (slotMap != null && slotMap.TryGetValue(hIdx, out var sb) && sb.Candidates is { Count: > 0 })
            {
                var affinity = sb.Candidates.ToDictionary(x => x.Card.CardId, x => x.Weight);
                int bestPoolIdx = 0;
                double bestScore = double.NegativeInfinity;
                for (int k = 0; k < sampledDefs.Count; k++)
                {
                    double w = affinity.GetValueOrDefault(sampledDefs[k].CardId, 0.01);
                    double g = Math.Log(Math.Max(1e-9, w)) - Math.Log(-Math.Log(Math.Clamp(rng.NextDouble(), 1e-9, 1.0 - 1e-9)));
                    if (g > bestScore) { bestScore = g; bestPoolIdx = k; }
                }
                chosenDef = sampledDefs[bestPoolIdx];
                sampledDefs.RemoveAt(bestPoolIdx);
            }
            else
            {
                int pick = rng.Next(sampledDefs.Count);
                chosenDef = sampledDefs[pick];
                sampledDefs.RemoveAt(pick);
            }

            RebindHiddenEntity(clone, ent, chosenDef, ZoneRef.Hand, spellboosts, fuseCount);
            foe.Hand[hIdx] = ent;
        }

        if (!hasReplacedDeck)
        {
            foe.Deck.Clear();
            for (int i = 0; i < sampledDefs.Count && entCursor < preRepUnknownEntities.Count; i++)
            {
                var ent = preRepUnknownEntities[entCursor++];
                RebindHiddenEntity(clone, ent, sampledDefs[i], ZoneRef.Deck, spellboosts: 0);
                foe.Deck.Add(ent);
            }
        }
    }

    /// <summary>
    /// 信念签池为空时的最后兜底：只用**公开可得**的信息（对手主战者职业 + 中立）重建暗牌区。
    /// 严禁触碰 foe.Hand / foe.Deck 里未公开实体的真实 Def —— 那正是战争迷雾要防的东西。
    /// </summary>
    private static void FillOpponentFromPublicPrior(
        BattleState clone, PlayerState foe, IReadOnlyList<HiddenSlotBelief> slotBeliefs, Random rng)
    {
        var slotMap = slotBeliefs?.GroupBy(s => s.HandIndex).ToDictionary(g => g.Key, g => g.First());
        string foeClan = foe.Leader?.Def?.Clan.IsValid == true ? foe.Leader.Def.Clan.Name : null;

        // 公开信仰面板同样是硬约束：面板里没有的信仰卡，对手套牌里就是 0 张，
        // 兜底池里也必须一并排除，否则这条兜底路径会绕过 SampleOpponentFromBelief 的过滤。
        var activeFaithCardIds = new HashSet<int>();
        foreach (var crest in foe.CrestArea)
            if (crest is { IsFaith: true, Def.ArtCardId: > 0 })
                activeFaithCardIds.Add(crest.Def.ArtCardId);

        var pool = new List<CardDef>();
        foreach (var c in clone._cardPool.Values)
        {
            if (c == null || c.IsToken) continue;
            if (c.Kind is not (CardKind.Follower or CardKind.Spell or CardKind.Amulet)) continue;
            if (BattleState.DefinesFaith(c) && !activeFaithCardIds.Contains(c.CardId)) continue;
            string cClan = c.Clan.IsValid ? c.Clan.Name : "中立";
            if (!string.IsNullOrEmpty(foeClan) && cClan != "中立"
                && !string.Equals(cClan, foeClan, StringComparison.OrdinalIgnoreCase)) continue;
            pool.Add(c);
        }
        if (pool.Count == 0)
            throw new InvalidOperationException("Cannot sample an opponent world without public card candidates.");

        // 公开区已消耗的拷贝数：与 SampleOpponentFromBelief 同口径，
        // 用于把「有放回均匀抽样」换成「带单卡上限的无放回签池」。
        // 旧实现直接 rng.Next(pool.Count) 有放回抽，既不扣已公开副本数也不看
        // OverrideSelfCopyLimit，小卡池下能给对手塞进第 4 张同名虹卡。
        int maxCopies = Math.Max(1, clone.Rules.MaxCopiesPerCard);
        var observedCopies = new Dictionary<int, int>(32);
        var seenPublicEntityIds = new HashSet<int>(32);
        void RecordObserved(int entityId, CardDef def)
        {
            if (def == null || def.IsToken || !seenPublicEntityIds.Add(entityId)) return;
            observedCopies[def.CardId] = Math.Min(maxCopies, observedCopies.GetValueOrDefault(def.CardId) + 1);
        }
        var untrackedHandIds = new HashSet<int>(foe.Hand.Count);
        for (int i = 0; i < foe.Hand.Count; i++)
        {
            var h = foe.Hand[i];
            if (h == null) continue;
            if (slotMap != null && slotMap.TryGetValue(i, out var pv) && pv.PinnedKnownCard != null)
            {
                RecordObserved(h.EntityId, pv.PinnedKnownCard);
                continue;
            }
            if (h.IsRevealed) RecordObserved(h.EntityId, h.OriginalDef ?? h.Def);
            else untrackedHandIds.Add(h.EntityId);
        }
        foreach (var z in new[] { foe.Board, foe.Cemetery, foe.Banished, foe.CrestArea })
            foreach (var e in z)
                if (e != null) RecordObserved(e.EntityId, e.OriginalDef ?? e.Def);
        foreach (var e in foe.ExArea)
            if (e is { IsRevealed: true }) RecordObserved(e.EntityId, e.OriginalDef ?? e.Def);
        foreach (var snap in foe.PlayedSnapshotsThisMatch)
            if (snap != null && !untrackedHandIds.Contains(snap.EntityId))
            {
                var bd = snap.BaseCardId > 0 && (snap.Def == null || snap.Def.CardId != snap.BaseCardId)
                    ? clone.CardDefOf(snap.BaseCardId) ?? snap.Def : snap.Def;
                RecordObserved(snap.EntityId, bd);
            }

        // 无放回签池：每张卡最多 (cardMax - observedCopies) 张，抽到即移除。
        var ticketPool = new List<CardDef>(pool.Count * 3);
        foreach (var c in pool)
        {
            int cardMax = c.DeckModifiers?.FirstOrDefault(m => m.Kind == DeckModKind.OverrideSelfCopyLimit)?.Value ?? maxCopies;
            int remCap = Math.Max(0, cardMax - observedCopies.GetValueOrDefault(c.CardId));
            for (int k = 0; k < remCap; k++) ticketPool.Add(c);
        }
        // 退化路径计数：签池耗尽说明「未知实体数 > 合法可采样上限」，
        // 只有小卡池夹具才会发生。此时仍写日志式上限，不做无上限爆炸。
        int degeneratePicks = 0;
        CardDef TakeFromPool()
        {
            if (ticketPool.Count == 0)
            {
                // 签池耗尽（未知实体数超过合法上限，仅小卡池夹具会出现）：
                // 仍只在**公开池内**取卡，绝不读未公开实体；
                // 但明确走可观测的退化计数，而不是假装无放回抽样仍然有效。
                degeneratePicks++;
                return pool[rng.Next(pool.Count)];
            }
            int idx = rng.Next(ticketPool.Count);
            var pick = ticketPool[idx];
            ticketPool.RemoveAt(idx);
            return pick;
        }

        // 已激活但尚未现身的信仰卡：排除条件必须覆盖**所有**公开区，
        // 包括战场与已打出快照，并考虑变形前的 OriginalDef ——
        // 漏掉任何一处都会把「已经现身但被变形/上场」的信仰卡又塞一遍。
        var pendingFaith = activeFaithCardIds
            .Where(fid => observedCopies.GetValueOrDefault(fid) == 0)
            .Select(fid => clone.CardDefOf(fid))
            .Where(d => d != null)
            .ToList();

        // 先算出「可被随机填充的槽位」：排除已由 PinnedKnownCard 锚定的公开明牌槽。
        var fillableHandIdx = new List<int>();
        for (int i = 0; i < foe.Hand.Count; i++)
        {
            var ent = foe.Hand[i];
            if (ent == null || ent.IsRevealed) continue;
            if (slotMap != null && slotMap.TryGetValue(i, out var pinned) && pinned.PinnedKnownCard != null)
            {
                // 锚定槽：保留公开记忆，并如实还原该槽的增幅/融合状态。
                RebindHiddenEntity(clone, ent, pinned.PinnedKnownCard, ZoneRef.Hand,
                    pinned.SpellboostReceived, pinned.FuseReceived);
                continue;
            }
            fillableHandIdx.Add(i);
        }

        // 信仰保底优先占用可填充槽位（打乱后取），绝不能覆盖 PinnedKnownCard，
        // 也不能像旧实现那样固定塞进 Hand[0]。
        ShuffleZoneInPlace(fillableHandIdx, rng);
        int faithUsed = 0;
        var faithBySlot = new Dictionary<int, CardDef>();
        foreach (var fDef in pendingFaith)
        {
            if (faithUsed >= fillableHandIdx.Count) break;
            faithBySlot[fillableHandIdx[faithUsed++]] = fDef;
        }

        foreach (int i in fillableHandIdx)
        {
            var ent = foe.Hand[i];
            if (ent == null) continue;
            var chosen = faithBySlot.TryGetValue(i, out var fd) ? fd : TakeFromPool();   // 退化次数由 TakeFromPool 内计数
            int sb = slotMap != null && slotMap.TryGetValue(i, out var sv) ? sv.SpellboostReceived : 0;
            int fc = slotMap != null && slotMap.TryGetValue(i, out var fv) ? fv.FuseReceived : 0;
            RebindHiddenEntity(clone, ent, chosen, ZoneRef.Hand, sb, fc);
        }
        foreach (var ent in foe.Deck)
        {
            if (ent == null) continue;
            RebindHiddenEntity(clone, ent, TakeFromPool(), ZoneRef.Deck, 0);
        }
    }

    private static void RebindHiddenEntity(BattleState state, RuntimeEntity ent, CardDef newDef, ZoneRef zone, int spellboosts, int fuseCount = 0)
    {
        if (newDef == null) return;
        state.ClearFuseMaterials(ent);
        ent.OriginalDef = null;
        ent.NetHandCost = null;
        ent.Def = newDef;
        ent.ResetToPrintedValues();
        ent.Zone = zone;
        ent.IsRevealed = false;
        // 统一走内核唯一属性挂载点：完整还原 PassiveAura 常驻初始计数器（如暴风破 X=2）、常驻关键词、护符倒计时、兵种与印刷属性
        state.MountInnateProperties(ent);

        if (zone == ZoneRef.Hand && fuseCount > 0 && (newDef.HasFuse || (newDef.Abilities?.Any(a => a?.Trigger?.Event == CoreEvent.OnFuse) ?? false)))
        {
            var fuseCntKey = state.Schema.Counter("fuse_count");
            var fuseCostKey = state.Schema.Counter("fuse_cost");
            var fuseKindsKey = state.Schema.Counter("fuse_kinds");
            var fEval = new VmEval(state);

            static bool FuseTargetsSelf(TargetSpec t)
                => t == null || (t.SourceKind == TargetSourceKind.Slot && t.Slot == TargetSpec.SlotSelf);

            void ReplayFuseBody(IReadOnlyList<EffectNode> body, VmScope scope, ref bool transformed)
            {
                if (body == null || transformed) return;
                for (int nIdx = 0; nIdx < body.Count && !transformed; nIdx++)
                {
                    var node = body[nIdx];
                    if (node == null) continue;
                    if (node.If != null && !fEval.EvalBool(node.If, scope)) continue;
                    switch (node)
                    {
                        case TransformNode tn when FuseTargetsSelf(tn.Target) && tn.IntoCardId > 0:
                        {
                            if (state.CardDefOf(tn.IntoCardId) is { } intoDef)
                            {
                                ent.OriginalDef = null;
                                ent.Def = intoDef;
                                ent.ResetToPrintedValues();
                                ent.Zone = zone;
                                ent.IsRevealed = false;
                                state.MountInnateProperties(ent);
                                transformed = true;
                            }
                            break;
                        }
                        case ModifyKeywordNode kwMod when FuseTargetsSelf(kwMod.Target) && kwMod.Keyword.IsValid:
                        {
                            if (kwMod.Op == KeywordOp.Grant) ent.Keywords.Add(kwMod.Keyword);
                            else if (kwMod.Op == KeywordOp.Remove) ent.Keywords.Remove(kwMod.Keyword);
                            break;
                        }
                        case ModifyStatsNode ms when FuseTargetsSelf(ms.Target) && ms.Op == StatModOp.Add:
                        {
                            if (ms.Attack != null && !ms.MaxLifeOnly) ent.Attack = Math.Max(0, ent.Attack + fEval.EvalNum(ms.Attack, scope));
                            if (ms.Life != null)
                            {
                                int dl = fEval.EvalNum(ms.Life, scope);
                                ent.MaxLife = Math.Max(1, ent.MaxLife + dl);
                                if (!ms.MaxLifeOnly) ent.Life = Math.Max(1, ent.Life + dl);
                            }
                            break;
                        }
                        case ConditionalNode cn:
                        {
                            var branch = fEval.EvalBool(cn.Condition, scope) ? cn.Then : cn.Else;
                            ReplayFuseBody(branch, scope, ref transformed);
                            break;
                        }
                    }
                }
            }

            for (int f = 1; f <= fuseCount && (ent.Def.HasFuse || (ent.Def.Abilities?.Any(a => a?.Trigger?.Event == CoreEvent.OnFuse) ?? false)); f++)
            {
                ent.Counters[fuseCntKey] = ent.Counters.GetValueOrDefault(fuseCntKey) + 1;
                ent.Counters[fuseCostKey] = ent.Counters.GetValueOrDefault(fuseCostKey) + 1;
                if (ent.FusedKinds.Count < 3)
                    ent.FusedKinds.Add(-f);
                ent.Counters[fuseKindsKey] = ent.FusedKinds.Count;

                if (ent.Def.Abilities == null) continue;
                bool transformed = false;
                foreach (var ab in ent.Def.Abilities)
                {
                    if (ab?.Trigger?.Event != CoreEvent.OnFuse || ab.Body == null) continue;
                    var scope = new VmScope { Owner = ZoneScope.Self, Controller = ent.PlayerId, Source = EntityRef.From(ent) };
                    if (ab.Condition != null && !fEval.EvalBool(ab.Condition, scope)) continue;
                    ReplayFuseBody(ab.Body, scope, ref transformed);
                    if (transformed) break;
                }
            }
        }

        if (zone == ZoneRef.Hand && spellboosts > 0 && TurnRunner.ReadsSpellboost(newDef))
        {
            var sbKey = state.Schema.Counter("spellboost");
            var eval = new VmEval(state);

            static bool TargetsSelf(TargetSpec t)
                => t == null || (t.SourceKind == TargetSourceKind.Slot && t.Slot == TargetSpec.SlotSelf);

            void ReplaySpellboostBody(IReadOnlyList<EffectNode> body, VmScope scope, ref bool transformed)
            {
                if (body == null || transformed) return;
                for (int nIdx = 0; nIdx < body.Count && !transformed; nIdx++)
                {
                    var node = body[nIdx];
                    if (node == null) continue;
                    if (node.If != null && !eval.EvalBool(node.If, scope)) continue;

                    switch (node)
                    {
                        case ModifyCostNode mc when TargetsSelf(mc.Target):
                        {
                            int val = mc.Value != null ? eval.EvalNum(mc.Value, scope) : -1;
                            ent.Cost = mc.Op switch
                            {
                                CostModOp.Add => Math.Max(0, ent.Cost + val),
                                CostModOp.Set => Math.Max(0, val),
                                CostModOp.Halve => (ent.Cost + 1) / 2,
                                _ => ent.Cost,
                            };
                            break;
                        }
                        case ModifyCounterNode mctr when mctr.Target != null && TargetsSelf(mctr.Target) && mctr.Counter.IsValid:
                        {
                            int delta = mctr.Delta != null ? eval.EvalNum(mctr.Delta, scope) : 1;
                            int cur = ent.Counters.GetValueOrDefault(mctr.Counter);
                            ent.Counters[mctr.Counter] = mctr.Op switch
                            {
                                CounterOp.Add => cur + delta,
                                CounterOp.Set => delta,
                                _ => cur,
                            };
                            break;
                        }
                        case ModifyStatsNode ms when TargetsSelf(ms.Target):
                        {
                            if (ms.Op == StatModOp.Add)
                            {
                                if (ms.Attack != null && !ms.MaxLifeOnly) ent.Attack = Math.Max(0, ent.Attack + eval.EvalNum(ms.Attack, scope));
                                if (ms.Life != null)
                                {
                                    int dl = eval.EvalNum(ms.Life, scope);
                                    ent.MaxLife = Math.Max(1, ent.MaxLife + dl);
                                    if (!ms.MaxLifeOnly) ent.Life = Math.Max(1, ent.Life + dl);
                                }
                            }
                            else if (ms.Op == StatModOp.Set)
                            {
                                if (ms.Attack != null && !ms.MaxLifeOnly) ent.Attack = Math.Max(0, eval.EvalNum(ms.Attack, scope));
                                if (ms.Life != null)
                                {
                                    int nl = Math.Max(1, eval.EvalNum(ms.Life, scope));
                                    ent.MaxLife = nl;
                                    if (!ms.MaxLifeOnly) ent.Life = nl;
                                }
                            }
                            break;
                        }
                        case TransformNode tn when TargetsSelf(tn.Target) && tn.IntoCardId > 0:
                        {
                            if (state.CardDefOf(tn.IntoCardId) is { } intoDef)
                            {
                                ent.OriginalDef = null;
                                ent.Def = intoDef;
                                ent.ResetToPrintedValues();
                                ent.Zone = zone;
                                ent.IsRevealed = false;
                                state.MountInnateProperties(ent);
                                transformed = true;
                            }
                            break;
                        }
                        case ConditionalNode cn:
                        {
                            var branch = eval.EvalBool(cn.Condition, scope) ? cn.Then : cn.Else;
                            ReplaySpellboostBody(branch, scope, ref transformed);
                            break;
                        }
                    }
                }
            }

            for (int s = 0; s < spellboosts && TurnRunner.ReadsSpellboost(ent.Def); s++)
            {
                ent.Counters[sbKey] = ent.Counters.GetValueOrDefault(sbKey) + 1;
                if (ent.Def.Abilities == null) continue;
                bool transformed = false;
                foreach (var ab in ent.Def.Abilities)
                {
                    if (ab?.Trigger?.Event != CoreEvent.OnSpellboost || ab.Body == null) continue;
                    var scope = new VmScope { Owner = ZoneScope.Self, Controller = ent.PlayerId, Source = EntityRef.From(ent) };
                    if (ab.Condition != null && !eval.EvalBool(ab.Condition, scope)) continue;
                    ReplaySpellboostBody(ab.Body, scope, ref transformed);
                    if (transformed) break;
                }
            }
        }
    }

    private static void ShuffleZoneInPlace<T>(List<T> list, Random rng)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}
