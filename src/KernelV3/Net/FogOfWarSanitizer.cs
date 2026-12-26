using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.KernelV3.Net;

/// <summary>
/// 防作弊核心 2：战争迷雾状态裁剪器（防读牌 / 防透视）。
///
/// 权威端绝不把完整 BattleState 发给客户端，而是针对每个观察者
/// 生成一份脱敏快照：
///   · 牌库只发剩余张数，客户端内存里根本不存在牌序 —— 「算牌器」无从下手；
///   · 对手未公开的手牌 CardId 抹成 -1，抓包/内存读取都看不到；
///   · 对手正在做的选择（如发现三选一）候选列表抹空。
/// </summary>
public static class FogOfWarSanitizer
{
    public static NetStateSnapshot BuildForViewer(
        BattleState state, MatchRunner runner, int viewerPlayerId, int eventLogFromIdx)
    {
        var snap = new NetStateSnapshot
        {
            ViewerPlayerId = viewerPlayerId,
            ActivePlayer = state.ActivePlayer,
            FirstPlayer = state.FirstPlayer,
            TurnNumber = state.TurnNumber,
            Phase = runner.Phase.ToString(),
            Winner = runner.Winner(),
            EventStartIndex = eventLogFromIdx,
        };

        for (int pid = 0; pid < 2; pid++)
        {
            // 打包前先行检查解锁进化，确保 EpUnlocked 与最新回合数同步（178 号文档 2.3）
            state.CheckAndUnlockEvolution(pid);
            bool isSelf = pid == viewerPlayerId;
            var p = state.Players[pid];
            var dto = new NetPlayerDto
            {
                PlayerId = pid,
                ExtraTurnsStarted = p.ExtraTurnsStarted,
                // 只发张数，绝不暴露牌库内容。
                DeckCount = p.Deck.Count,
                CemeteryCount = p.Cemetery.Count,
                BanishedCount = p.Banished.Count,
                EpUnlocked = p.EpUnlocked,
                SepUnlocked = p.SepUnlocked,
                ManualEvolvedThisTurn = p.ManualEvolvedThisTurn,
                UsedEarlyExtraPp = p.UsedEarlyExtraPp,
                UsedLateExtraPp = p.UsedLateExtraPp,
                UsedExtraPpThisTurn = p.UsedExtraPpThisTurn,
                // 后手额外能量点独立槽位：客机镜像必须收到，否则界面显示与实际可用 PP 不符。
                BonusPp = p.BonusPp,
                Leader = ToDto(p.Leader, true),
            };

            foreach (var (name, _, _) in GameSchema.BuiltinCounterDefs)
                dto.Counters[name] = state.ReadCounter(pid, state.Schema.Counter(name));
            foreach (var pc in state.PoolCounterDefs ?? Array.Empty<Packs.PoolCounterDef>())
                if (!string.IsNullOrWhiteSpace(pc?.Name))
                    dto.Counters[pc.Name] = state.ReadCounter(pid, state.Schema.Counter(pc.Name));

            foreach (var e in p.Board) dto.Board.Add(ToDto(e, true));
            foreach (var e in p.CrestArea) dto.Crests.Add(ToDto(e, true));

            // 手牌：己方或已被效果公开才下发真实 CardId；未公开敌方手牌同时掩码 EntityId，防止洗回牌库重抽后按旧 EntityId 透视来源。
            for (int hIdx = 0; hIdx < p.Hand.Count; hIdx++)
            {
                var e = p.Hand[hIdx];
                bool visible = isSelf || e.IsRevealed;
                dto.Hand.Add(ToDto(e, visible, visible ? state.EffectiveCost(e) : null, hiddenEntityId: -100 - hIdx));
            }

            // 对局信息统计页签数据：同步使用与破坏历史（177 号文档 二.2）
            dto.PlayedCardIds = p.PlayedThisMatch.Where(d => d != null).Select(d => d.CardId).ToList();
            dto.DestroyedCardIds = p.DestroyedThisMatch.Where(d => d != null).Select(d => d.CardId).ToList();

            snap.Players[pid] = dto;
        }

        // 增量事件日志同样脱敏：对手抽牌/洗回牌库事件抹去具体卡号与暗抽实体 ID。
        for (int i = eventLogFromIdx; i < state.EventLog.Count; i++)
        {
            var ev = state.EventLog[i];
            bool subjRevealed = ev.Subject != null
                && state.GetLive(ev.Subject.Value.EntityId, ev.Subject.Value.EntrySerial)?.IsRevealed == true;
            // 对手抽牌、洗回牌库、魔力增幅或融合未公开手牌素材/基座时，脱敏抹去具体卡号与暗牌 EntityId，严防通过增量事件抓包透视暗牌身份或天启牌库混洗来源。
            bool hideSubj = ev.Kind is CoreEvent.OnDraw or CoreEvent.OnCardBurned or CoreEvent.OnDeckToHand or CoreEvent.OnAddToHand or CoreEvent.OnAddToDeck
                                or CoreEvent.OnFuse or CoreEvent.OnFusedMaterial or CoreEvent.OnSpellboost
                            && ev.PlayerId >= 0
                            && ev.PlayerId != viewerPlayerId
                            && !subjRevealed;
            snap.NewEvents.Add(new NetEventDto
            {
                Kind = ev.Kind.ToString(),
                PlayerId = ev.PlayerId,
                SubjectEntityId = hideSubj ? -1 : (ev.Subject?.EntityId ?? -1),
                SubjectCardId = hideSubj ? -1 : (ev.Subject?.Snapshot?.CardId ?? 0),
                SubjectPlayerId = ev.Subject?.Snapshot?.PlayerId ?? -1,
                SubjectZone = ev.Subject?.Snapshot?.Zone.ToString() ?? "",
                AbilityIndex = (!hideSubj && ev.ActivatedAbility != null && ev.Subject?.Snapshot?.Def?.Abilities != null)
                    ? GetAbilityIndex(ev.Subject.Value.Snapshot.Def.Abilities, ev.ActivatedAbility)
                    : -1,
                ObjectEntityId = ev.Object?.EntityId ?? -1,
                Amount = ev.Amount,
                SecondaryAmount = ev.SecondaryAmount,
                VisualAbilityDamage = ev.Kind == CoreEvent.OnDamaged ? ev.VisualAbilityDamage : null,
                CounterName = ev.CounterName ?? "",
                KnockedBackBySuperEvolve = ev.KnockedBackBySuperEvolve,
                IsManualEvolve = ev.IsManualEvolve,
            });
        }

        // 挂起选择：对手正在选（例如发现三选一或出牌前预选目标/形态）时，候选列表抹空，且严禁暴露未公开源实体身份与提示文本。
        var pending = runner.PendingChoice;
        if (pending != null && runner.IsWaitingForInput)
        {
            bool isMyChoice = pending.PlayerId == viewerPlayerId;
            int rawSrcEntityId = runner.PreAction?.Subject?.EntityId
                ?? runner.Vm?.Frames?.LastOrDefault()?.Scope?.Source?.EntityId ?? -1;
            int rawSrcCardId = runner.PreAction?.Subject?.Def?.CardId
                ?? runner.Vm?.Frames?.LastOrDefault()?.Scope?.Source?.Snapshot?.CardId ?? 0;

            bool hidePendingSource = false;
            if (!isMyChoice)
            {
                if (runner.PreAction != null)
                {
                    // PreAction 属于尚未扣费提交的本地预选会话（随时可无损取消），绝不可向对手广播手牌卡号或预选提示
                    hidePendingSource = true;
                }
                else if (runner.Vm?.Frames?.LastOrDefault()?.Scope?.Source is { } vmSrc)
                {
                    var liveSrc = state.GetLive(vmSrc.EntityId, vmSrc.EntrySerial);
                    var srcZone = liveSrc?.Zone ?? vmSrc.Snapshot?.Zone ?? ZoneRef.None;
                    bool srcRevealed = liveSrc?.IsRevealed == true || vmSrc.Snapshot?.Zone is ZoneRef.Board or ZoneRef.Leader or ZoneRef.CrestArea or ZoneRef.Cemetery or ZoneRef.Banished;
                    if (srcZone is ZoneRef.Hand or ZoneRef.Deck or ZoneRef.FuseMaterial or ZoneRef.ExArea && !srcRevealed)
                        hidePendingSource = true;
                }
            }

            snap.Pending = new NetPendingChoiceDto
            {
                ChoiceId = pending.ChoiceId,
                PlayerId = pending.PlayerId,
                SourceEntityId = hidePendingSource ? -1 : rawSrcEntityId,
                SourceCardId = hidePendingSource ? -1 : rawSrcCardId,
                Kind = pending.Kind.ToString(),
                MinSelect = pending.MinSelect,
                MaxSelect = pending.MaxSelect,
                CanCancel = isMyChoice && pending.CanCancel,
                Prompt = (isMyChoice || !hidePendingSource) ? (pending.Prompt ?? "") : "",
                Candidates = isMyChoice ? pending.Candidates.ToList() : new List<int>(),
            };
        }

        return snap;
    }

    private static int GetAbilityIndex(IReadOnlyList<AbilityDef> list, AbilityDef item)
    {
        if (list == null || item == null) return -1;
        for (int i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], item)) return i;
        return -1;
    }

    private static NetEntityDto ToDto(RuntimeEntity e, bool revealSecret, int? handCost = null, int? hiddenEntityId = null)
    {
        if (e == null) return null;

        if (!revealSecret)
        {
            // 战争迷雾暗牌：只给区域与槽位匿名标识，其余全部隐藏。
            return new NetEntityDto
            {
                EntityId = hiddenEntityId ?? -1,
                EntrySerial = 0,
                PlayerId = e.PlayerId,
                Zone = e.Zone.ToString(),
                CardId = -1,
                IsHidden = true,
            };
        }

        bool accelerating = e.Def?.Kind == CardKind.Spell
            && e.OriginalDef?.AccelerateDefs.Any(tier => ReferenceEquals(tier, e.Def)) == true;
        return new NetEntityDto
        {
            EntityId = e.EntityId,
            EntrySerial = e.EntrySerial,
            PlayerId = e.PlayerId,
            Zone = e.Zone.ToString(),
            CardId = (accelerating ? e.OriginalDef.CardId : e.Def?.CardId > 0 ? e.Def.CardId : e.OriginalDef?.CardId) ?? 0,
            Kind = e.Def?.Kind.ToString() ?? "",
            ArtCardId = (e.Def?.ArtCardId > 0 ? e.Def.ArtCardId : e.OriginalDef?.ArtCardId) ?? 0,
            Cost = e.Cost,
            AccelerateCost = accelerating ? e.Def.BaseCost : null,
            EffectiveHandCost = handCost,
            Attack = e.Attack,
            Life = e.Life,
            MaxLife = e.MaxLife,
            IsEvolved = e.IsEvolved,
            IsSuperEvolved = e.IsSuperEvolved,
            IsSilenced = e.IsSilenced,
            IsManeuvering = e.IsManeuvering,
            ClanOverride = e.ClanOverride.IsValid ? e.ClanOverride.Name : null,
            LastWordsRemoved = e.LastWordsRemoved,
            IsRevealed = e.IsRevealed,
            EnteredTurn = e.EnteredTurn,
            BoardEntryOrder = e.Zone == ZoneRef.Board ? e.BoardEntryOrder : 0,
            AttacksThisTurn = e.AttacksThisTurn,
            AttackedThisTurn = e.AttackedThisTurn,
            EngagedThisTurn = e.EngagedThisTurn,
            FusedThisTurn = e.FusedThisTurn,
            IsFaith = e.IsFaith,
            Keywords = e.Keywords.Select(k => k.Name).ToList(),
            KeywordValues = e.KeywordValues.ToDictionary(kv => kv.Key.Name, kv => kv.Value),
            Traits = e.Traits.Select(t => t.Name).ToList(),
            Counters = e.Counters.ToDictionary(kv => kv.Key.Name, kv => kv.Value),
        };
    }
}
