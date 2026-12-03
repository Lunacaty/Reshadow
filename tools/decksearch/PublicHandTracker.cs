using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;
using ShadowverseFan.DeckSearch.Omega;

namespace ShadowverseFan.DeckSearch;

internal enum HandSlotOrigin
{
    Unknown = 0,
    OpeningKept = 1,
    MulliganDrawn = 2,
    NaturalDraw = 3,
    GeneratedOrTutor = 4,
    BouncedKnown = 5,
}

internal sealed record PublicSlotView(
    int SlotIndex,
    int EntityId,
    int EntrySerial,
    int TurnEntered,
    int TurnsHeld,
    bool KeptInMulligan,
    HandSlotOrigin Origin,
    int SpellboostCountReceived,
    int FuseCountOnSlot,
    int? KnownCardId,
    bool IsCurrentlyRevealed = false);

/// <summary>
/// 严格遵守战争迷雾的对手公开手牌槽位与历史追踪器。
/// 铁律：对未明牌的对手手牌（!entity.IsRevealed），绝不读取 entity.Def 或 CardId！
/// 仅依据公开槽位身份（EntityId + EntrySerial）、起手换牌保留情况、对手施放法术/增幅次数、融合次数与已打出/进墓明牌记录构建信息集特征。
/// </summary>
internal sealed class PublicHandTracker(int viewerPlayerId)
{
    private sealed class SlotRecord
    {
        public int EntityId;
        public int EntrySerial;
        public int TurnEntered;
        public bool KeptInMulligan;
        public HandSlotOrigin Origin;
        public int Spellboosts;
        public int FuseCount;
        public int? KnownCardId;
    }

    private readonly int _viewer = viewerPlayerId;
    private readonly int _foe = 1 - viewerPlayerId;
    private readonly Dictionary<(int EntityId, int EntrySerial), SlotRecord> _slots = new();
    private readonly Dictionary<int, int> _observedFoeCardCounts = new();
    private readonly HashSet<int> _observedFoeEntityIds = new();
    private readonly Dictionary<int, int> _publicEntityCards = [];
    private readonly List<int> _unspentPpHistory = new();
    private readonly Queue<int> _pendingPublicHandSpawns = new();
    private readonly HashSet<(int EntityId, int EntrySerial)> _deckDrawnKeys = new();
    private int _pendingPostDrawBoost;
    private int _processedPlayedSnapCount;
    private int _processedEventIdx;
    private int _recordedFoeTurns;
    private bool _mulliganRecorded;
    private bool _rosterHistorySupported = true;
    private readonly Dictionary<int, int> _originalReveals = new();
    private readonly HashSet<int> _revealedOriginalEntities = new();
    private readonly Dictionary<string, double> _rosterLogLikelihoods = new(StringComparer.Ordinal);
    private int _lastRosterActionTurn = -1;
    internal OmegaPublicHistory BeliefHistory { get; private set; } = new();
    private readonly HashSet<string> _beliefHandKeys = new(StringComparer.Ordinal);
    private sealed record ParticleActionEvidence(Dictionary<string, double> Mass,
        Func<OmegaRosterWorld, double> EvaluateAdditional,
        Func<IReadOnlyList<OmegaRosterWorld>, IReadOnlyList<double>> EvaluateAdditionalBatch)
    {
        internal Dictionary<string, double> BatchMass { get; } = new(StringComparer.Ordinal);
    }
    private readonly Dictionary<long, ParticleActionEvidence> _particleActionMass = [];
    internal double ParticleActionLikelihood(OmegaRosterWorld world, OmegaPublicObservation observation)
    {
        if (!_particleActionMass.TryGetValue(observation.Sequence, out var evidence)) return 0;
        if (evidence.Mass.TryGetValue(world.Key, out double known)) return known;
        if (evidence.BatchMass.TryGetValue(world.Key, out known)) return known;
        double result = evidence.EvaluateAdditional?.Invoke(world) ?? 0;
        if (!double.IsFinite(result) || result < 0 || result > 1 + 1e-7)
            throw new InvalidDataException("Frozen opponent policy returned an invalid observation likelihood.");
        if (evidence.Mass.Count < 512) evidence.Mass.TryAdd(world.Key, Math.Min(1, result));
        return Math.Min(1, result);
    }

    internal void PrimeParticleActionLikelihood(IReadOnlyList<OmegaRosterWorld> worlds, OmegaPublicObservation observation)
    {
        if (!_particleActionMass.TryGetValue(observation.Sequence, out var evidence) || evidence.EvaluateAdditionalBatch == null) return;
        var needed = worlds.Select(world => world.Key).ToHashSet(StringComparer.Ordinal);
        foreach (string key in evidence.BatchMass.Keys.Where(key => !needed.Contains(key)).ToArray()) evidence.BatchMass.Remove(key);
        var missing = worlds.DistinctBy(world => world.Key).Where(world => !evidence.Mass.ContainsKey(world.Key) &&
            !evidence.BatchMass.ContainsKey(world.Key)).ToArray();
        if (missing.Length == 0) return;
        var values = evidence.EvaluateAdditionalBatch(missing);
        if (values == null || values.Count != missing.Length || values.Any(value => !double.IsFinite(value) || value < 0 || value > 1 + 1e-7))
            throw new InvalidDataException("Invalid frozen opponent likelihood batch.");
        for (int index = 0; index < missing.Length; index++)
        {
            double value = Math.Min(1, values[index]);
            evidence.BatchMass.Add(missing[index].Key, value);
            if (evidence.Mass.Count < 512) evidence.Mass.TryAdd(missing[index].Key, value);
        }
    }

    internal void RecordParticleAction(int turn, IReadOnlyDictionary<string, double> mass, string action,
        Func<OmegaRosterWorld, double> evaluateAdditional = null,
        Func<IReadOnlyList<OmegaRosterWorld>, IReadOnlyList<double>> evaluateAdditionalBatch = null)
    {
        var copy = mass.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        if (copy.Values.Any(x => !double.IsFinite(x) || x < 0 || x > 1))
            throw new InvalidDataException("Invalid frozen opponent action likelihood.");
        long sequence = BeliefHistory.LastSequence + 1;
        _particleActionMass.Add(sequence, new(copy, evaluateAdditional, evaluateAdditionalBatch));
        BeliefHistory.Add(_foe, turn, OmegaObservationKind.Action, detail: action);
    }
    public IReadOnlyDictionary<int, int> OriginalReveals => _originalReveals;
    public bool RosterHistorySupported => _mulliganRecorded && _rosterHistorySupported;
    public IReadOnlyDictionary<string, double> RosterLogLikelihoods => _rosterLogLikelihoods;

    internal void RecordRosterAction(int turn, IReadOnlyDictionary<string, double> evidence)
    {
        if (turn <= _lastRosterActionTurn) throw new InvalidOperationException("Opponent turn evidence was already applied.");
        _lastRosterActionTurn = turn;
        foreach (var (key, value) in evidence)
            _rosterLogLikelihoods[key] = _rosterLogLikelihoods.GetValueOrDefault(key) + value;
    }

    internal bool HasRosterAction(int turn) => turn <= _lastRosterActionTurn;

    public IReadOnlyDictionary<int, int> ObservedOpponentCards => _observedFoeCardCounts;
    public IReadOnlyList<int> OpponentUnspentPpHistory => _unspentPpHistory;
    public int? LastOpponentUnspentPp => _unspentPpHistory.Count > 0 ? _unspentPpHistory[^1] : null;

    public void ResetEventCursor() => _processedEventIdx = 0;

    /// <summary>为推演分支复制公开追踪快照（克隆态 EventLog 从空开始，自动将事件游标归零）。</summary>
    public PublicHandTracker CloneForRollout()
    {
        var copy = new PublicHandTracker(_viewer)
        {
            _pendingPostDrawBoost = _pendingPostDrawBoost,
            _processedPlayedSnapCount = _processedPlayedSnapCount,
            _processedEventIdx = 0,
            _recordedFoeTurns = _recordedFoeTurns,
            _mulliganRecorded = _mulliganRecorded,
            _rosterHistorySupported = _rosterHistorySupported,
            _lastRosterActionTurn = _lastRosterActionTurn,
        };
        foreach (var kv in _slots)
        {
            var s = kv.Value;
            copy._slots[kv.Key] = new SlotRecord
            {
                EntityId = s.EntityId,
                EntrySerial = s.EntrySerial,
                TurnEntered = s.TurnEntered,
                KeptInMulligan = s.KeptInMulligan,
                Origin = s.Origin,
                Spellboosts = s.Spellboosts,
                FuseCount = s.FuseCount,
                KnownCardId = s.KnownCardId,
            };
        }
        foreach (var kv in _observedFoeCardCounts) copy._observedFoeCardCounts[kv.Key] = kv.Value;
        foreach (int id in _observedFoeEntityIds) copy._observedFoeEntityIds.Add(id);
        foreach (var (id, card) in _publicEntityCards) copy._publicEntityCards.Add(id, card);
        foreach (int sp in _pendingPublicHandSpawns) copy._pendingPublicHandSpawns.Enqueue(sp);
        foreach (var dk in _deckDrawnKeys) copy._deckDrawnKeys.Add(dk);
        copy._unspentPpHistory.AddRange(_unspentPpHistory);
        foreach (var (id, count) in _originalReveals) copy._originalReveals.Add(id, count);
        copy._revealedOriginalEntities.UnionWith(_revealedOriginalEntities);
        foreach (var (key, value) in _rosterLogLikelihoods) copy._rosterLogLikelihoods.Add(key, value);
        copy.BeliefHistory = BeliefHistory.Clone();
        copy._beliefHandKeys.UnionWith(_beliefHandKeys);
        foreach (var (sequence, evidence) in _particleActionMass)
        {
            var cloned = new ParticleActionEvidence(new(evidence.Mass, StringComparer.Ordinal), evidence.EvaluateAdditional, evidence.EvaluateAdditionalBatch);
            foreach (var pair in evidence.BatchMass) cloned.BatchMass.Add(pair.Key, pair.Value);
            copy._particleActionMass.Add(sequence, cloned);
        }
        return copy;
    }

    public static void SyncAndTrimEventLog(BattleState state, PublicHandTracker t0, PublicHandTracker t1, int threshold = 64, bool midAbilityPending = false)
    {
        t0?.Sync(state, midAbilityPending);
        t1?.Sync(state, midAbilityPending);
        if (state.EventLog.Count > threshold)
        {
            state.EventLog.Clear();
            t0?.ResetEventCursor();
            t1?.ResetEventCursor();
        }
    }

    /// <summary>在起手发完 4 张牌、执行 Mulligan 前调用，记录起手初始槽位身份（不读牌面）。</summary>
    public void RecordPreMulliganHand(BattleState state)
    {
        var hand = state.Players[_foe].Hand;
        _slots.Clear();
        _pendingPublicHandSpawns.Clear();
        _deckDrawnKeys.Clear();
        _pendingPostDrawBoost = 0;
        foreach (var e in hand)
        {
            _slots[(e.EntityId, e.EntrySerial)] = new SlotRecord
            {
                EntityId = e.EntityId,
                EntrySerial = e.EntrySerial,
                TurnEntered = 0,
                KeptInMulligan = true,
                Origin = HandSlotOrigin.OpeningKept,
                KnownCardId = e.IsRevealed ? e.Def?.CardId : null,
            };
        }
    }

    /// <summary>在 ConfirmMulligan 后调用：凡 EntrySerial/EntityId 仍留在手牌的即为起手特意保留的核心牌。</summary>
    public void RecordPostMulliganHand(BattleState state)
    {
        if (_mulliganRecorded) return;
        _mulliganRecorded = true;

        // ConfirmMulligan() 内部会立即执行先手第 1 回合的 StartTurn（写入 TurnStart 并抽第 1 回合牌）；
        // 必须将先手第 1 回合自然抽牌与换牌阶段补牌严格区分，并把事件游标停在首个 TurnStart 处交由 Sync 增量处理。
        int firstTurnStartIdx = -1;
        var turn1AddedKeys = new HashSet<(int EntityId, int EntrySerial)>();
        for (int i = 0; i < state.EventLog.Count; i++)
        {
            var ev = state.EventLog[i];
            if (ev == null) continue;
            if (firstTurnStartIdx < 0 && ev.Kind == CoreEvent.TurnStart)
                firstTurnStartIdx = i;
            if (firstTurnStartIdx >= 0
                && ev.PlayerId == _foe
                && ev.Kind is CoreEvent.OnDeckToHand or CoreEvent.OnAddToHand
                && ev.Subject is { } sRef)
            {
                turn1AddedKeys.Add((sRef.EntityId, sRef.EntrySerial));
            }
        }

        var hand = state.Players[_foe].Hand;
        var currentKeys = new HashSet<(int, int)>();
        foreach (var e in hand)
        {
            var key = (e.EntityId, e.EntrySerial);
            currentKeys.Add(key);
            if (turn1AddedKeys.Contains(key))
                continue;
            if (!_slots.ContainsKey(key))
            {
                _slots[key] = new SlotRecord
                {
                    EntityId = e.EntityId,
                    EntrySerial = e.EntrySerial,
                    TurnEntered = 0,
                    KeptInMulligan = false,
                    Origin = HandSlotOrigin.MulliganDrawn,
                    KnownCardId = e.IsRevealed ? e.Def?.CardId : null,
                };
            }
        }
        foreach (var stale in _slots.Keys.Where(k => !currentKeys.Contains(k)).ToArray())
            _slots.Remove(stale);
        _processedEventIdx = firstTurnStartIdx >= 0 ? firstTurnStartIdx : state.EventLog.Count;
        foreach (var key in _slots.Keys.OrderBy(k => k.EntityId).ThenBy(k => k.EntrySerial))
        {
            string slot = OpponentRosterBelief.SlotKey(key.EntityId, key.EntrySerial);
            if (_beliefHandKeys.Add(slot)) BeliefHistory.Add(_foe, 0, OmegaObservationKind.Draw, slot);
        }
    }

    /// <summary>每次主阶段观测前同步公开增量事件与手牌槽位。</summary>
    public void Sync(BattleState state, bool midAbilityPending = false)
    {
        var foeState = state.Players[_foe];
        int foeTurn = state.PlayerTurnNumber(_foe);

        // 1. 统计对手已公开暴露的真实独立构筑卡实体（覆盖打出历史 + 战场/墓地/消失/纹章/已公开EX区，严禁扫描暗牌区 FuseMaterial；按 EntityId 去重且还原激奏/结晶本体卡）
        int maxCopyCap = Math.Clamp(state.Rules?.MaxCopiesPerCard ?? 3, 1, 3);
        void RecordPublicEntity(int entityId, CardDef def)
        {
            if (def == null || def.IsToken || !_observedFoeEntityIds.Add(entityId)) return;
            _observedFoeCardCounts[def.CardId] = Math.Min(maxCopyCap, _observedFoeCardCounts.GetValueOrDefault(def.CardId) + 1);
        }
        while (_processedPlayedSnapCount < foeState.PlayedSnapshotsThisMatch.Count)
        {
            var snap = foeState.PlayedSnapshotsThisMatch[_processedPlayedSnapCount++];
            if (snap != null)
            {
                var snapBaseDef = snap.BaseCardId > 0 && (snap.Def == null || snap.Def.CardId != snap.BaseCardId)
                    ? state.CardDefOf(snap.BaseCardId) ?? snap.Def
                    : snap.Def;
                RecordPublicEntity(snap.EntityId, snapBaseDef);
            }
        }
        void ScanPublicZone(List<RuntimeEntity> zone, bool requireRevealed = false, bool skipCrestAndFaith = false)
        {
            for (int i = 0; i < zone.Count; i++)
            {
                var zEnt = zone[i];
                if (zEnt == null || (requireRevealed && !zEnt.IsRevealed)) continue;
                // 纹章 / 信仰不是构筑卡，不能记进「对手已消耗的构筑副本数」。
                // 纹章与主人卡同卡号，扫进来会把同一张卡记两遍（本体 + 它生成的纹章），
                // 很快把 3 张同名上限记满，导致信念后验判定「已无剩余」。
                if (skipCrestAndFaith && (zEnt.IsFaith || zEnt.Def?.Kind is CardKind.Crest or CardKind.Faith)) continue;
                RecordPublicEntity(zEnt.EntityId, zEnt.OriginalDef ?? zEnt.Def);
            }
        }
        ScanPublicZone(foeState.Board);
        ScanPublicZone(foeState.Cemetery);
        ScanPublicZone(foeState.Banished);
        ScanPublicZone(foeState.ExArea, requireRevealed: true);
        ScanPublicZone(foeState.CrestArea, skipCrestAndFaith: true);

        // 2. 按严格时间序扫描增量公开事件：
        //    - 先后精准注册 OnDeckToHand / OnAddToHand / OnReturnToHand 新槽位，确保同回合抽牌后再施放法术或跨 PendingChoice 挂起的增幅零漏记；
        //    - 仅从已公开卡面 AST 提取确定性衍生置入手牌卡号（如妖精/人偶/创造物），严禁偷读未公开暗牌快照（遵守 FogOfWarSanitizer）！
        static void ApplyBoostToSlots(
            Dictionary<(int EntityId, int EntrySerial), SlotRecord> slots,
            int boost,
            (int EntityId, int EntrySerial)? excludeKey = null)
        {
            if (boost <= 0) return;
            foreach (var kv in slots)
            {
                if (excludeKey.HasValue && kv.Key == excludeKey.Value) continue;
                kv.Value.Spellboosts += boost;
            }
        }

        for (; _processedEventIdx < state.EventLog.Count; _processedEventIdx++)
        {
            var ev = state.EventLog[_processedEventIdx];
            if (ev == null) continue;
            ProjectBeliefEvent(state, ev, foeTurn);

            if (ev.Kind is CoreEvent.TurnStart or CoreEvent.TurnEnd)
            {
                if (_pendingPostDrawBoost > 0)
                {
                    ApplyBoostToSlots(_slots, _pendingPostDrawBoost);
                    _pendingPostDrawBoost = 0;
                }
                _pendingPublicHandSpawns.Clear();
                _deckDrawnKeys.Clear();
            }
            else if (ev.Kind == CoreEvent.OnAddToDeck && ev.PlayerId == _foe && ev.Subject is { } toDeckRef)
            {
                _rosterHistorySupported = false;
                foreach (var retDeckKey in _slots.Keys.Where(k => k.EntityId == toDeckRef.EntityId).ToArray())
                    _slots.Remove(retDeckKey);
            }
            else if (ev.Kind == CoreEvent.OnDeckToHand && ev.PlayerId == _foe && ev.Subject is { } drawRef)
            {
                var dKey = (drawRef.EntityId, drawRef.EntrySerial);
                _deckDrawnKeys.Add(dKey);
                if (!_slots.ContainsKey(dKey))
                {
                    _slots[dKey] = new SlotRecord
                    {
                        EntityId = drawRef.EntityId,
                        EntrySerial = drawRef.EntrySerial,
                        TurnEntered = Math.Max(1, foeTurn),
                        KeptInMulligan = false,
                        Origin = HandSlotOrigin.NaturalDraw,
                        KnownCardId = null,
                    };
                }
            }
            else if (ev.Kind == CoreEvent.OnAddToHand && ev.PlayerId == _foe && ev.Subject is { } addRef)
            {
                var aKey = (addRef.EntityId, addRef.EntrySerial);
                if (!_slots.ContainsKey(aKey))
                {
                    bool isDeckDraw = _deckDrawnKeys.Contains(aKey);
                    bool isBounce = !isDeckDraw && IsFollowedByReturnToHand(state.EventLog, _processedEventIdx, aKey);
                    if (!isDeckDraw && !isBounce) _rosterHistorySupported = false;
                    int? publicSpawnId = (!isDeckDraw && !isBounce && _pendingPublicHandSpawns.Count > 0)
                        ? _pendingPublicHandSpawns.Dequeue()
                        : null;
                    _slots[aKey] = new SlotRecord
                    {
                        EntityId = addRef.EntityId,
                        EntrySerial = addRef.EntrySerial,
                        TurnEntered = Math.Max(1, foeTurn),
                        KeptInMulligan = false,
                        Origin = isDeckDraw ? HandSlotOrigin.NaturalDraw : (isBounce ? HandSlotOrigin.BouncedKnown : HandSlotOrigin.GeneratedOrTutor),
                        KnownCardId = publicSpawnId,
                    };
                }
            }
            else if (ev.Kind == CoreEvent.OnReturnToHand && ev.PlayerId == _foe && ev.Subject is { } retRef)
            {
                // BattleState.MoveEntity 仅在 leftBoard && e.Zone == ZoneRef.Hand 时发出 OnReturnToHand（此时 Snapshot.Zone 已是 Hand），
                // FogOfWarSanitizer 对该事件不脱敏，其原本在场的真实卡号属于 100% 合法公开记忆，且回手时印刷状态重置。
                int? retCid = retRef.Snapshot is { CardId: > 0 } rs
                    ? rs.CardId
                    : (retRef.Snapshot is { BaseCardId: > 0 } rbs ? rbs.BaseCardId : null);
                var rKey = (retRef.EntityId, retRef.EntrySerial);
                if (!_slots.TryGetValue(rKey, out var rRec))
                {
                    rRec = new SlotRecord
                    {
                        EntityId = retRef.EntityId,
                        EntrySerial = retRef.EntrySerial,
                        TurnEntered = Math.Max(1, foeTurn),
                        KeptInMulligan = false,
                    };
                    _slots[rKey] = rRec;
                }
                rRec.Origin = HandSlotOrigin.BouncedKnown;
                rRec.Spellboosts = 0;
                rRec.FuseCount = 0;
                if (retCid.HasValue) rRec.KnownCardId = retCid.Value;
            }
            else if (ev.Kind is CoreEvent.OnPlay or CoreEvent.OnAttack or CoreEvent.OnEvolve or CoreEvent.OnSuperEvolve or CoreEvent.OnDestroy or CoreEvent.OnEngage
                && ev.Subject?.Snapshot is { } pubSnap && pubSnap.PlayerId == _foe)
            {
                if (_pendingPostDrawBoost > 0)
                {
                    ApplyBoostToSlots(_slots, _pendingPostDrawBoost);
                    _pendingPostDrawBoost = 0;
                }
                // 每次新公开事件前清空上一事件因满手爆牌未消费完的残留衍生卡队列，杜绝串槽污染后续抽牌/亡语加手
                _pendingPublicHandSpawns.Clear();
                if (ev.Kind == CoreEvent.OnPlay)
                {
                    var source = _slots.Values.FirstOrDefault(r => r.EntityId == pubSnap.EntityId);
                    int cardId = pubSnap.BaseCardId > 0 ? pubSnap.BaseCardId : pubSnap.CardId;
                    if (cardId > 0 &&
                        source?.Origin is (HandSlotOrigin.OpeningKept or HandSlotOrigin.MulliganDrawn or HandSlotOrigin.NaturalDraw) &&
                        _revealedOriginalEntities.Add(pubSnap.EntityId))
                        _originalReveals[cardId] = _originalReveals.GetValueOrDefault(cardId) + 1;
                    foreach (var playedSlot in _slots.Keys.Where(k => k.EntityId == pubSnap.EntityId).ToArray())
                        _slots.Remove(playedSlot);
                }

                CardDef pubDef = pubSnap.CardId > 0 ? state.CardDefOf(pubSnap.CardId) : null;
                if (pubDef == null && pubSnap.BaseCardId > 0)
                {
                    var ownerDef = state.CardDefOf(pubSnap.BaseCardId);
                    if (pubSnap.Kind == CardKind.Spell && ownerDef?.AccelerateDefs is { Count: > 0 })
                        pubDef = ownerDef.AccelerateDefs.FirstOrDefault(a => a != null && a.BaseCost == pubSnap.BaseCost) ?? ownerDef.AccelerateDef;
                    else if (pubSnap.Kind == CardKind.Amulet && ownerDef?.CrystallizeDef != null)
                        pubDef = ownerDef.CrystallizeDef;
                }
                if (pubDef != null)
                    EnqueueDeterministicPublicHandSpawns(pubDef, ev.Kind, _pendingPublicHandSpawns);

                int spellCastBoost = (ev.Kind == CoreEvent.OnPlay && pubSnap.Kind == CardKind.Spell) ? 1 : 0;
                var (printedImmediateBoost, printedPostDrawBoost) = pubDef != null
                    ? EstimatePublicPrintedHandSpellboost(pubDef, ev.Kind, state.EventLog, _processedEventIdx, pubSnap.EntityId, _foe)
                    : (0, 0);
                int immediateTotal = spellCastBoost + printedImmediateBoost;
                if (immediateTotal > 0)
                    ApplyBoostToSlots(_slots, immediateTotal, (pubSnap.EntityId, pubSnap.EntrySerial));
                _pendingPostDrawBoost += printedPostDrawBoost;
            }
            else if (ev.Kind == CoreEvent.OnFuse && ev.PlayerId == _foe && ev.Subject is { } fuseHost)
            {
                if (_pendingPostDrawBoost > 0)
                {
                    ApplyBoostToSlots(_slots, _pendingPostDrawBoost);
                    _pendingPostDrawBoost = 0;
                }
                foreach (var kv in _slots.Where(x => x.Key.EntityId == fuseHost.EntityId))
                    kv.Value.FuseCount += Math.Max(1, ev.Amount);
            }
        }

        // 仅在 VM 未处于能力中途挂起等待选择（!midAbilityPending）时结算抽牌后群体增幅，杜绝能力中途弹窗导致提前加到旧手牌且漏加后续抽牌！
        if (_pendingPostDrawBoost > 0 && !midAbilityPending)
        {
            ApplyBoostToSlots(_slots, _pendingPostDrawBoost);
            _pendingPostDrawBoost = 0;
        }

        // TurnRunner.StartTurn 仅修改当前行动方的 pp 与 OwnTurnsStarted，TurnEnd 不写入 BattleState.EventLog；
        // 因此在己方回合观测时，foeState.pp 精确等于敌方上一回合结束时的真实未花完能量点！
        if (state.ActivePlayer == _viewer && foeState.OwnTurnsStarted > _recordedFoeTurns)
        {
            _recordedFoeTurns = foeState.OwnTurnsStarted;
            int remPp = Math.Max(0, state.ReadCounter(_foe, state.Schema.Counter("pp")));
            _unspentPpHistory.Add(remPp);
        }

        // 3. 对齐对手当前手牌槽位（严禁接触 !e.IsRevealed 的 e.Def！）
        var activeKeys = new HashSet<(int, int)>(foeState.Hand.Count);
        foreach (var e in foeState.Hand)
        {
            var key = (e.EntityId, e.EntrySerial);
            activeKeys.Add(key);
            if (!_slots.TryGetValue(key, out var rec))
            {
                rec = new SlotRecord
                {
                    EntityId = e.EntityId,
                    EntrySerial = e.EntrySerial,
                    TurnEntered = Math.Max(1, foeTurn),
                    KeptInMulligan = false,
                    Origin = HandSlotOrigin.NaturalDraw,
                    KnownCardId = e.IsRevealed ? e.Def?.CardId : null,
                };
                _slots[key] = rec;
            }
            else if (e.IsRevealed && rec.KnownCardId == null)
            {
                rec.KnownCardId = e.Def?.CardId;
            }
        }

        foreach (var dead in _slots.Keys.Where(k => !activeKeys.Contains(k)).ToArray())
            _slots.Remove(dead);
    }

    private void ProjectBeliefEvent(BattleState state, VmEvent ev, int turn)
    {
        if (!_mulliganRecorded || ev.PlayerId != _foe && ev.Subject?.Snapshot?.PlayerId != _foe) return;
        var subject = ev.Subject;
        string slot = subject is { } s ? OpponentRosterBelief.SlotKey(s.EntityId, s.EntrySerial) : null;
        var kind = ev.Kind;
        if (subject?.Snapshot is { } publicFace && kind is (CoreEvent.OnPlay or CoreEvent.OnEnterField or CoreEvent.OnSummon
            or CoreEvent.OnDestroy or CoreEvent.OnBanish or CoreEvent.OnInvoke or CoreEvent.OnCardRevealed or CoreEvent.OnReturnToHand))
        {
            int card = publicFace.BaseCardId > 0 ? publicFace.BaseCardId : publicFace.CardId;
            if (card > 0) _publicEntityCards[publicFace.EntityId] = card;
        }
        if (subject is { } source && kind is (CoreEvent.OnPlay or CoreEvent.OnDiscard or CoreEvent.OnFusedMaterial or CoreEvent.OnCardRevealed))
            slot = _beliefHandKeys.FirstOrDefault(k => k.StartsWith(source.EntityId + ":", StringComparison.Ordinal)) ?? slot;
        void Add(OmegaObservationKind observed, int? card = null, IEnumerable<int> cards = null, string detail = null)
            => BeliefHistory.Add(_foe, turn, observed, slot, card, cards, detail: detail);
        if (kind == CoreEvent.OnDeckToHand && slot != null && _beliefHandKeys.Add(slot))
            Add(OmegaObservationKind.Draw);
        else if (kind == CoreEvent.OnAddToHand && slot != null && _beliefHandKeys.Add(slot))
        {
            bool bounced = IsFollowedByReturnToHand(state.EventLog, _processedEventIdx,
                (subject.Value.EntityId, subject.Value.EntrySerial));
            int? card = null;
            if (!bounced && _publicEntityCards.TryGetValue(subject.Value.EntityId, out int remembered))
            {
                bounced = true;
                card = remembered;
            }
            if (bounced)
            {
                var returned = state.EventLog.Skip(_processedEventIdx + 1).FirstOrDefault(e =>
                    e.Kind == CoreEvent.OnReturnToHand && e.Subject?.EntityId == subject.Value.EntityId)?.Subject?.Snapshot;
                card = returned?.BaseCardId > 0 ? returned.BaseCardId : returned?.CardId ?? card;
            }
            else if (_pendingPublicHandSpawns.Count > 0) card = _pendingPublicHandSpawns.Peek();
            Add(bounced ? OmegaObservationKind.Return : OmegaObservationKind.Generated, card);
        }
        else if (kind is CoreEvent.OnPlay or CoreEvent.OnDiscard or CoreEvent.OnFusedMaterial && slot != null)
        {
            // Fused materials can remain private. Their faces never enter this DTO.
            int? card = kind == CoreEvent.OnFusedMaterial ? null :
                subject?.Snapshot is { BaseCardId: > 0 } b ? b.BaseCardId : subject?.Snapshot?.CardId;
            if (_beliefHandKeys.Remove(slot)) Add(OmegaObservationKind.LeaveHand, card);
        }
        else if (kind == CoreEvent.OnCardRevealed && slot != null && _beliefHandKeys.Contains(slot))
            Add(OmegaObservationKind.Reveal, subject?.Snapshot?.CardId);
        else if (kind == CoreEvent.OnCardBurned && slot != null)
        {
            Add(OmegaObservationKind.Draw);
            Add(OmegaObservationKind.LeaveHand, subject?.Snapshot?.CardId);
        }
        else if (kind == CoreEvent.OnAddToDeck && slot != null)
        {
            var previous = _slots.Values.FirstOrDefault(s => s.EntityId == subject.Value.EntityId);
            string previousKey = _beliefHandKeys.FirstOrDefault(k => k.StartsWith(subject.Value.EntityId + ":", StringComparison.Ordinal));
            if (previousKey != null) _beliefHandKeys.Remove(previousKey);
            // The engine resets EntrySerial when changing zones. Refer to the public source slot.
            if (previousKey != null)
                BeliefHistory.Add(_foe, turn, OmegaObservationKind.InsertDeck, previousKey, previous?.KnownCardId);
            else if (_publicEntityCards.TryGetValue(subject.Value.EntityId, out int remembered))
                Add(OmegaObservationKind.InsertDeck, remembered);
            else
                Add(OmegaObservationKind.Unsupported, detail: "deck-insertion-with-unknown-public-source");
        }
        else if (kind == CoreEvent.OnDeckReplaced)
        {
            var cards = state.DeckDefs.Expand(ev.CounterName);
            if (cards == null || cards.Count != ev.Amount)
                Add(OmegaObservationKind.Unsupported, detail: "unresolved-public-replacement-deck");
            else Add(OmegaObservationKind.ReplaceDeck, cards: cards);
        }
        else if (kind == CoreEvent.OnDeckShuffled)
            Add(OmegaObservationKind.ShuffleDeck);
    }

    public PublicSlotView[] SnapshotHandViews(BattleState state, bool midAbilityPending = false)
    {
        Sync(state, midAbilityPending);
        var hand = state.Players[_foe].Hand;
        int foeTurn = Math.Max(1, state.PlayerTurnNumber(_foe));
        var views = new PublicSlotView[hand.Count];
        for (int i = 0; i < hand.Count; i++)
        {
            var e = hand[i];
            var key = (e.EntityId, e.EntrySerial);
            var rec = _slots.GetValueOrDefault(key);
            int entered = rec?.TurnEntered ?? foeTurn;
            views[i] = new PublicSlotView(
                SlotIndex: i,
                EntityId: e.EntityId,
                EntrySerial: e.EntrySerial,
                TurnEntered: entered,
                TurnsHeld: Math.Max(0, foeTurn - entered),
                KeptInMulligan: rec?.KeptInMulligan ?? false,
                Origin: rec?.Origin ?? HandSlotOrigin.Unknown,
                SpellboostCountReceived: rec?.Spellboosts ?? 0,
                FuseCountOnSlot: rec?.FuseCount ?? 0,
                KnownCardId: e.IsRevealed ? e.Def?.CardId : rec?.KnownCardId,
                IsCurrentlyRevealed: e.IsRevealed);
        }
        return views;
    }

    private static void EnqueueDeterministicPublicHandSpawns(CardDef def, CoreEvent triggerKind, Queue<int> outQueue)
    {
        if (def?.Abilities == null) return;
        foreach (var ab in def.Abilities)
        {
            var abEv = ab?.Trigger?.Event ?? CoreEvent.OnPlay;
            if (abEv != triggerKind || ab.Body == null) continue;
            if (ab.Condition != null && ab.Condition is not ConstBoolExpr { Value: true }) continue;
            // 若该能力含随机/模式分支或先决条件，保守跳过避免错位锚定
            if (ab.Body.Any(n => n is BranchModeNode or ConditionalNode)) continue;
            foreach (var sp in ab.Body.OfType<SpawnCardNode>())
            {
                if ((sp.If != null && sp.If is not ConstBoolExpr { Value: true })
                    || sp.SourceKind != CardSourceKind.CardId
                    || sp.CardId <= 0
                    || sp.ToZone != ZoneRef.Hand
                    || sp.ToOwner != ZoneScope.Self
                    || sp.Count is not { Op: NumOp.Const, Value: > 0 and <= 9 } cnt)
                    continue;
                for (int k = 0; k < cnt.Value; k++)
                    outQueue.Enqueue(sp.CardId);
            }
        }
    }

    private static bool IsFollowedByReturnToHand(
        IReadOnlyList<VmEvent> log, int addIdx, (int EntityId, int EntrySerial) key)
    {
        for (int j = addIdx + 1; j < log.Count && j <= addIdx + 4; j++)
        {
            var next = log[j];
            if (next == null) continue;
            if (next.Kind == CoreEvent.OnReturnToHand && next.Subject is { } s
                && s.EntityId == key.EntityId && s.EntrySerial == key.EntrySerial)
                return true;
            if (next.Kind is CoreEvent.OnPlay or CoreEvent.OnAttack or CoreEvent.TurnStart or CoreEvent.TurnEnd)
                break;
        }
        return false;
    }

    private static (int ImmediateBoost, int PostDrawBoost) EstimatePublicPrintedHandSpellboost(
        CardDef def,
        CoreEvent triggerKind,
        IReadOnlyList<VmEvent> eventLog,
        int triggerEventIdx,
        int sourceEntityId,
        int foePlayerId)
    {
        if (def?.Abilities == null) return (0, 0);
        int immediate = 0, postDraw = 0;

        static bool HasNonSpellboostPublicSignature(
            IReadOnlyList<VmEvent> log, int fromIdx, int srcEntId, int foePid)
        {
            for (int k = fromIdx + 1; k < log.Count; k++)
            {
                var e = log[k];
                if (e == null) continue;
                if (e.Kind is CoreEvent.OnPlay or CoreEvent.OnAttack or CoreEvent.OnEvolve
                    or CoreEvent.OnSuperEvolve or CoreEvent.OnEngage or CoreEvent.TurnStart or CoreEvent.TurnEnd)
                    break;
                if (e.Kind == CoreEvent.OnCounterChange && e.PlayerId == foePid
                    && string.Equals(e.CounterName, "earth_sigil", StringComparison.OrdinalIgnoreCase) && e.Amount < 0)
                    return true;
                if (e.Kind is CoreEvent.OnBuff or CoreEvent.OnKeywordModified && e.Subject?.EntityId == srcEntId)
                    return true;
            }
            return false;
        }

        void WalkNodes(IReadOnlyList<EffectNode> nodes, ref bool sawHandAdd, ref int immAcc, ref int postAcc, int depth)
        {
            if (nodes == null || depth > 6) return;
            foreach (var node in nodes)
            {
                if (node == null) continue;
                switch (node)
                {
                    case MoveZoneNode mv when mv.ToZone == ZoneRef.Hand && mv.Target?.Owner == ZoneScope.Self:
                    case SpawnCardNode sp when sp.ToZone == ZoneRef.Hand && sp.ToOwner == ZoneScope.Self:
                        sawHandAdd = true;
                        break;
                    case ModifyCounterNode mc
                        when string.Equals(mc.Counter.Name, "spellboost", StringComparison.OrdinalIgnoreCase)
                             && mc.Op == CounterOp.Add
                             && mc.Target is { Zone: ZoneRef.Hand, Mode: SelectMode.All }
                             && mc.Delta is { Op: NumOp.Const, Value: > 0 } c:
                    {
                        if (sawHandAdd) postAcc += c.Value;
                        else immAcc += c.Value;
                        break;
                    }
                    case MacroNode mac when mac.Macro.Name != null:
                    {
                        if (mac.Macro.Name.Contains("draw", StringComparison.OrdinalIgnoreCase))
                            sawHandAdd = true;
                        if (mac.Macro.Name.Contains("spellboost", StringComparison.OrdinalIgnoreCase))
                        {
                            int amt = mac.Args is { Count: > 0 } && mac.Args[0] is { Op: NumOp.Const, Value: > 0 } a ? a.Value : 1;
                            if (sawHandAdd) postAcc += amt;
                            else immAcc += amt;
                        }
                        break;
                    }
                    case ConditionalNode cond:
                    {
                        // 仅当条件无参或两分支均增幅时保守提取公共下界；对单分支纯增幅（无隐藏手牌条件）如公开场面/墓地条件，按最小确定性增量计入
                        bool sThen = sawHandAdd, sElse = sawHandAdd;
                        int iThen = 0, pThen = 0, iElse = 0, pElse = 0;
                        WalkNodes(cond.Then, ref sThen, ref iThen, ref pThen, depth + 1);
                        WalkNodes(cond.Else, ref sElse, ref iElse, ref pElse, depth + 1);
                        sawHandAdd = sThen || sElse;
                        immAcc += Math.Min(iThen, iElse);
                        postAcc += Math.Min(pThen, pElse);
                        break;
                    }
                    case BranchModeNode bm when bm.Options is { Count: > 0 }:
                    {
                        if (bm.Kind == ModeDispatchKind.Sequence)
                        {
                            int take = bm.PickCount is { Op: NumOp.Const, Value: > 0 } pc ? Math.Min(pc.Value, bm.Options.Count) : bm.Options.Count;
                            for (int o = 0; o < take; o++)
                                WalkNodes(bm.Options[o], ref sawHandAdd, ref immAcc, ref postAcc, depth + 1);
                        }
                        else if (bm.Kind == ModeDispatchKind.Choose)
                        {
                            // 对模式抉择卡（如 #10031110 闪光魔法剑士：模式1 全体增幅+2；模式2 土之秘术加身材守护）：
                            // 仅依据公开事件日志判别对手是否执行了非增幅公开分支，零接触任何隐藏信息！
                            int sbOptCount = 0, bestImm = 0, bestPost = 0;
                            bool anyDraws = false;
                            foreach (var opt in bm.Options)
                            {
                                bool subSaw = sawHandAdd;
                                int subImm = 0, subPost = 0;
                                WalkNodes(opt, ref subSaw, ref subImm, ref subPost, depth + 1);
                                if (subImm + subPost > 0)
                                {
                                    sbOptCount++;
                                    bestImm = Math.Max(bestImm, subImm);
                                    bestPost = Math.Max(bestPost, subPost);
                                    anyDraws |= subSaw;
                                }
                            }
                            if (sbOptCount == bm.Options.Count
                                || (sbOptCount == 1 && !HasNonSpellboostPublicSignature(eventLog, triggerEventIdx, sourceEntityId, foePlayerId)))
                            {
                                immAcc += bestImm;
                                postAcc += bestPost;
                                sawHandAdd |= anyDraws;
                            }
                        }
                        break;
                    }
                    case LoopNode lp when lp.Count is { Op: NumOp.Const, Value: > 0 and <= 10 } lc:
                    {
                        for (int r = 0; r < lc.Value; r++)
                            WalkNodes(lp.Body, ref sawHandAdd, ref immAcc, ref postAcc, depth + 1);
                        break;
                    }
                }
            }
        }

        foreach (var ab in def.Abilities)
        {
            var abEv = ab.Trigger?.Event ?? CoreEvent.OnPlay;
            if (abEv != triggerKind || ab.Body == null) continue;
            bool sawHandAdd = false;
            WalkNodes(ab.Body, ref sawHandAdd, ref immediate, ref postDraw, 0);
        }
        return (immediate, postDraw);
    }
}
