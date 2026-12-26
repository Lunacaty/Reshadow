using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;

namespace ShadowverseFan.KernelV3.Vm;

// ============================================================================
// 内存世界 —— IVmWorld 的最小实现，用于 VM 自测
//
// 它不是真正的战斗引擎，只提供 VM 需要的存储与事件出口。
// 真正的 BattleState 会实现同一个接口，VM 代码不需要改一行。
// ============================================================================

public sealed class MemoryWorld : IVmWorld
{
    private readonly List<RuntimeEntity> _entities = new();
    private readonly Dictionary<(int playerId, int counterId), int> _counters = new();
    private int _nextEntityId = 1;
    private long _nextBoardEntryOrder = 1;
    private readonly Dictionary<int, CardDef> _cardPool = new();
    private readonly bool[] _wasInResonance = { true, true };
    private readonly int[] _deckBatchDepth = new int[2];

    private void SyncResonanceBaseline(int playerId)
    {
        if (playerId is < 0 or > 1) return;
        _wasInResonance[playerId] = EnumerateZone(ZoneRef.Deck, playerId).Count() % 2 == 0;
    }

    private void BeginDeckBatch(int playerId)
    {
        if (playerId is < 0 or > 1) return;
        _deckBatchDepth[playerId]++;
    }

    private void EndDeckBatch(int playerId)
    {
        if (playerId is < 0 or > 1) return;
        if (_deckBatchDepth[playerId] > 0) _deckBatchDepth[playerId]--;
        if (_deckBatchDepth[playerId] != 0) return;

        bool nowInRes = EnumerateZone(ZoneRef.Deck, playerId).Count() % 2 == 0;
        bool wasInRes = _wasInResonance[playerId];
        _wasInResonance[playerId] = nowInRes;
        if (!wasInRes && nowInRes)
        {
            var key = Schema.Counter("resonance_count");
            int next = ReadCounter(playerId, key) + 1;
            WriteCounter(playerId, key, next);
            var leader = EnumerateZone(ZoneRef.Leader, playerId).FirstOrDefault();
            EmitEvent(new VmEvent
            {
                Kind = CoreEvent.OnResonance,
                Subject = leader != null ? EntityRef.From(leader) : null,
                PlayerId = playerId,
                Amount = next,
            });
        }
    }

    public List<VmEvent> EventLog { get; } = new();
    /// <summary>符号表：计数器上下限等元数据来自这里。</summary>
    public GameSchema Schema { get; } = GameSchema.CreateDefault();

    public Random Rng { get; }

    public MemoryWorld(int seed = 12345) => Rng = new Random(seed);

    public void RegisterCard(CardDef def) => _cardPool[def.CardId] = def;

    public IReadOnlyList<RuntimeEntity> AllEntities => _entities;

    /// <summary>直接造一个实体放进指定区域（测试用）。</summary>
    public RuntimeEntity Create(int cardId, ZoneRef zone, int playerId,
        int atk = 0, int life = 0, int cost = 0)
    {
        _cardPool.TryGetValue(cardId, out var def);
        var e = new RuntimeEntity
        {
            EntityId = _nextEntityId++,
            BoardEntryOrder = zone == ZoneRef.Board ? _nextBoardEntryOrder++ : 0,
            EntrySerial = 1,
            Def = def,
            PlayerId = playerId,
            Zone = zone,
            Attack = atk,
            Life = life,
            MaxLife = life,
            Cost = cost,
        };
        if (def?.Traits != null) e.Traits.UnionWith(def.Traits);
        _entities.Add(e);
        if (zone == ZoneRef.Deck && playerId is >= 0 and <= 1 && _deckBatchDepth[playerId] == 0)
            SyncResonanceBaseline(playerId);
        return e;
    }

    public RuntimeEntity GetLive(int entityId, int entrySerial)
    {
        var e = _entities.FirstOrDefault(x => x.EntityId == entityId);
        if (e == null) return null;
        if (e.EntrySerial != entrySerial) return null;   // 回手再打出 → 不是同一个
        return e;
    }

    /// <summary>测试用历史池：把墓地当作被破坏记录。</summary>
    public IEnumerable<EntitySnapshot> EnumerateHistory(HistoryScope scope, int playerId)
    {
        if (scope == HistoryScope.None) return Array.Empty<EntitySnapshot>();
        return _entities.Where(e => e.Zone == ZoneRef.Cemetery
                                    && (playerId < 0 || e.PlayerId == playerId))
                        .Select(e => e.TakeSnapshot())
                        .ToList();
    }

    public IEnumerable<RuntimeEntity> EnumerateZone(ZoneRef zone, int playerId)
        => _entities.Where(e => e.Zone == zone && (playerId < 0 || e.PlayerId == playerId));

    public IEnumerable<RuntimeEntity> FindByCardId(ZoneRef zone, int playerId, int cardId)
        => EnumerateZone(zone, playerId).Where(e =>
            (e.Def?.CardId ?? 0) == cardId || (e.Def?.ArtCardId ?? 0) == cardId);

    public int ReadCounter(int playerId, SymbolId<CounterTag> counter)
        => _counters.TryGetValue((playerId, counter.Id), out var v) ? v : 0;

    /// <summary>测试用：计数器写入回调（验证执行顺序）。</summary>
    public Action<string, int> OnCounterWrite;

    public int ReadEntityCounter(RuntimeEntity e, SymbolId<CounterTag> counter)
        => e != null && e.Counters.TryGetValue(counter, out var v) ? v : 0;

    public void WriteEntityCounter(RuntimeEntity e, SymbolId<CounterTag> counter, int value)
    {
        if (e == null) return;
        e.Counters[counter] = value;
        OnCounterWrite?.Invoke(counter.Name, value);
    }

    public bool HasEffectiveKeyword(RuntimeEntity e, SymbolId<KeywordTag> kw)
        => e != null && kw.IsValid && e.Keywords.Contains(kw);

    public void WriteCounter(int playerId, SymbolId<CounterTag> counter, int value)
    {
        if (counter.Name == "max_pp" && value < ReadCounter(playerId, counter)
            && EnumerateZone(ZoneRef.Leader, playerId).FirstOrDefault() is { } lead
            && HasEffectiveKeyword(lead, Schema.Keyword("cannot_reduce_pp"))) return;
        int clamped = Schema.ClampCounter(counter, value);
        _counters[(playerId, counter.Id)] = clamped;
        OnCounterWrite?.Invoke(counter.Name, clamped);
    }

    public bool CheckDeckRule(int playerId, DeckRule rule)
    {
        var deck = EnumerateZone(ZoneRef.Deck, playerId).ToList();
        return rule switch
        {
            DeckRule.NoDuplicates => deck.Select(e => e.Def?.CardId ?? 0).Distinct().Count() == deck.Count,
            DeckRule.EvenCostOnly => deck.All(e => e.Cost % 2 == 0),
            DeckRule.OddCostOnly => deck.All(e => e.Cost % 2 == 1),
            _ => true,
        };
    }

    public int AllocateEntityId() => _nextEntityId++;

    public void MoveEntity(RuntimeEntity e, ZoneRef toZone, int toPlayerId)
    {
        if (e.Zone == toZone && e.PlayerId == toPlayerId) return;
        bool intoDeck = toZone == ZoneRef.Deck;
        var fromZone = e.Zone;
        int fromPlayerId = e.PlayerId;
        bool fromDeck = fromZone == ZoneRef.Deck;
        bool trackFrom = fromDeck;
        bool trackTo = intoDeck && (!fromDeck || toPlayerId != fromPlayerId);
        if (trackFrom) BeginDeckBatch(fromPlayerId);
        if (trackTo) BeginDeckBatch(toPlayerId);
        try
        {
            e.Zone = toZone;
            e.PlayerId = toPlayerId;
            e.EntrySerial++;      // ★ 每次换区流水号 +1
            if (toZone == ZoneRef.Board) e.BoardEntryOrder = _nextBoardEntryOrder++;

            if ((fromZone == ZoneRef.Board && toZone == ZoneRef.Hand)
                || (intoDeck && Schema.Rules.ResetCardsReturnedToDeck))
            {
                e.ResetToPrintedValues();
                if (e.Def?.Traits != null) e.Traits.UnionWith(e.Def.Traits);
            }

            if (toZone == ZoneRef.Hand)
            {
                if (fromZone == ZoneRef.Deck) RecordDeckToHand(toPlayerId);
                NotifyHandAddition(e);
                if (fromZone == ZoneRef.Board)
                    EmitEvent(new VmEvent { Kind = CoreEvent.OnReturnToHand, Subject = EntityRef.From(e), PlayerId = toPlayerId });
            }
            if (intoDeck)
            {
                ShuffleDeckSlots(toPlayerId);
                if (fromZone != ZoneRef.Deck)
                    EmitEvent(new VmEvent { Kind = CoreEvent.OnAddToDeck, Subject = EntityRef.From(e), PlayerId = toPlayerId, Amount = 1 });
            }
        }
        finally
        {
            if (trackTo) EndDeckBatch(toPlayerId);
            if (trackFrom) EndDeckBatch(fromPlayerId);
        }
    }

    private void NotifyHandAddition(RuntimeEntity e)
    {
        if (e.Zone == ZoneRef.Hand)
            EmitEvent(new VmEvent { Kind = CoreEvent.OnAddToHand, Subject = EntityRef.From(e),
                PlayerId = e.PlayerId, Amount = EnumerateZone(ZoneRef.Hand, e.PlayerId).Count() });
    }

    private void RecordDeckToHand(int playerId)
    {
        var deckToHand = Schema.Counter("deck_cards_added_to_hand_this_turn");
        WriteCounter(playerId, deckToHand, ReadCounter(playerId, deckToHand) + 1);
        var deckToHandMatch = Schema.Counter("deck_cards_added_to_hand_this_match");
        WriteCounter(playerId, deckToHandMatch, ReadCounter(playerId, deckToHandMatch) + 1);
    }

    private void ShuffleDeckSlots(int playerId)
    {
        var slots = new List<int>();
        for (int i = 0; i < _entities.Count; i++)
            if (_entities[i].PlayerId == playerId && _entities[i].Zone == ZoneRef.Deck) slots.Add(i);
        if (slots.Count < 2) return;

        var picked = slots.Select(i => _entities[i]).ToList();
        for (int i = picked.Count - 1; i > 0; i--)
        {
            int j = Rng.Next(i + 1);
            (picked[i], picked[j]) = (picked[j], picked[i]);
        }
        for (int k = 0; k < slots.Count; k++) _entities[slots[k]] = picked[k];
    }

    /// <summary>
    /// 抽牌（牌库顶 → 手牌）。与 BattleState.DrawCards 语义对齐：
    ///   · 每张成功抽到的牌发一条 OnDraw
    ///   · 牌库空仍要抽时发一条 OnDeckOut 并立即停止
    ///   · 手牌已满时那张按爆牌规则进墓地 + shadow+1，且不发 OnDiscard
    /// 自测世界没有胜负状态，抽空判负只有 BattleState 会记录。
    /// </summary>
    public void DrawCards(int playerId, int count)
    {
        BeginDeckBatch(playerId);
        try
        {
            for (int i = 0; i < count; i++)
            {
                var card = EnumerateZone(ZoneRef.Deck, playerId).FirstOrDefault();
                if (card == null)
                {
                    EmitEvent(new VmEvent { Kind = CoreEvent.OnDeckOut });
                    return;
                }

                bool handFull = EnumerateZone(ZoneRef.Hand, playerId).Count() >= Schema.Rules.MaxHandSize;
                if (handFull)
                {
                    MoveEntity(card, ZoneRef.Cemetery, playerId);
                    RecordDeckToHand(playerId);
                    var shadowKey = Schema.Counter("shadow");
                    WriteCounter(playerId, shadowKey, ReadCounter(playerId, shadowKey) + 1);
                    // 爆掉的那张没进手牌 —— 它不是「抽到的牌」，不发 OnDraw。
                    continue;
                }
                MoveEntity(card, ZoneRef.Hand, playerId);
                EmitEvent(new VmEvent { Kind = CoreEvent.OnDraw, Subject = EntityRef.From(card) });
            }
        }
        finally
        {
            EndDeckBatch(playerId);
        }
    }

    public void RemoveEntity(RuntimeEntity e) => _entities.Remove(e);

    /// <summary>统一伤害管线：屏障先吸收，再扣血。</summary>
    /// <param name="source">伤害来源。内存世界只实现屏障/扣血，不分战斗/能力来源。</param>
    public void ApplyDamage(RuntimeEntity target, int amount, int sourcePlayerId,
                            DamageSourceMask source = DamageSourceMask.Ability,
                            RuntimeEntity sourceEntity = null)
    {
        if (target == null || amount < 0 || (amount == 0 && !Schema.Rules.ResolveZeroDamageEvents)) return;
        var barrier = Schema.Keyword("barrier");
        if (amount > 0 && target.Keywords.Contains(barrier))
        {
            target.Keywords.Remove(barrier);
            amount = 0;
        }
        if (amount > 0) target.Life -= amount;
        EmitEvent(new VmEvent { Kind = CoreEvent.OnDamaged, Subject = EntityRef.From(target), Amount = amount });
    }

    /// <summary>
    /// 破坏：进墓场，并补上 MoveEntity 不会做的三件事：
    /// · 发 OnDestroy（谢幕曲）
    /// · 墓场 +1（Necromancy 与 Reanimate 都靠它）
    /// · 记入本局被破坏池（这就是为什么本场景要存在）
    /// 只有真正的「被破坏」才调它；弃牌 / 流放 / 回手一律用 MoveEntity。
    /// </summary>
    public void DestroyEntity(RuntimeEntity e)
    {
        if (e == null || e.Zone != ZoneRef.Board) return;
        if (e.Life > 0) e.LifeBeforeDestruction = e.Life;
        MoveEntity(e, ZoneRef.Cemetery, e.PlayerId);
        EmitEvent(new VmEvent { Kind = CoreEvent.OnDestroy, Subject = EntityRef.From(e) });
    }

    /// <summary>事件转发出口（由 CardVm 注册）。null 时只记录不转发。</summary>
    public Action<VmEvent> TriggerSink { get; set; }

    public void EmitEvent(VmEvent ev)
    {
        if (ev == null) return;
        EventLog.Add(ev);
        TriggerSink?.Invoke(ev);
    }

    /// <summary>内存世界不区分召唤与放置，只需要满足接口。</summary>
    public void NotifySummoned(RuntimeEntity e) { }

    public RuntimeEntity SpawnCard(int cardId, ZoneRef toZone, int toPlayerId)
    {
        bool trackDeck = toZone == ZoneRef.Deck;
        if (trackDeck) BeginDeckBatch(toPlayerId);
        try
        {
            var e = Create(cardId, toZone, toPlayerId);
            if (_cardPool.TryGetValue(cardId, out var d))
            {
                e.Attack = d.BaseAttack;
                e.Life = d.BaseLife;
                e.MaxLife = d.BaseLife;
                e.Cost = d.BaseCost;
            }
            NotifyHandAddition(e);
            if (toZone == ZoneRef.Deck)
                EmitEvent(new VmEvent { Kind = CoreEvent.OnAddToDeck, Subject = EntityRef.From(e), PlayerId = toPlayerId, Amount = 1 });
            return e;
        }
        finally
        {
            if (trackDeck) EndDeckBatch(toPlayerId);
        }
    }

    public void ReplaceDeck(int playerId, string deckName, IReadOnlyList<int> cardIds)
    {
        BeginDeckBatch(playerId);
        try
        {
            // 旧牌库直接离场：不进 Banished、不进 Cemetery，否则计数器被污染
            for (int i = _entities.Count - 1; i >= 0; i--)
            {
                var e = _entities[i];
                if (e.PlayerId == playerId && e.Zone == ZoneRef.Deck) _entities.RemoveAt(i);
            }
            foreach (var id in cardIds ?? Array.Empty<int>()) SpawnCard(id, ZoneRef.Deck, playerId);
            // Match BattleState: only this player's newly installed named deck.
            if (!string.IsNullOrWhiteSpace(deckName)) ShuffleDeckSlots(playerId);
        }
        finally
        {
            EndDeckBatch(playerId);
        }
    }

    public RuntimeEntity SpawnCopy(EntityRef src, ZoneRef toZone, int toPlayerId,
                                   bool exact = true, bool addDepartedTrait = false)
    {
        var s = src.Snapshot;
        if (s == null) return null;
        bool trackDeck = toZone == ZoneRef.Deck;
        if (trackDeck) BeginDeckBatch(toPlayerId);
        try
        {
            var e = Create(s.CardId, toZone, toPlayerId, s.Attack, s.Life, s.Cost);
            NotifyHandAddition(e);
            if (toZone == ZoneRef.Deck)
                EmitEvent(new VmEvent { Kind = CoreEvent.OnAddToDeck, Subject = EntityRef.From(e), PlayerId = toPlayerId, Amount = 1 });
            return e;
        }
        finally
        {
            if (trackDeck) EndDeckBatch(toPlayerId);
        }
    }

    public int ExpireTemporaryModifiers(int endingPlayer)
    {
        int n = 0;
        foreach (var e in _entities) n += ExpireOn(e, endingPlayer);
        return n;
    }

    private int ExpireOn(RuntimeEntity e, int endingPlayer)
    {
        int n = 0;
        for (int i = e.TempModifiers.Count - 1; i >= 0; i--)
        {
            var m = e.TempModifiers[i];
            bool thisTurn = m.Duration == Ast.DurationKind.ThisTurn;
            bool oppTurn = m.Duration == Ast.DurationKind.UntilEndOfOpponentTurn && endingPlayer != e.PlayerId;
            if (!thisTurn && !oppTurn) continue;
            if (m.IsKeywordGrant)
            {
                e.Keywords.Remove(m.Keyword);
                e.KeywordValues.Remove(m.Keyword);
            }
            else if (m.IsStatSet)
            {
                e.RestoreTemporaryStatSet(m, Schema.Rules);
            }
            else if (!m.IsCounterMod)
            {
                e.Attack -= m.Attack;
                e.Life -= m.Life;
                // 与 BattleState.ExpireOn 对称：生命上限也要扣回。
                if (m.Life > 0) e.MaxLife = Math.Max(e.Life, e.MaxLife - m.Life);
            }
            e.TempModifiers.RemoveAt(i);
            n++;
        }
        return n;
    }
    public void TransformEntity(RuntimeEntity e, int intoCardId)
    {
        if (_cardPool.TryGetValue(intoCardId, out var d))
        {
            e.Def = d;
            e.Attack = d.BaseAttack;
            e.Life = d.BaseLife;
            e.MaxLife = d.BaseLife;
            e.Cost = d.BaseCost;
            e.Traits.Clear();
            if (d.Traits != null) e.Traits.UnionWith(d.Traits);
            e.LostAbilities.Clear();
            e.LifeBeforeDestruction = 0;
            e.HasAbilityBuff = false;
        }
    }

    public readonly List<(RuntimeEntity e, AbilityDef ab)> GrantedAbilities = new();

    IReadOnlyList<(RuntimeEntity e, AbilityDef ab)> IVmWorld.GrantedAbilities => GrantedAbilities;

    public void GrantAbility(RuntimeEntity e, AbilityDef ability)
        => GrantedAbilities.Add((e, ability.NewGrantedInstance()));

    /// <summary>带期限的授予。MemoryWorld 是测试替身，不做到期清理。</summary>
    public void GrantAbility(RuntimeEntity e, AbilityDef ability, DurationKind duration)
        => GrantAbility(e, ability, duration, -1);

    public void GrantAbility(RuntimeEntity e, AbilityDef ability, DurationKind duration, int casterPid)
        => GrantedAbilities.Add((e, ability.NewGrantedInstance()));

    public readonly List<(int playerId, SymbolId<CounterTag> ctr, AbilityDef ab)> GrantedCounterAbilities = new();

    public void GrantCounterAbility(int playerId, SymbolId<CounterTag> counter, AbilityDef ability)
        => GrantedCounterAbilities.Add((playerId, counter, ability?.NewGrantedInstance()));

    IReadOnlyList<(int playerId, SymbolId<CounterTag> ctr, Ast.AbilityDef ab)> IVmWorld.GrantedCounterAbilities
        => GrantedCounterAbilities;

    public int ProcessStateBasedActions()
    {
        int n = 0;
        var dead = _entities.Where(e => e.Zone == ZoneRef.Board && e.Life <= 0).ToList();
        foreach (var e in dead)
        {
            e.Zone = ZoneRef.Cemetery;
            e.EntrySerial++;   // 换区，旧引用失效
            EmitEvent(new VmEvent { Kind = CoreEvent.OnDestroy, Subject = EntityRef.From(e) });
            n++;
        }
        return n;
    }

    public IReadOnlyList<EffectNode> ExpandMacro(SymbolId<MacroTag> macro, IReadOnlyList<int> args, VmScope scope)
        => Array.Empty<EffectNode>();   // 宏由 Battle 层注册，自测里不展开
}
