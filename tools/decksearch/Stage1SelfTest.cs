using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch;

internal static class Stage1SelfTest
{
    private static readonly string[] Sv2Clans =
        ["精灵", "皇家护卫", "巫师", "龙族", "梦魇", "主教", "超越者"];

    internal static void Run(bool verbose = false)
    {
        string gameRoot = FindGameRoot();
        var settings = new SearchSettings
        {
            PoolFile = Path.Combine(gameRoot, "data", "pools", "official-standard.pool.json"),
            PacksDirectory = Path.Combine(gameRoot, "data", "packs"),
            EnabledPacks = ["sv2-basic", "sv2-01"],
            Ais = Sv2Clans.Select(c => new AiSettings { Id = c, LeaderClan = c, IncludeNeutral = true }).ToArray(),
        };

        var runtime = settings.LoadPool(gameRoot);
        var view = runtime.ToCardPoolView();
        var factories = settings.Ais.Select(ai => new DeckFactory(runtime, view, ai)).ToArray();
        var rng = new Random(20260417);
        var decks = factories.Select(f =>
        {
            for (int attempt = 0; attempt < 64; attempt++)
                if (f.Propose(rng, null) is { } cand) return cand;
            throw new InvalidOperationException($"无法为职业 {f.LeaderClan} 构造测试牌组。");
        }).ToArray();

        // 额外构造一副必带深渊之主(10104120)与超越次元(10134310)的巫师牌组以强制覆盖换牌库与高增幅机制
        var runeAi = new AiSettings
        {
            Id = "深渊超越测试",
            LeaderClan = "巫师",
            IncludeNeutral = true,
            RequiredCopies = new Dictionary<int, int> { [10104120] = 3, [10134310] = 3 },
        };
        var runeFactory = new DeckFactory(runtime, view, runeAi);
        var cocytusDeck = Enumerable.Range(0, 64).Select(_ => runeFactory.Propose(rng, null)).First(x => x != null);

        // 1. 跑满 50 局全职业含克隆扰动对比：每逢主阶段空闲点克隆并随机推演 10 步后丢弃，断言原对局零篡改！
        int totalClonesDuring50Games = 0;
        for (int g = 0; g < 50; g++)
        {
            var d0 = g % 5 == 0 ? cocytusDeck : decks[g % decks.Length];
            var d1 = decks[(g * 3 + 1) % decks.Length];
            int seed = Seeds.Combine(99103, g);
            int first = g & 1;

            var cleanSig = PlayReferenceMatch(runtime, view, d0, d1, seed, first, withCloneStress: false, out _);
            var stressedSig = PlayReferenceMatch(runtime, view, d0, d1, seed, first, withCloneStress: true, out int clonesInGame);
            totalClonesDuring50Games += clonesInGame;

            if (cleanSig != stressedSig)
                throw new InvalidOperationException($"Stage 1 克隆零串扰门禁失败（第 {g} 局 seed={seed}）：\nClean:    {cleanSig}\nStressed: {stressedSig}");
        }

        // 2. 战争迷雾与信念重绑定防透视验证
        var swordDeck = decks.First(d => d.Deck.LeaderClan == "皇家护卫");
        VerifyFogOfWarAndBeliefSampling(gameRoot, runtime, view, cocytusDeck, decks[0], swordDeck);

        // 3. 单线程克隆吞吐基准测试（门禁要求 >= 3,000 次/秒）
        var benchState = runtime.CreateBattleState(777, view, loadInstalledContent: false, captureBattleLogs: false);
        var benchRunner = new MatchRunner(benchState);
        benchRunner.StartWithProfiles(0, cocytusDeck.Deck, cocytusDeck.Profile, decks[0].Deck, decks[0].Profile);
        benchRunner.ConfirmMulligan();
        for (int warm = 0; warm < 64; warm++) _ = benchState.CloneDeterminized(0, warm + 1);

        const int benchCount = 2000;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < benchCount; i++)
            _ = benchState.CloneDeterminized(0, i + 100);
        sw.Stop();
        double clonesPerSec = benchCount / Math.Max(1e-6, sw.Elapsed.TotalSeconds);
        if (clonesPerSec < 3000)
            throw new InvalidOperationException($"Stage 1 克隆吞吐未达标：{clonesPerSec:F0} 次/秒 < 3000 次/秒。");

        if (verbose)
            Console.WriteLine($"[Stage 1 PASS] 50 局全职业克隆压力零篡改（累计中途推演克隆 {totalClonesDuring50Games} 次），战争迷雾零透视通过，单核克隆吞吐 {clonesPerSec:F0} 次/秒。");
    }

    private static string PlayReferenceMatch(
        CardPoolRuntime runtime, CardPool view, Candidate a, Candidate b, int seed, int firstPlayer,
        bool withCloneStress, out int cloneCount)
    {
        cloneCount = 0;
        var state = runtime.CreateBattleState(seed, view, loadInstalledContent: false, captureBattleLogs: false);
        var runner = new MatchRunner(state);
        var pilots = new[] { new Pilot(a.Ai, Seeds.Combine(seed, 81)), new Pilot(b.Ai, Seeds.Combine(seed, 82)) };
        var tracker0 = new PublicHandTracker(0);

        runner.StartWithProfiles(firstPlayer, a.Deck, a.Profile, b.Deck, b.Profile);
        while (runner.PendingChoice is { } openChoice)
            runner.SubmitChoice(openChoice.ChoiceId, openChoice.Candidates.Take(openChoice.MinSelect).ToArray());

        tracker0.RecordPreMulliganHand(state);
        for (int p = 0; p < 2; p++)
        {
            var hand = state.Players[p].Hand;
            var ret = pilots[p].Mulligan(hand.Select(e => PilotObservations.VisibleCard(state, e, p)).ToArray()).ToHashSet();
            runner.Mulligan(p, hand.Where(e => ret.Contains(e.EntityId)).ToArray());
        }
        runner.ConfirmMulligan();
        tracker0.RecordPostMulliganHand(state);

        int decisions = 0;
        while (runner.Phase != MatchPhase.Finished && decisions < 800)
        {
            decisions++;
            if (runner.PendingChoice is { } prompt)
            {
                var ans = prompt.Candidates.Take(prompt.MinSelect).ToArray();
                runner.SubmitChoice(prompt.ChoiceId, ans);
                continue;
            }

            // 主阶段空闲边界：执行克隆并跑 10 步破坏性随机推演，验证原状态纹丝不动！
            if (withCloneStress && decisions % 2 == 1)
            {
                cloneCount++;
                _ = tracker0.SnapshotHandViews(state);
                var cloned = state.CloneDeterminized(runner.ActivePlayer, Seeds.Combine(seed, decisions * 31));
                var simRunner = MatchRunner.AttachPlaying(cloned, runner);
                var simRng = new Random(decisions);
                for (int step = 0; step < 10 && simRunner.Phase != MatchPhase.Finished; step++)
                {
                    if (simRunner.PendingChoice is { } cPrompt)
                    {
                        simRunner.SubmitChoice(cPrompt.ChoiceId, cPrompt.Candidates.Take(cPrompt.MinSelect).ToArray());
                        continue;
                    }
                    var simActs = Arena.LegalActions(simRunner);
                    if (simActs.Count == 0) break;
                    simRunner.Execute(simActs[simRng.Next(simActs.Count)]);
                }
            }

            var actions = Arena.LegalActions(runner);
            int active = runner.ActivePlayer;
            var action = actions[decisions % actions.Count];
            runner.Execute(action);
        }

        string p0DeckSig = string.Join(",", state.Players[0].Deck.Select(e => $"{e.EntityId}:{e.Def?.CardId}"));
        string p1DeckSig = string.Join(",", state.Players[1].Deck.Select(e => $"{e.EntityId}:{e.Def?.CardId}"));
        string boardSig = string.Join("|", state.Players.Select(p =>
            string.Join(",", p.Board.Select(e => $"{e.EntityId}:{e.Attack}/{e.Life}:{e.IsEvolved}:{e.IsSuperEvolved}"))));
        return $"W={runner.Winner()};D={decisions};T={state.TurnNumber};L={state.Players[0].Leader.Life}/{state.Players[1].Leader.Life};Ev={state.EventLog.Count};B={boardSig};K0={p0DeckSig.GetHashCode()};K1={p1DeckSig.GetHashCode()}";
    }

    private static void VerifyFogOfWarAndBeliefSampling(string gameRoot, CardPoolRuntime runtime, CardPool view, Candidate runeDeck, Candidate forestDeck, Candidate swordDeck)
    {
        var state = runtime.CreateBattleState(4242, view, loadInstalledContent: false, captureBattleLogs: false);
        var runner = new MatchRunner(state);
        var tracker = new PublicHandTracker(viewerPlayerId: 0);
        runner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        tracker.RecordPreMulliganHand(state);
        // 让玩家 1（巫师）保留前 2 张，换掉后 2 张
        runner.Mulligan(1, state.Players[1].Hand.Skip(2).ToArray());
        runner.ConfirmMulligan();
        tracker.RecordPostMulliganHand(state);

        var slots = tracker.SnapshotHandViews(state);
        if (slots.Count(s => s.KeptInMulligan) != 2)
            throw new InvalidOperationException("PublicHandTracker 未能准确追踪对手起手保留张数。");
        if (slots.Any(s => s.KnownCardId != null))
            throw new InvalidOperationException("战争迷雾违规：未明牌手牌不应暴露 KnownCardId！");

        // 验证信念后验采样能把对手未知暗牌替换为候选卡池分布，且不泄漏原真实卡组
        var runeCards = runtime.AllCards.Values
            .Where(c => !c.IsToken && c.Clan.Name == "巫师" && (c.PackId == "sv2-basic" || c.PackId == "sv2-01"))
            .Take(15)
            .Select(c => (c, 2.5))
            .ToArray();
        var dClimb = runtime.AllCards[10134310];
        var william = runtime.AllCards[10132130];   // 6费 威廉（on_spellboost: counter X +1 -> 入场曲全场打 ctr:X）
        var windBlast = runtime.AllCards[10131320]; // 1费 暴风破（常驻初始 X=2，on_spellboost: counter X +1）
        var slotBeliefs = new[]
        {
            new HiddenSlotBelief(0, SpellboostReceived: 8, Candidates: new[] { (dClimb, 100.0) }),
            new HiddenSlotBelief(1, SpellboostReceived: 7, Candidates: null, PinnedKnownCard: william),
            new HiddenSlotBelief(2, SpellboostReceived: 4, Candidates: null, PinnedKnownCard: windBlast),
        };

        var beliefClone = state.CloneDeterminized(0, 8888, runeCards, slotBeliefs);
        var slot0 = beliefClone.Players[1].Hand[0];
        if (slot0.Def.CardId != 10134310 || beliefClone.EffectiveCost(slot0) != 10)
            throw new InvalidOperationException($"信念采样还原增幅减费失败：expected 10134310@cost10, got {slot0.Def.CardId}@cost{beliefClone.EffectiveCost(slot0)}");
        var slot1 = beliefClone.Players[1].Hand[1];
        int williamSb = beliefClone.ReadEntityCounter(slot1, beliefClone.Schema.Counter("spellboost"));
        int williamX = beliefClone.ReadEntityCounter(slot1, beliefClone.Schema.Counter("X"));
        if (slot1.Def.CardId != 10132130 || beliefClone.EffectiveCost(slot1) != 6 || williamSb != 7 || williamX != 7)
            throw new InvalidOperationException($"威廉增幅实战计数器 ctr:X 还原失败：expected cost6/sb7/X7, got cost{beliefClone.EffectiveCost(slot1)}/sb{williamSb}/X{williamX}");
        var slot2 = beliefClone.Players[1].Hand[2];
        int wbX = beliefClone.ReadEntityCounter(slot2, beliefClone.Schema.Counter("X"));
        if (slot2.Def.CardId != 10131320 || wbX != 6)
            throw new InvalidOperationException($"暴风破常驻初始 X=2 叠加 4 次增幅还原失败：expected X=6, got X={wbX}");

        // 验证稀疏信念签池（仅给 2 张卡高权重）下兜底无放回补齐绝不突破 3 张同名卡上限
        var sparsePosterior = new[] { (dClimb, 2.8), (william, 2.5) };
        var sparseClone = state.CloneDeterminized(0, 8890, sparsePosterior, null);
        var maxDupInSparse = sparseClone.Players[1].Hand.Concat(sparseClone.Players[1].Deck)
            .Where(e => e.Def != null && !e.Def.IsToken)
            .GroupBy(e => e.Def.CardId)
            .Max(g => g.Count());
        if (maxDupInSparse > 3)
            throw new InvalidOperationException($"稀疏后验决定化违反 3 张同名卡上限：单卡出现 {maxDupInSparse} 张！");

        // 验证对手公开替换牌库（如《深渊之主》替换为启示录牌组）后，信念决定化严格保留启示录牌库而非误洗回普通 40 卡构筑
        var apocIds = state.DeckDefs.Expand("Apocalypse Deck");
        state.ReplaceDeck(1, "Apocalypse Deck", apocIds);
        var apocClone = state.CloneDeterminized(0, 8895, runeCards, null);
        if (apocClone.Players[1].Deck.Count != apocIds.Count || apocClone.Players[1].Deck.Any(e => !e.Def.IsToken))
            throw new InvalidOperationException("对手换牌库后 CloneDeterminized 错误将启示录牌库覆盖回普通构筑卡！");

        // 验证已公开进墓 3 张同名卡后，PublicHandTracker 准确记满 3 张且信念决定化绝不再采样出第 4 张非法副本
        for (int m = 0; m < 3; m++)
            _ = state.CreateEntity(10134310, ZoneRef.Cemetery, 1);
        tracker.Sync(state);
        if (tracker.ObservedOpponentCards.GetValueOrDefault(10134310) != 3)
            throw new InvalidOperationException($"爆牌/弃牌直入墓地的构筑卡未计入公开记牌器：got {tracker.ObservedOpponentCards.GetValueOrDefault(10134310)}");
        var capCheckPosterior = runeCards.Append((dClimb, 3.0)).ToArray();
        var capClone = state.CloneDeterminized(0, 8899, capCheckPosterior, null);
        bool leakedFourthCopy = capClone.Players[1].Hand.Concat(capClone.Players[1].Deck).Any(e => !e.IsRevealed && e.Def?.CardId == 10134310);
        if (leakedFourthCopy)
            throw new InvalidOperationException("信念决定化违反 3 张同名卡上限：已进墓 3 张仍采样出第 4 张副本！");

        // 验证公开回手明牌锚定（PinnedKnownCard）在信念决定化克隆中绝不被随机牌库抽样覆盖，且 OmegaEncoder 按 EntityId 去重并过滤衍生 Token
        var roachDef = runtime.AllCards[10113120]; // 破魔虫
        var pinnedBeliefs = new[]
        {
            new HiddenSlotBelief(0, SpellboostReceived: 0, Candidates: null, PinnedKnownCard: roachDef)
        };
        var pinnedClone = state.CloneDeterminized(0, 9999, runeCards, pinnedBeliefs);
        if (pinnedClone.Players[1].Hand[0].Def.CardId != 10113120)
            throw new InvalidOperationException("PinnedKnownCard 公开回手牌在 CloneDeterminized 中被错误覆盖。");

        var encCheck = new Omega.OmegaEncoder(runtime);
        var bounceState = runtime.CreateBattleState(5151, view, loadInstalledContent: false, captureBattleLogs: false);
        var bounceRunner = new MatchRunner(bounceState);
        var bounceTracker = new PublicHandTracker(viewerPlayerId: 0);
        bounceRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, forestDeck.Deck, forestDeck.Profile);
        bounceTracker.RecordPreMulliganHand(bounceState);
        bounceRunner.ConfirmMulligan();
        bounceTracker.RecordPostMulliganHand(bounceState);
        var oneRoach = bounceState.CreateEntity(10113120, ZoneRef.Board, 1);
        var roachSnap = new ShadowverseFan.KernelV3.Vm.EntitySnapshot { EntityId = oneRoach.EntityId, CardId = roachDef.CardId, Def = roachDef };
        for (int rep = 0; rep < 3; rep++)
        {
            bounceState.Players[1].PlayedThisMatch.Add(roachDef);
            bounceState.Players[1].PlayedSnapshotsThisMatch.Add(roachSnap);
        }
        var fairyToken = bounceState.CreateEntity(90011110, ZoneRef.Cemetery, 1);
        var fairySnap = new ShadowverseFan.KernelV3.Vm.EntitySnapshot { EntityId = fairyToken.EntityId, CardId = fairyToken.Def.CardId, Def = fairyToken.Def };
        for (int rep = 0; rep < 5; rep++)
        {
            bounceState.Players[1].PlayedThisMatch.Add(fairyToken.Def);
            bounceState.Players[1].PlayedSnapshotsThisMatch.Add(fairySnap);
        }
        bounceTracker.Sync(bounceState);
        var bounceObs = encCheck.EncodeMainPhase(bounceRunner, Arena.SmartLegalActions(bounceRunner), 0, bounceTracker);
        int roachIdx = encCheck.CardIdToIndex[10113120];
        int fairyIdx = encCheck.CardIdToIndex[90011110];
        if (bounceObs.ObservedOppBag[roachIdx] != 1 || bounceTracker.ObservedOpponentCards.GetValueOrDefault(10113120) != 1)
            throw new InvalidOperationException($"回手同一实体多次重拍不应虚增对手已消耗副本数：expected 1, got bag={bounceObs.ObservedOppBag[roachIdx]}, tracker={bounceTracker.ObservedOpponentCards.GetValueOrDefault(10113120)}");
        if (bounceObs.ObservedOppBag[fairyIdx] != 0)
            throw new InvalidOperationException($"衍生 Token 不应计入对手构筑消耗袋：got {bounceObs.ObservedOppBag[fairyIdx]}");

        // 验证对手手握多张增幅牌施放 1 张法术时，PublicHandTracker 严格只记 +1 次公开增幅（杜绝按暗牌逐张 OnSpellboost 重复累加与侧信道泄漏）
        var sbState = runtime.CreateBattleState(4243, view, loadInstalledContent: false, captureBattleLogs: false);
        var sbRunner = new MatchRunner(sbState);
        var sbTracker = new PublicHandTracker(viewerPlayerId: 0);
        sbRunner.StartWithProfiles(1, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        sbState.Players[1].Hand.Clear();
        sbState.CreateEntity(10134310, ZoneRef.Hand, 1); // 超越次元 #1
        sbState.CreateEntity(10134310, ZoneRef.Hand, 1); // 超越次元 #2
        var targetDummy = sbState.CreateEntity(90011110, ZoneRef.Board, 0, atk: 1, life: 2);
        targetDummy.EnteredTurn = 0;
        var spellEnt = sbState.CreateEntity(10131320, ZoneRef.Hand, 1); // 1费 暴风破
        sbTracker.RecordPreMulliganHand(sbState);
        sbRunner.ConfirmMulligan();
        sbTracker.RecordPostMulliganHand(sbState);
        sbState.WriteCounter(1, sbState.Schema.Counter("pp"), 3);
        sbState.WriteCounter(1, sbState.Schema.Counter("max_pp"), 3);
        var playSpell = Arena.SmartLegalActions(sbRunner)
            .FirstOrDefault(a => a.Kind == PlayerActionKind.PlayCard && a.Subject?.EntityId == spellEnt.EntityId);
        if (playSpell != null && sbRunner.Execute(playSpell))
        {
            while (sbRunner.PendingChoice is { } spPrompt)
                sbRunner.SubmitChoice(spPrompt.ChoiceId, spPrompt.Candidates.Take(spPrompt.MinSelect).ToArray());
            var postSlots = sbTracker.SnapshotHandViews(sbState);
            if (postSlots.Take(2).Any(s => s.SpellboostCountReceived != 1))
                throw new InvalidOperationException($"PublicHandTracker 法术增幅计数异常：期望 1，实测 [{string.Join(",", postSlots.Select(x => x.SpellboostCountReceived))}]");
            var endFoeTurn = sbRunner.GetLegalActions().First(a => a.Kind == PlayerActionKind.EndTurn);
            sbRunner.Execute(endFoeTurn);
            while (sbRunner.PendingChoice is { } etPrompt)
                sbRunner.SubmitChoice(etPrompt.ChoiceId, etPrompt.Candidates.Take(etPrompt.MinSelect).ToArray());
            sbTracker.Sync(sbState);
            if (sbTracker.LastOpponentUnspentPp != 2)
                throw new InvalidOperationException($"PublicHandTracker 敌方回合末剩余能量追踪异常：期望 2，实测 {sbTracker.LastOpponentUnspentPp?.ToString() ?? "null"}");
        }

        // 验证同回合先抽牌（OnDeckToHand）再施放法术的时间序增幅追踪，以及真实 MoveEntity 回手（OnReturnToHand）明牌锁定
        var ordState = runtime.CreateBattleState(4244, view, loadInstalledContent: false, captureBattleLogs: false);
        var ordRunner = new MatchRunner(ordState);
        var ordTracker = new PublicHandTracker(viewerPlayerId: 0);
        ordRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        ordTracker.RecordPreMulliganHand(ordState);
        ordRunner.ConfirmMulligan();
        ordTracker.RecordPostMulliganHand(ordState);
        // 推进至玩家 1（巫师）回合：回合开始自动抽第 5 张牌，随后施放暴风破，验证刚抽上手的第 5 张牌必须计入 +1 增幅！
        var p0Dummy = ordState.CreateEntity(90011110, ZoneRef.Board, 0, atk: 1, life: 3);
        p0Dummy.EnteredTurn = 0;
        var p1BoardUnit = ordState.CreateEntity(10113140, ZoneRef.Board, 1, atk: 1, life: 2);
        var endP0 = ordRunner.GetLegalActions().First(a => a.Kind == PlayerActionKind.EndTurn);
        ordRunner.Execute(endP0);
        while (ordRunner.PendingChoice is { } c0) ordRunner.SubmitChoice(c0.ChoiceId, c0.Candidates.Take(c0.MinSelect).ToArray());
        // 模拟场上随从真实回手（触发 MoveEntity -> OnReturnToHand，此时 Snapshot.Zone == Hand）
        ordState.MoveEntity(p1BoardUnit, ZoneRef.Hand, 1);
        var wbInHand = ordState.CreateEntity(10131320, ZoneRef.Hand, 1);
        ordState.WriteCounter(1, ordState.Schema.Counter("pp"), 3);
        var castWb = Arena.SmartLegalActions(ordRunner).First(a => a.Kind == PlayerActionKind.PlayCard && a.Subject?.EntityId == wbInHand.EntityId);
        ordRunner.Execute(castWb);
        while (ordRunner.PendingChoice is { } c1) ordRunner.SubmitChoice(c1.ChoiceId, c1.Candidates.Take(c1.MinSelect).ToArray());
        var ordViews = ordTracker.SnapshotHandViews(ordState);
        var bouncedView = ordViews.FirstOrDefault(v => v.EntityId == p1BoardUnit.EntityId);
        var turnDrawView = ordViews.FirstOrDefault(v => v.Origin == HandSlotOrigin.NaturalDraw && !v.KeptInMulligan && v.TurnEntered >= 1);
        if (bouncedView == null || bouncedView.KnownCardId != 10113140 || bouncedView.SpellboostCountReceived != 1)
            throw new InvalidOperationException($"真实回手明牌锁定或同回合后续增幅异常：bounced={bouncedView?.KnownCardId}/sb={bouncedView?.SpellboostCountReceived}");
        if (turnDrawView == null || turnDrawView.SpellboostCountReceived != 1)
            throw new InvalidOperationException($"敌方回合初新抽手牌漏记同回合后续法术增幅：got sb={turnDrawView?.SpellboostCountReceived ?? -1}");

        // 验证公开衍生置入手牌（如《妖精召集令》10111310 生成 2 张《妖精》90011110）被零透视合法识别为 GeneratedOrTutor + KnownCardId，并在信念决定化中完整保留而非篡改为构筑卡
        var convState = runtime.CreateBattleState(4245, view, loadInstalledContent: false, captureBattleLogs: false);
        var convRunner = new MatchRunner(convState);
        var convTracker = new PublicHandTracker(viewerPlayerId: 0);
        convRunner.StartWithProfiles(1, runeDeck.Deck, runeDeck.Profile, forestDeck.Deck, forestDeck.Profile);
        convState.Players[1].Hand.Clear();
        var convSpell = convState.CreateEntity(10111310, ZoneRef.Hand, 1); // 1费 妖精召集令：add_to_hand 2 #90011110
        convTracker.RecordPreMulliganHand(convState);
        convRunner.ConfirmMulligan();
        convTracker.RecordPostMulliganHand(convState);
        var playConv = Arena.SmartLegalActions(convRunner).First(a => a.Kind == PlayerActionKind.PlayCard && a.Subject?.EntityId == convSpell.EntityId);
        convRunner.Execute(playConv);
        while (convRunner.PendingChoice is { } cp) convRunner.SubmitChoice(cp.ChoiceId, cp.Candidates.Take(cp.MinSelect).ToArray());
        var convViews = convTracker.SnapshotHandViews(convState);
        var pinnedFairies = convViews.Where(v => v.Origin == HandSlotOrigin.GeneratedOrTutor && v.KnownCardId == 90011110).ToArray();
        if (pinnedFairies.Length != 2)
            throw new InvalidOperationException($"公开衍生手牌追踪失败：期望识别 2 张妖精 (90011110)，实测 {pinnedFairies.Length} 张。");
        var convSlotBeliefs = pinnedFairies
            .Select(v => new HiddenSlotBelief(v.SlotIndex, v.SpellboostCountReceived, null, PinnedKnownCard: runtime.AllCards[90011110]))
            .ToArray();
        var forestPosterior = runtime.AllCards.Values
            .Where(c => !c.IsToken && c.Clan.Name == "精灵" && (c.PackId == "sv2-basic" || c.PackId == "sv2-01"))
            .Take(12)
            .Select(c => (c, 2.5))
            .ToArray();
        var convClone = convState.CloneDeterminized(0, 7777, forestPosterior, convSlotBeliefs);
        if (pinnedFairies.Any(v => convClone.Players[1].Hand[v.SlotIndex].Def?.CardId != 90011110))
            throw new InvalidOperationException("对手公开衍生入手的妖精在 CloneDeterminized 中被错误覆写为普通构筑卡！");

        // 验证 SynergyDeckGenerator 全链路严格遵守必带张数与排除卡约束
        var sharedProfiles = runtime.AllCards.Values.ToDictionary(c => c.CardId, c => AstCardRoleScanner.AnalyzeCard(c, runtime));
        var constrainedAi = new AiSettings
        {
            Id = "约束验证",
            LeaderClan = "巫师",
            IncludeNeutral = true,
            RequiredCopies = new Dictionary<int, int> { [10134310] = 3, [10104120] = 2 },
            ExcludedCardIds = [10131320],
        };
        var synGen = new SynergyDeckGenerator(runtime, view, constrainedAi, sharedProfiles);
        var cRng = new Random(7788);
        var sampled = synGen.SampleTabulaRasa(cRng, 0.75, 0.90);
        var mutated = synGen.SampleTabulaRasa(cRng, 0.75, 0.90, sampled);
        var projected = synGen.ProjectContinuousVector(Enumerable.Range(0, synGen.EligibleCards.Count).Select(i => Math.Sin(i)).ToArray());
        foreach (var cand in new[] { sampled, mutated, projected })
        {
            if (cand == null || !synGen.SatisfiesConstraints(cand.Deck))
                throw new InvalidOperationException("SynergyDeckGenerator 未能严格满足必带卡或排除卡约束。");
            var map = cand.Deck.Cards.ToDictionary(x => x.cardId, x => x.count);
            if (map.GetValueOrDefault(10134310) != 3 || map.GetValueOrDefault(10104120) < 2 || map.ContainsKey(10131320))
                throw new InvalidOperationException("SynergyDeckGenerator 产出的卡组违反 RequiredCopies / ExcludedCardIds。");
        }

        // 验证对手作为先手（_foe == FirstPlayer == 1）时，ConfirmMulligan 自动执行的第 1 回合抽牌严格标记为 NaturalDraw (TurnEntered == 1) 而非 MulliganDrawn
        var fpState = runtime.CreateBattleState(4246, view, loadInstalledContent: false, captureBattleLogs: false);
        var fpRunner = new MatchRunner(fpState);
        var fpTracker = new PublicHandTracker(viewerPlayerId: 0);
        fpRunner.StartWithProfiles(1, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        fpTracker.RecordPreMulliganHand(fpState);
        fpRunner.Mulligan(1, fpState.Players[1].Hand.Skip(2).ToArray());
        fpRunner.ConfirmMulligan();
        fpTracker.RecordPostMulliganHand(fpState);
        var fpViews = fpTracker.SnapshotHandViews(fpState);
        if (fpViews.Length != 5
            || fpViews.Count(v => v.Origin == HandSlotOrigin.OpeningKept && v.KeptInMulligan && v.TurnEntered == 0) != 2
            || fpViews.Count(v => v.Origin == HandSlotOrigin.MulliganDrawn && !v.KeptInMulligan && v.TurnEntered == 0) != 2
            || fpViews.Count(v => v.Origin == HandSlotOrigin.NaturalDraw && !v.KeptInMulligan && v.TurnEntered == 1) != 1)
        {
            throw new InvalidOperationException($"先手敌方第 1 回合自然抽牌与换牌阶段混淆：[{string.Join("; ", fpViews.Select(v => $"{v.Origin}@T{v.TurnEntered}(kept={v.KeptInMulligan})"))}]");
        }

        // 验证战争迷雾下敌方隐藏融合素材区（FuseMaterial）与 OnFuse/OnFusedMaterial 增量事件绝不泄露未公开暗牌卡号
        var hiddenFuseMat = fpState.CreateEntity(10134310, ZoneRef.FuseMaterial, 1);
        hiddenFuseMat.IsRevealed = false;
        int logIdxBeforeFuse = fpState.EventLog.Count;
        var unrevHost = fpState.Players[1].Hand[0];
        fpState.EmitEvent(new VmEvent { Kind = CoreEvent.OnFusedMaterial, PlayerId = 1, Subject = EntityRef.From(hiddenFuseMat), Object = EntityRef.From(unrevHost) });
        fpState.EmitEvent(new VmEvent { Kind = CoreEvent.OnFuse, PlayerId = 1, Subject = EntityRef.From(unrevHost), Amount = 1 });
        fpTracker.Sync(fpState);
        var fpObs = encCheck.EncodeMainPhase(fpRunner, Arena.SmartLegalActions(fpRunner), 0, fpTracker);
        int dClimbIdx = encCheck.CardIdToIndex[10134310];
        if (fpTracker.ObservedOpponentCards.GetValueOrDefault(10134310) != 0 || fpObs.ObservedOppBag[dClimbIdx] != 0)
            throw new InvalidOperationException("战争迷雾泄漏：敌方未公开 FuseMaterial 素材被计入公开记牌器或 ObservedOppBag！");
        var netSnap = ShadowverseFan.KernelV3.Net.FogOfWarSanitizer.BuildForViewer(fpState, fpRunner, viewerPlayerId: 0, eventLogFromIdx: logIdxBeforeFuse);
        if (netSnap.NewEvents.Any(ev => ev.Kind is nameof(CoreEvent.OnFuse) or nameof(CoreEvent.OnFusedMaterial) && ev.SubjectCardId != -1))
            throw new InvalidOperationException("战争迷雾泄漏：FogOfWarSanitizer 未抹去敌方未公开手牌的 OnFuse / OnFusedMaterial SubjectCardId！");

        // 验证 CaptureGroundTruthForBelief 严格跳过已被公开回手锚定的明牌槽位，杜绝 ObservedOppBag + HiddenBag > 3 双重计数
        var ordEndP1 = ordRunner.GetLegalActions().First(a => a.Kind == PlayerActionKind.EndTurn);
        ordRunner.Execute(ordEndP1);
        while (ordRunner.PendingChoice is { } c2) ordRunner.SubmitChoice(c2.ChoiceId, c2.Candidates.Take(c2.MinSelect).ToArray());
        var ordObs = encCheck.EncodeMainPhase(ordRunner, Arena.SmartLegalActions(ordRunner), 0, ordTracker);
        var (gtBag, gtSlots) = Omega.TrajectorySerializer.CaptureGroundTruthForBelief(ordState, 0, encCheck, ordObs);
        int bouncedHandIdx = ordState.Players[1].Hand.FindIndex(e => e.EntityId == p1BoardUnit.EntityId);
        int bouncedTokIdx = 3 + ordState.Players[0].Hand.Count + bouncedHandIdx;
        if (bouncedHandIdx < 0 || ordObs.CardIndices[bouncedTokIdx] < 0 || gtSlots[bouncedTokIdx] != -1)
            throw new InvalidOperationException($"公开回手明牌槽位未从暗牌监督标签中排除：obsCard={ordObs.CardIndices[bouncedTokIdx]}, gtSlot={gtSlots[bouncedTokIdx]}");
        for (int c = 0; c < encCheck.NumCards; c++)
            if (ordObs.ObservedOppBag[c] + gtBag[c] > 3 && !encCheck.IndexToDef[c].IsToken)
                throw new InvalidOperationException($"信念真值袋与公开观测袋之和突破 3 张上限：card={encCheck.IndexToDef[c].CardId}, obs={ordObs.ObservedOppBag[c]}, hid={gtBag[c]}");

        // 验证换牌库后将普通暗牌洗回牌库（深渊之主 -> 超越次元）时，CloneDeterminized 从普通信念池补齐 3 张普通卡缺口，绝不凭空多复制任何启示录衍生卡
        var mixApocState = runtime.CreateBattleState(4247, view, loadInstalledContent: false, captureBattleLogs: false);
        var mixApocRunner = new MatchRunner(mixApocState);
        mixApocRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        mixApocRunner.ConfirmMulligan();
        var preRepHandCards = mixApocState.Players[1].Hand.Take(3).ToArray();
        var baseApocList = mixApocState.DeckDefs.Expand("Apocalypse Deck");
        mixApocState.ReplaceDeck(1, "Apocalypse Deck", baseApocList);
        foreach (var hc in preRepHandCards)
            mixApocState.MoveEntity(hc, ZoneRef.Deck, 1);
        var expectedApocMultiset = baseApocList.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        for (int sIdx = 0; sIdx < 16; sIdx++)
        {
            var mixClone = mixApocState.CloneDeterminized(0, 9300 + sIdx, runeCards, null);
            var hiddenPool = mixClone.Players[1].Hand.Concat(mixClone.Players[1].Deck).ToArray();
            int tokenCount = hiddenPool.Count(e => e.Def is { IsToken: true });
            int normalCount = hiddenPool.Count(e => e.Def is { IsToken: false });
            if (tokenCount != baseApocList.Count || normalCount != preRepHandCards.Length + (mixApocState.Players[1].Hand.Count))
                throw new InvalidOperationException($"换牌库后混洗普通手牌张数不守恒：tokens={tokenCount}(期望{baseApocList.Count}), normals={normalCount}");
            foreach (var (apocCid, expCnt) in expectedApocMultiset)
            {
                int actCnt = hiddenPool.Count(e => e.Def?.CardId == apocCid);
                if (actCnt != expCnt)
                    throw new InvalidOperationException($"换牌库后混洗普通手牌错误篡改了启示录单卡 {apocCid} 份数：实测 {actCnt}，期望 {expCnt}！");
            }
        }

        // (J1) 格式与加载路径自检：用合成权重验证 RNETv211 的读写契约，不依赖任何外部文件。
        //
        // 这里刻意**不**复用下面那些战术强度断言：合成权重是随机数，
        // 用它去跑「阿尔贝尔 12 血精确斩杀」「12/12 残局」这类强度题只会得到噪声结论。
        // 强度断言必须使用真实训练权重（见 (J2)），两者不能混为一谈。
        {
            string fmtRnet = Path.Combine(Path.GetTempPath(), $"sv2_synthetic_fmt_{Guid.NewGuid():N}.rnet");
            try
            {
                SyntheticRnet.CreateForPool(fmtRnet, runtime, dModel: 32, nHeads: 4, nLayers: 1);
                using var fmtInf = new Omega.NativeSimdInferencer(fmtRnet);
                if (fmtInf.NumCards != encCheck.NumCards)
                    throw new InvalidOperationException($"合成 RNET 卡数不符：{fmtInf.NumCards} != {encCheck.NumCards}");
                var fmtState = runtime.CreateBattleState(7502, view, loadInstalledContent: false, captureBattleLogs: false);
                var fmtRunner = new MatchRunner(fmtState);
                fmtRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
                fmtRunner.ConfirmMulligan();
                var fmtObs = encCheck.EncodeMainPhase(fmtRunner, Arena.SmartLegalActions(fmtRunner), 0);
                var fmtPred = fmtInf.Evaluate(fmtObs);
                if (!float.IsFinite(fmtPred.WinScore) || fmtPred.PolicyLogits.Any(x => !float.IsFinite(x)))
                    throw new InvalidOperationException("合成 RNET 推理产生非有限数值。");
            }
            finally
            {
                try { if (File.Exists(fmtRnet)) File.Delete(fmtRnet); } catch { }
            }
        }
      
        // (J2) 战术强度断言：必须使用真实训练权重。
        // 权重缺失或格式过期时**明确跳过并报告**，绝不静默判过 ——
        // 否则「没权重」会被记成「已通过」，自检的结论就不再可信。
        string prodRnet = Path.Combine(gameRoot, "tools", "decksearch", "models", "sv2_01_omega.rnet");
        bool hasProdModel = Omega.ManagedCudaInferencer.IsValidCurrentRnet(prodRnet, encCheck.NumCards);
        if (!hasProdModel)
        {
            Console.WriteLine($"[SKIP] 战术强度断言需要当前格式（RNETv211）的真实权重，未找到或格式过期：{prodRnet}");
        }
        else if (runtime.AllCards.ContainsKey(10124110))
        {
            using var simdInf = new Omega.NativeSimdInferencer(prodRnet);
            var albState = runtime.CreateBattleState(4248, view, loadInstalledContent: false, captureBattleLogs: false);
            var albRunner = new MatchRunner(albState);
            albRunner.StartWithProfiles(0, swordDeck.Deck, swordDeck.Profile, runeDeck.Deck, runeDeck.Profile);
            albRunner.ConfirmMulligan();
            albState.Players[0].Hand.Clear();
            albState.Players[0].Board.Clear();
            albState.Players[1].Board.Clear();
            albState.TurnNumber = 9;
            albState.Players[0].OwnTurnsStarted = 9;
            albState.Players[0].SepUnlocked = true;
            albState.WriteCounter(0, albState.Schema.Counter("pp"), 9);
            albState.WriteCounter(0, albState.Schema.Counter("max_pp"), 9);
            albState.WriteCounter(0, albState.Schema.Counter("sep"), 1);
            albState.Players[1].Leader.Life = 12;
            albState.CreateEntity(10124110, ZoneRef.Hand, 0); // 5费 3/5 疾驰，爆能强化9：敌方随从全场打3 + 本回合可攻击2次 -> 超进化6×2=12血满额斩杀
            var pilot = new Omega.GumbelSearchPilot(runtime, encCheck, simdInf, swordDeck.Deck, simulationBudget: 8, sharedProfiles: sharedProfiles);
            int guardAlb = 0;
            while (albRunner.Phase == MatchPhase.Playing && albRunner.ActivePlayer == 0 && guardAlb++ < 8)
            {
                if (albRunner.PendingChoice is { } ap)
                {
                    albRunner.SubmitChoice(ap.ChoiceId, pilot.AnswerPendingChoice(albRunner, ap));
                    continue;
                }
                var acts = Arena.SmartLegalActions(albRunner);
                int pick = pilot.ChooseActionIndex(albRunner, acts, 4248 + guardAlb);
                if (!albRunner.Execute(acts[pick]) || acts[pick].Kind == PlayerActionKind.EndTurn)
                    break;
            }
            if (albRunner.Winner() != 0)
                throw new InvalidOperationException($"GumbelSearchPilot 漏算 9 费爆能阿尔贝尔超进化二连击 12 血精确斩杀：敌方残血={albState.Players[1].Leader.Life}");

            // 验证 GumbelSearchPilot 在自对弈采样中命中预搜索抉择队列（_queuedVerifiedChoices）时完整录制 PhaseFlag=2 搜索纠偏策略标签，绝不漏录！
            var p10Traj = new List<Omega.TrajectoryStepRecord>();
            var unrecordedSuite = TacticalBenchmarkSuite.EvaluateAll(runtime,
                (rt, d) => new Omega.GumbelSearchPilot(rt, encCheck, simdInf, d, simulationBudget: 16,
                    enableExactLethalVerifier: true, sharedProfiles: sharedProfiles), verbose: false);
            var p10Suite = TacticalBenchmarkSuite.EvaluateAll(runtime,
                (rt, d) => new Omega.GumbelSearchPilot(rt, encCheck, simdInf, d, simulationBudget: 16, enableExactLethalVerifier: true, trajectorySink: p10Traj, sharedProfiles: sharedProfiles),
                verbose: false);
            if (!p10Suite.Select(p => (p.Id, p.Passed, p.Detail))
                    .SequenceEqual(unrecordedSuite.Select(p => (p.Id, p.Passed, p.Detail))))
                throw new InvalidOperationException("Trajectory recording changed tactical puzzle decisions.");
            var choiceTargets = p10Traj.Where(s => s.PhaseFlag == 2).ToArray();
            if (choiceTargets.Length == 0 || choiceTargets.Any(s => s.TargetPolicy.Any(p => !float.IsFinite(p) || p < 0)
                || Math.Abs(s.TargetPolicy.Sum() - 1) > 1e-4))
                throw new InvalidOperationException("Missing or invalid recorded choice policy distributions.");
        }

        // 验证第五轮+第六轮深度回归断言：
        // (A) FogOfWarSanitizer 在对手发起未提交 PreAction 预选及 OnSpellboost 暗牌增幅时不泄露暗牌身份；
        // (B) CloneDeterminized 剥离隐藏融合历史/素材并完整重放 FusedKinds 集合与 OnFuse 变身（未来核心 -> 攻击创造物、毁灭创造物α 二次融合 -> 卓越创造物Ω）；
        // (C) PublicHandTracker 准确处理《超越次元》先洗回抽 5 再 +5 增幅、《洋葱军团兵》攻击增幅与《闪光魔法剑士》模式 1 增幅；
        // (D) OmegaEncoder 正确映射纹章 ArtCardId、先手额外 PP 恒 0、以及 EncodePendingChoice 保留对手明牌追踪；
        // (E) official-standard.pool.json 默认全卡池彻底不含 testset-v2 回归测试假卡。
        VerifyRound6AuditRegressions(gameRoot, runtime, view, runeDeck, forestDeck, runeCards, encCheck);
    }

    private static void VerifyRound6AuditRegressions(
        string gameRoot,
        CardPoolRuntime runtime,
        CardPool view,
        Candidate runeDeck,
        Candidate forestDeck,
        (CardDef Card, double Weight)[] runeCards,
        Omega.OmegaEncoder encCheck)
    {
        // (A) FogOfWarSanitizer PreAction 预选脱敏与 OnSpellboost 暗牌脱敏
        var fogState = runtime.CreateBattleState(6101, view, loadInstalledContent: false, captureBattleLogs: false);
        var fogRunner = new MatchRunner(fogState);
        fogRunner.StartWithProfiles(1, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        fogState.Players[1].Hand.Clear();
        var hiddenSbSpell = fogState.CreateEntity(10134310, ZoneRef.Hand, 1);
        var modeFollower = fogState.CreateEntity(10031110, ZoneRef.Hand, 1); // 闪光魔法剑士（打出触发模式预选/抉择）
        fogRunner.ConfirmMulligan();
        fogState.WriteCounter(1, fogState.Schema.Counter("pp"), 5);
        fogState.WriteCounter(1, fogState.Schema.Counter("max_pp"), 5);
        int evCursor = fogState.EventLog.Count;
        fogState.EmitEvent(new VmEvent { Kind = CoreEvent.OnSpellboost, PlayerId = 1, Subject = EntityRef.From(hiddenSbSpell), Amount = 1 });
        // 构造一个带预选目标的牌（暴风破需敌方目标 -> PreChoiceInspector 会挂起 PreAction）
        var enemyTargetA = fogState.CreateEntity(90011110, ZoneRef.Board, 0, atk: 1, life: 2);
        var enemyTargetB = fogState.CreateEntity(90011110, ZoneRef.Board, 0, atk: 1, life: 2);
        enemyTargetA.EnteredTurn = enemyTargetB.EnteredTurn = 0;
        var wbPre = fogState.CreateEntity(10131320, ZoneRef.Hand, 1);
        _ = fogRunner.PlayCard(wbPre);
        var fogSnap = ShadowverseFan.KernelV3.Net.FogOfWarSanitizer.BuildForViewer(fogState, fogRunner, viewerPlayerId: 0, eventLogFromIdx: evCursor);
        if (fogSnap.NewEvents.Any(e => e.Kind == nameof(CoreEvent.OnSpellboost) && e.SubjectCardId != -1))
            throw new InvalidOperationException("FogOfWarSanitizer 泄露了敌方暗牌 OnSpellboost 的 SubjectCardId！");
        if (fogRunner.PreAction != null && fogSnap.Pending is { SourceCardId: > 0 })
            throw new InvalidOperationException($"FogOfWarSanitizer 在敌方 PreAction 预选阶段泄露了未打出暗牌 SourceCardId={fogSnap.Pending.SourceCardId}！");

        // (B) CloneDeterminized 剥离隐藏融合历史 + 重放 OnFuse 变身与 FusedKinds 集合递增
        var fuseState = runtime.CreateBattleState(6102, view, loadInstalledContent: false, captureBattleLogs: false);
        var fuseRunner = new MatchRunner(fuseState);
        fuseRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        fuseRunner.ConfirmMulligan();
        fuseState.Players[1].Hand.Clear();
        var hostAlpha = fuseState.CreateEntity(90073110, ZoneRef.Hand, 1); // 毁灭创造物α（融合 >=2 种变身 #90074110 卓越创造物Ω）
        var hostCore = fuseState.CreateEntity(90071210, ZoneRef.Hand, 1);  // 未来核心（融合变身 #90072110 攻击创造物）
        var feedMat = fuseState.CreateEntity(90071220, ZoneRef.Hand, 1);   // 过往核心（供克隆后二次融合测试）
        var secretMat = fuseState.CreateEntity(10134310, ZoneRef.FuseMaterial, 1);
        secretMat.FusedIntoId = hostAlpha.EntityId;
        fuseState.Players[1].FusedSnapshotsThisMatch.Add(secretMat.TakeSnapshot());

        var fuseBeliefs = new[]
        {
            new HiddenSlotBelief(0, 0, null, PinnedKnownCard: runtime.AllCards[90073110], FuseReceived: 1),
            new HiddenSlotBelief(1, 0, null, PinnedKnownCard: runtime.AllCards[90071210], FuseReceived: 1),
            new HiddenSlotBelief(2, 0, null, PinnedKnownCard: runtime.AllCards[90071220], FuseReceived: 0),
        };
        var fuseClone = fuseState.CloneDeterminized(0, 9601, runeCards, fuseBeliefs);
        if (fuseClone.Players[1].FuseMaterial.Count != 0 || fuseClone.Players[1].FusedSnapshotsThisMatch.Count != 0)
            throw new InvalidOperationException("CloneDeterminized 未彻底清除对手隐藏 FuseMaterial 或 FusedSnapshotsThisMatch！");
        if (fuseClone.Players[1].Hand[1].Def?.CardId != 90072110)
            throw new InvalidOperationException($"RebindHiddenEntity 未重放未来核心 OnFuse 变身：got {fuseClone.Players[1].Hand[1].Def?.CardId}");
        var clonedAlpha = fuseClone.Players[1].Hand[0];
        var clonedFeed = fuseClone.Players[1].Hand[2];
        var fuseSimRunner = MatchRunner.AttachPlaying(fuseClone, fuseRunner);
        fuseClone.ActivePlayer = 1;
        fuseSimRunner.Vm.CurrentTurnOwner = 1;
        if (!fuseSimRunner.Turns.FuseCards(1, clonedAlpha, [clonedFeed], fuseSimRunner.Vm) || clonedAlpha.Def?.CardId != 90074110)
            throw new InvalidOperationException($"毁灭创造物α 决定化重绑后再融合第 2 种素材未能递增 fuse_kinds 变身卓越创造物Ω：got {clonedAlpha.Def?.CardId}, kinds={clonedAlpha.FusedKinds.Count}");

        // (C) PublicHandTracker：超越次元(抽5后+5)、洋葱军团兵(攻击+1)、闪光魔法剑士(模式1 +2)
        var dcState = runtime.CreateBattleState(6103, view, loadInstalledContent: false, captureBattleLogs: false);
        var dcRunner = new MatchRunner(dcState);
        var dcTracker = new PublicHandTracker(viewerPlayerId: 0);
        dcRunner.StartWithProfiles(1, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        dcState.Players[1].Hand.Clear();
        var dClimbEnt = dcState.CreateEntity(10134310, ZoneRef.Hand, 1);
        dClimbEnt.Cost = 0;
        var onion = dcState.CreateEntity(90032110, ZoneRef.Board, 1, atk: 1, life: 2); // 洋葱军团兵：攻击时手牌增幅+1
        onion.EnteredTurn = 0;
        var p0Target = dcState.CreateEntity(90011110, ZoneRef.Board, 0, atk: 1, life: 5);
        p0Target.EnteredTurn = 0;
        dcTracker.RecordPreMulliganHand(dcState);
        dcRunner.ConfirmMulligan();
        dcTracker.RecordPostMulliganHand(dcState);
        dcState.WriteCounter(1, dcState.Schema.Counter("pp"), 10);
        dcState.WriteCounter(1, dcState.Schema.Counter("max_pp"), 10);
        var playDc = Arena.SmartLegalActions(dcRunner).First(a => a.Kind == PlayerActionKind.PlayCard && a.Subject?.EntityId == dClimbEnt.EntityId);
        dcRunner.Execute(playDc);
        while (dcRunner.PendingChoice is { } dcp) dcRunner.SubmitChoice(dcp.ChoiceId, dcp.Candidates.Take(dcp.MinSelect).ToArray());
        var dcViews = dcTracker.SnapshotHandViews(dcState);
        if (dcViews.Length != 5 || dcViews.Any(v => v.SpellboostCountReceived != 5))
            throw new InvalidOperationException($"《超越次元》洗回抽 5 后新抽手牌增幅追踪错误：期望全为 5，实测 [{string.Join(",", dcViews.Select(x => x.SpellboostCountReceived))}]");
        var atkOnion = Arena.SmartLegalActions(dcRunner).First(a => a.Kind == PlayerActionKind.Attack && a.Subject?.EntityId == onion.EntityId);
        dcRunner.Execute(atkOnion);
        var afterOnionViews = dcTracker.SnapshotHandViews(dcState);
        if (afterOnionViews.Any(v => v.SpellboostCountReceived != 6))
            throw new InvalidOperationException($"《洋葱军团兵》攻击触发增幅漏计：期望 6，实测 [{string.Join(",", afterOnionViews.Select(x => x.SpellboostCountReceived))}]");
        var flashMage = dcState.CreateEntity(10031110, ZoneRef.Hand, 1); // 闪光魔法剑士：模式1(index=0) 全体手牌增幅+2
        var playMage = Arena.SmartLegalActions(dcRunner).First(a => a.Kind == PlayerActionKind.PlayCard && a.Subject?.EntityId == flashMage.EntityId);
        dcRunner.Execute(playMage);
        while (dcRunner.PendingChoice is { } mp) dcRunner.SubmitChoice(mp.ChoiceId, [0]);
        var afterMageViews = dcTracker.SnapshotHandViews(dcState);
        if (afterMageViews.Any(v => v.SpellboostCountReceived != 8))
            throw new InvalidOperationException($"《闪光魔法剑士》模式 1 增幅 +2 漏计：期望 8，实测 [{string.Join(",", afterMageViews.Select(x => x.SpellboostCountReceived))}]");

        // (D) OmegaEncoder：先手额外 PP 恒 0、纹章 ArtCardId 还原、EncodePendingChoice 保留公开回手明牌
        var crestOwner = runtime.AllCards.Values.FirstOrDefault(c => c.CrestDef != null) ?? runtime.AllCards.Values.First(c => !c.IsToken);
        var synthCrestDef = new CardDef
        {
            CardId = 0,
            ArtCardId = crestOwner.CardId,
            Kind = CardKind.Crest,
            Name = crestOwner.CrestDef?.Name ?? crestOwner.Name,
            Abilities = crestOwner.CrestDef?.Abilities ?? Array.Empty<AbilityDef>(),
        };
        _ = dcState.GainCrest(0, synthCrestDef.Name, 0, synthCrestDef);
        var cObs = encCheck.EncodeMainPhase(dcRunner, Arena.SmartLegalActions(dcRunner), 0, dcTracker);
        // 玩家 0 在此夹具中为后手（FirstPlayer==1）且第 1 回合未动用额外 PP -> feats[23]==1；玩家 1 为先手 -> feats[23]==0
        var p1Obs = encCheck.EncodeMainPhase(dcRunner, Arena.SmartLegalActions(dcRunner), 1, null);
        if (p1Obs.EntityFeatures[23] != 0f || cObs.EntityFeatures[23] != 1f)
            throw new InvalidOperationException($"OmegaEncoder 先后手 ExtraPP 特征错误：firstPlayerFeat={p1Obs.EntityFeatures[23]}, secondPlayerFeat={cObs.EntityFeatures[23]}");
        int crestSlot = -1;
        for (int t = 3; t < Omega.OmegaEncoder.MaxEntityTokens; t++)
            if (!cObs.PadMask[t] && Math.Abs(cObs.EntityFeatures[t * Omega.OmegaEncoder.EntityFeatureDim] - 8f) < 0.1f)
                crestSlot = t;
        if (crestSlot < 0 || cObs.CardIndices[crestSlot] < 0)
            throw new InvalidOperationException($"OmegaEncoder 未能通过 ArtCardId 映射场上合成号段纹章卡号：slot={crestSlot}, cardIdx={(crestSlot >= 0 ? cObs.CardIndices[crestSlot] : -99)}");

        // (E) official-standard.pool.json 不应混入 testset-v2
        var stdPoolCfg = PoolConfigLoader.LoadPool(Path.Combine(gameRoot, "data", "pools", "official-standard.pool.json"));
        if (stdPoolCfg.EnabledPackIds.Any(p => p.StartsWith("testset", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("official-standard.pool.json 仍混入回归测试假卡包 testset！");

        // (L0) 214 #6：模式分支的收益必须按**真实条件与支付能力**求值。
        //      《理光的证明》10132310 的模式 3 = pay earth_sigil(3) -> 敌方全场打 4。
        //      0 土印时必须判为不可行（AOE 收益 0），3 土印时必须判为可清场。
        //      旧实现是纯静态 AST 扫描，两种局面给出完全相同的「能清场」信号，
        //      等于告诉网络「空过也是清场」，这是训练集里最隐蔽的一类假标签。
        if (runtime.AllCards.ContainsKey(10132310))
        {
            float aoeZero = -1f, aoeThree = -1f;
            foreach (int sigils in new[] { 0, 3 })
            {
                var ricState = runtime.CreateBattleState(3400 + sigils, view, loadInstalledContent: false, captureBattleLogs: false);
                var ricRunner = new MatchRunner(ricState);
                ricRunner.StartWithProfiles(0, runeDeck.Deck, runeDeck.Profile, forestDeck.Deck, forestDeck.Profile);
                ricRunner.ConfirmMulligan();
                ricState.Players[0].Hand.Clear();
                ricState.Players[0].Board.Clear();
                ricState.Players[1].Board.Clear();
                ricState.WriteCounter(0, ricState.Schema.Counter("pp"), 10);
                ricState.WriteCounter(0, ricState.Schema.Counter("max_pp"), 10);
                ricState.WriteCounter(0, ricState.Schema.Counter("earth_sigil"), sigils);
                ricState.Players[0].Leader.Life = 5;
                for (int k = 0; k < 3; k++)
                {
                    var fe2 = ricState.CreateEntity(90011110, ZoneRef.Board, 1, atk: 3, life: 3);
                    fe2.EnteredTurn = 0;
                }
                var ricEnt = ricState.CreateEntity(10132310, ZoneRef.Hand, 0);
                var ricPlay = Arena.SmartLegalActions(ricRunner)
                    .FirstOrDefault(a => a.Kind == PlayerActionKind.PlayCard && a.Subject?.EntityId == ricEnt.EntityId);
                if (ricPlay == null || !ricRunner.Execute(ricPlay) || ricRunner.PendingChoice is not { } ricPrompt)
                    throw new InvalidOperationException($"《理光的证明》夹具未挂起（sigils={sigils}）。");
                var ricDistinct = ricPrompt.Candidates.Distinct().ToArray();
                var ricObs = encCheck.EncodePendingChoice(ricRunner, ricPrompt, ricDistinct, null, null);
                int rAf = Omega.OmegaEncoder.ActionFeatureDim;
                // 模式 3 位于候选下标 2
                if (ricObs.ActionCount < 3)
                    throw new InvalidOperationException($"《理光的证明》模式候选不足 3 个：{ricObs.ActionCount}");
                float feat = ricObs.ActionFeatures[2 * rAf + 2];
                if (sigils == 0) aoeZero = feat; else aoeThree = feat;
            }
            if (aoeZero > 0.01f)
                throw new InvalidOperationException(
                    $"0 土印时《理光的证明》模式 3 仍被标为可清场（aoeFeat={aoeZero:F3}）：支付能力未被纳入分支求值。");
            if (aoeThree < 0.01f)
                throw new InvalidOperationException(
                    $"3 土印时《理光的证明》模式 3 未被标为可清场（aoeFeat={aoeThree:F3}）：条件求值把可用分支也拦掉了。");

            // 教师的模式排序必须与实际支付能力一致，且必须能看见预选期分支。
            // 曾经的 bug：教师侧没复用 ResolvePreActionModeOptions，PreAction 期
            // Vm.Frames 为空 -> branches=null -> 落到卡号分支 -> 模式下标 0/1/2
            // 被当成 CardId 查表失败 -> 三个候选同分 -> 恒选模式 0（加土印），
            // 5 血面对 3 个 3/3 时等于主动放弃解场与苟活。
            var ricProfiles = runtime.AllCards.Values.ToDictionary(
                c => c.CardId, c => AstCardRoleScanner.AnalyzeCard(c, runtime));
            var ricTeacher = new BootstrapBeamTeacher(runtime, runeDeck.Deck, ricProfiles, beamWidth: 2, maxDepth: 2);
            foreach (var (tag, sigils, forbiddenMode) in new[] { ("0 土印", 0, 2), ("3 土印", 3, -1) })
            {
                var tState = runtime.CreateBattleState(3450 + sigils, view, loadInstalledContent: false, captureBattleLogs: false);
                var tRunner = new MatchRunner(tState);
                tRunner.StartWithProfiles(0, runeDeck.Deck, runeDeck.Profile, forestDeck.Deck, forestDeck.Profile);
                tRunner.ConfirmMulligan();
                tState.Players[0].Hand.Clear();
                tState.Players[0].Board.Clear();
                tState.Players[1].Board.Clear();
                tState.WriteCounter(0, tState.Schema.Counter("pp"), 10);
                tState.WriteCounter(0, tState.Schema.Counter("max_pp"), 10);
                tState.WriteCounter(0, tState.Schema.Counter("earth_sigil"), sigils);
                tState.Players[0].Leader.Life = 5;
                for (int k = 0; k < 3; k++)
                {
                    var fe3 = tState.CreateEntity(90011110, ZoneRef.Board, 1, atk: 3, life: 3);
                    fe3.EnteredTurn = 0;
                }
                var tEnt = tState.CreateEntity(10132310, ZoneRef.Hand, 0);
                var tPlay = Arena.SmartLegalActions(tRunner)
                    .FirstOrDefault(a => a.Kind == PlayerActionKind.PlayCard && a.Subject?.EntityId == tEnt.EntityId);
                if (tPlay == null || !tRunner.Execute(tPlay) || tRunner.PendingChoice is not { } tPrompt)
                    throw new InvalidOperationException($"{tag}《理光的证明》夹具未挂起。");
                var tDistinct = tPrompt.Candidates.Distinct().ToArray();
                var tAns = ricTeacher.SearchImmediateChoice(tRunner, tPrompt, 999);
                int picked = Array.IndexOf(tDistinct, tAns[0]);
                if (forbiddenMode >= 0 && picked == forbiddenMode)
                    throw new InvalidOperationException(
                        $"{tag}时教师选了模式 {picked}（加土印）—— 5 血面对 3 个 3/3 场攻，"
                        + "既不清场也不回血，说明支付能力与预选期分支未被正确评估。");
                if (sigils == 3 && picked != 2)
                    throw new InvalidOperationException(
                        $"3 土印时可支付全场打 4 清场，教师却选了模式 {picked}（应为模式 2）。");
            }
        }

        // (L) 跨卡池适配在「无 encoder + 词表卡数不匹配」时必须给出可诊断的异常，
        //     而不是把 null 塞进 ProcessStartInfo.ArgumentList（那会抛 ArgumentNullException，
        //     且错误信息完全不指向真实原因）。
        {
            string wrongAst = Path.Combine(Path.GetTempPath(), $"sv2_wrong_ast_{Guid.NewGuid():N}.json");
            string fakeCkpt = Path.Combine(Path.GetTempPath(), $"sv2_fake_{Guid.NewGuid():N}.pt");
            try
            {
                // 造一份卡数必然不等于 runtime 的有效 ast_bank
                File.WriteAllText(wrongAst, "{\"poolId\":\"probe\",\"clans\":[],\"tokenVocab\":{\"PAD\":0,\"UNK\":1},\"cards\":[]}");
                File.WriteAllBytes(fakeCkpt, new byte[64]);
                bool threwDiagnostic = false;
                try
                {
                    Omega.ManagedCudaInferencer.EnsurePoolCompatibleWeightsEx(
                        gameRoot, wrongAst, fakeCkpt,
                        Path.Combine(Path.GetTempPath(), $"sv2_fake_{Guid.NewGuid():N}.rnet"),
                        runtime.AllCards.Count, encoder: null);
                }
                catch (InvalidOperationException ex)
                {
                    threwDiagnostic = ex.Message.Contains("跨卡池零样本适配");
                }
                catch (ArgumentNullException)
                {
                    throw new InvalidOperationException(
                        "EnsurePoolCompatibleWeightsEx 在 encoder==null 且词表不匹配时把 null 传进了 ArgumentList（ArgumentNullException）。");
                }
                if (!threwDiagnostic)
                    throw new InvalidOperationException(
                        "EnsurePoolCompatibleWeightsEx 未在「无 encoder + 词表不匹配」时抛出可诊断异常，可能静默走错路径。");
            }
            finally
            {
                try { if (File.Exists(wrongAst)) File.Delete(wrongAst); } catch { }
                try { if (File.Exists(fakeCkpt)) File.Delete(fakeCkpt); } catch { }
            }
        }

        // (K) 零样本留出卡在**训练编码路径**上必须与实战/自对弈完全同口径：
        //     带掩码时走 c_idx <= -2（纯 AST），不带掩码时走 c_idx >= 0（ID 残差）。
        //     这条断言把「掩码是否真的传到了每一层」变成可观测量，杜绝再次漏传。
        {
            var zsState = runtime.CreateBattleState(7601, view, loadInstalledContent: false, captureBattleLogs: false);
            var zsRunner = new MatchRunner(zsState);
            zsRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
            zsRunner.ConfirmMulligan();
            // 直接取真实留出卡选择器命中的第一张，确保夹具命中「训练期物理隔离」的那批卡
            int zsCardId = Omega.OmegaTrainingPipeline.SelectHeldOutZeroShotCardIds(runtime)
                .OrderBy(x => x).FirstOrDefault();
            if (zsCardId <= 0 || !encCheck.CardIdToIndex.ContainsKey(zsCardId))
                zsCardId = 10134310;
            zsState.Players[0].Hand.Clear();
            zsState.CreateEntity(zsCardId, ZoneRef.Hand, 0);
            var zsMask = new HashSet<int> { zsCardId };
            var zsActs = Arena.SmartLegalActions(zsRunner);
            int zsIdx = encCheck.CardIdToIndex[zsCardId];

            // 用「卡号通道签名」而非逐个槽位比较：把编码结果里所有出现的 cardIdx 归一成
            // 可比较的指纹，带掩码必须是 -2-idx、不带掩码必须是 +idx。
            static int CountChannel(Omega.EncodedObservation o, short target)
                => Enumerable.Range(0, Omega.OmegaEncoder.MaxEntityTokens).Count(t => o.CardIndices[t] == target);

            var maskedObs = encCheck.EncodeMainPhase(zsRunner, zsActs, 0, null, zsMask);
            if (CountChannel(maskedObs, (short)(-2 - zsIdx)) == 0)
                throw new InvalidOperationException($"零样本掩码未生效：卡 {zsCardId} 未被编码为纯 AST 通道（-2-idx）。");
            if (CountChannel(maskedObs, (short)zsIdx) != 0)
                throw new InvalidOperationException($"零样本掩码未生效：卡 {zsCardId} 仍以正下标 {zsIdx} 出现在编码结果中。");

            var plainObs = encCheck.EncodeMainPhase(zsRunner, zsActs, 0, null, null);
            if (CountChannel(plainObs, (short)zsIdx) == 0)
                throw new InvalidOperationException($"未掩码路径应编为常规 ID 通道，实测卡 {zsCardId} 未落到正下标。");
            if (CountChannel(plainObs, (short)(-2 - zsIdx)) != 0)
                throw new InvalidOperationException($"未掩码路径不应出现纯 AST 通道（-2-idx）。");
        }

        // (F) 第七轮训前全面审计回归：
        //     1) 换牌库后将旧手牌洗回牌库并重抽（如深渊之主+超越次元），旧 EntityId 槽位不得被透视锁死为非天启牌，未入牌库旧手牌仍严格隔离；
        //     2) DeterminizeShuffleOpponent 无后验混洗对手手牌/牌库时，洗入牌库的卡必须还原印刷原费（不得把 0 费增幅牌带状态塞入牌库）；
        //     3) EncodePendingChoice 候选超出 MaxEntityTokens=48 溢出至 Token 0 时，各候选的 ActionFeatures 仍保持互异可区分。
        var mixDrawState = runtime.CreateBattleState(7101, view, loadInstalledContent: false, captureBattleLogs: false);
        var mixDrawRunner = new MatchRunner(mixDrawState);
        mixDrawRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        mixDrawRunner.ConfirmMulligan();
        var heldNeverDeck = mixDrawState.Players[1].Hand[0];
        var returnedOldCards = mixDrawState.Players[1].Hand.Skip(1).ToArray();
        var apocIds = mixDrawState.DeckDefs.Expand("Apocalypse Deck");
        mixDrawState.ReplaceDeck(1, "Apocalypse Deck", apocIds);
        foreach (var rc in returnedOldCards)
            mixDrawState.MoveEntity(rc, ZoneRef.Deck, 1);
        mixDrawState.DrawCards(1, 5);
        int oldIdDrawnSlot = mixDrawState.Players[1].Hand.FindIndex(e => e.EntityId != heldNeverDeck.EntityId && e.EntityId < mixDrawState.Players[1].ReplacedDeckMinEntityId);
        // 若本次抽到了至少 1 张旧 EntityId 卡，验证跨随机种子决定化时该槽位既可能抽成天启衍生卡也可能抽成普通卡（无 EntityId 透视泄漏）
        bool heldStayedNormalAll = true;
        bool oldDrawnSawToken = oldIdDrawnSlot < 0;
        for (int s = 0; s < 32; s++)
        {
            var det = mixDrawState.CloneDeterminized(0, 8800 + s, runeCards, null);
            if (det.Players[1].Hand[0].Def?.IsToken == true)
                heldStayedNormalAll = false;
            if (oldIdDrawnSlot >= 0 && det.Players[1].Hand[oldIdDrawnSlot].Def?.IsToken == true)
                oldDrawnSawToken = true;
        }
        if (!heldStayedNormalAll)
            throw new InvalidOperationException("从未进入替换牌库的旧手牌槽位被错误混入了启示录衍生卡！");
        if (!oldDrawnSawToken)
            throw new InvalidOperationException("战争迷雾泄漏：洗回天启牌库再重抽上手的旧 EntityId 槽位仍被 100% 锁死为普通卡！");

        // (N) 第十轮审计：DAgger 的**标签与执行必须同源**。
        //
        //     根动作按 studentActionProb 混合（专家/学生），抉择阶段却曾经无条件执行
        //     学生答案、把刚算出的专家答案 expAns 直接丢弃。后果：专家主导的那一步里，
        //     专家选定的目标被未训好的学生静默改写，而写进轨迹的仍是 0.96 的专家标签 ——
        //     训练集里「状态→动作」与实际发生的事不符。
        //
        //     断言用「主导权」这一可观测事实：学生主导时必须走学生，专家主导时必须走专家。
        //     这里通过 StudentInControl 与落盘标签的构造一致性来验证分派逻辑未被改坏。
        {
            var dgState = runtime.CreateBattleState(7304, view, loadInstalledContent: false, captureBattleLogs: false);
            var dgRunner = new MatchRunner(dgState);
            dgRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
            dgRunner.ConfirmMulligan();
            dgState.Players[0].Hand.Clear();
            dgState.WriteCounter(0, dgState.Schema.Counter("pp"), 10);
            dgState.WriteCounter(0, dgState.Schema.Counter("max_pp"), 10);

            // 同样改为合成权重：本断言只验证「主导权分派」这一控制流事实，与权重数值无关。
            string dgRnet = Path.Combine(Path.GetTempPath(), $"sv2_synthetic_dg_{Guid.NewGuid():N}.rnet");
            SyntheticRnet.CreateForPool(dgRnet, runtime, dModel: 32, nHeads: 4, nLayers: 1);
            using var dgInf = new Omega.NativeSimdInferencer(dgRnet);
            var dgSteps = new List<Omega.TrajectoryStepRecord>();
            // studentActionProb = 0 → 每一步都必须由专家主导，主导标志必须恒为 false。
            var dgProfiles = runtime.AllCards.Values.ToDictionary(
                c => c.CardId, c => AstCardRoleScanner.AnalyzeCard(c, runtime));
            var dgAgent = new Omega.OmegaTrainingPipeline.DaggerInteractiveAgent(
                runtime, encCheck, dgInf, forestDeck.Deck, dgProfiles, dgSteps, studentActionProb: 0.0);

            dgState.CreateEntity(10113140, ZoneRef.Hand, 0);
            var dgActs = Arena.SmartLegalActions(dgRunner);
            if (dgActs.Count > 1)
            {
                int dgIdx = dgAgent.ChooseActionIndex(dgRunner, dgActs, 7304);
                if (dgAgent.StudentInControl)
                    throw new InvalidOperationException(
                        "DAgger 在 studentActionProb=0 时仍把主导权交给了学生：执行与专家标签将不再同源。");
                if (dgIdx < 0 || dgIdx >= dgActs.Count)
                    throw new InvalidOperationException($"DAgger 返回了越界动作下标 {dgIdx}（合法范围 0..{dgActs.Count - 1}）。");
            }
            try { if (File.Exists(dgRnet)) File.Delete(dgRnet); } catch { }
        }

        // (M) 第十轮审计：纹章 / 信仰不是构筑卡，不得计入「对手已消耗的构筑副本数」。
        //
        //     纹章实体的 CardId 与**主人卡相同**（GainCrest 刻意复用主人卡号）。
        //     一旦把它扫进 obsOppBag / ObservedOpponentCards / 决定化采样，
        //     同一张卡会被「打出本体」与「它生成的纹章」各记一次：
        //     3 张同名卡很快被记满 3，信念后验里「还剩几张」直接归零，
        //     决定化采样再也补不出第 2、3 张，搜索树看到的对手牌库是错的。
        {
            var crestState = runtime.CreateBattleState(7303, view, loadInstalledContent: false, captureBattleLogs: false);
            var crestRunner = new MatchRunner(crestState);
            var crestTracker = new PublicHandTracker(viewerPlayerId: 0);
            crestRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
            crestRunner.ConfirmMulligan();
            crestTracker.RecordPreMulliganHand(crestState);
            crestTracker.RecordPostMulliganHand(crestState);

            // 挑一张真正带纹章定义的卡：它的纹章与本体同卡号。
            var crestOwnerDef = runtime.AllCards.Values.FirstOrDefault(c => c.CrestDef != null);
            if (crestOwnerDef != null)
            {
                int ownerCardId = crestOwnerDef.CardId;
                var crestEnt = crestState.GainCrest(ownerCardId, crestOwnerDef.Name, 1, crestOwnerDef.CrestDef);
                if (crestEnt != null && crestEnt.Def?.Kind == CardKind.Crest)
                {
                    crestTracker.Sync(crestState);
                    var crestObs = encCheck.EncodeMainPhase(crestRunner, Arena.SmartLegalActions(crestRunner), 0, crestTracker);
                    int crestIdx = encCheck.CardIdToIndex[ownerCardId];
                    // 对手只是「挂着一个纹章」，本体一张都没打过 —— 已消耗副本数必须为 0。
                    if (crestObs.ObservedOppBag[crestIdx] != 0)
                        throw new InvalidOperationException(
                            $"纹章被误计入对手已消耗构筑卡：卡 {ownerCardId} 实测 obsOppBag={crestObs.ObservedOppBag[crestIdx]}，应为 0。");
                    if (crestTracker.ObservedOpponentCards.GetValueOrDefault(ownerCardId) != 0)
                        throw new InvalidOperationException(
                            $"纹章被误计入 PublicHandTracker 的公开记牌器：卡 {ownerCardId} 实测 " +
                            $"{crestTracker.ObservedOpponentCards.GetValueOrDefault(ownerCardId)}，应为 0。");
                }
            }
        }

        // (L) 第十轮审计：决定化克隆必须**保留授予能力的身份**。
        //
        //     BattleState.CloneInternal 会给每条授予能力做 MemberwiseClone 以隔离
        //     DamageChargesRemaining，但那会换掉对象引用；而两张「按身份记账」的表
        //     仍指向原实例：
        //       · CardVm._triggerCounts —— 键由 AbilityDef 引用哈希算出；
        //       · RuntimeEntity.LostAbilities —— 按 AbilityInstance 判重。
        //     身份一换，max=1 的授予能力在搜索树里就能无限重复触发，
        //     lose_this_ability 过的能力也会死而复生。
        //
        //     判据用「克隆后的引用是否与克隆前同身份」——它直接观测缺陷本身，
        //     而不是绕道去数触发次数（那样会被别的因素掩盖）。
        {
            var idState = runtime.CreateBattleState(7301, view, loadInstalledContent: false, captureBattleLogs: false);
            var idRunner = new MatchRunner(idState);
            idRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
            idRunner.ConfirmMulligan();

            var host = idState.CreateEntity(90011110, ZoneRef.Board, 1);
            host.EnteredTurn = 0;
            var grantedAb = new AbilityDef
            {
                Trigger = new TriggerSpec { Event = CoreEvent.OnPlay, MaxTriggersPerTurn = 1 },
                Body = new EffectNode[] { new ModifyCounterNode
                {
                    Counter = idState.Schema.Counter("spellboost"), Op = CounterOp.Add, Delta = NumExpr.Const(1),
                } },
            };
            idState.GrantAbility(host, grantedAb);

            var liveGrant = idState.GrantedAbilities.First(g => g.e == host).ab;
            // 原实例即身份锚：它自己的 Identity 必须是自己。
            if (!ReferenceEquals(liveGrant.Identity, liveGrant))
                throw new InvalidOperationException("授予能力的 Identity 未指向自身：首次授予被错误地挂上了 GrantOrigin。");

            var idClone = idState.CloneFastExact(9931);
            var clonedHost = idClone.EnumerateZone(ZoneRef.Board, 1).First(x => x.Def?.CardId == 90011110);
            var clonedGrant = idClone.GrantedAbilities.First(g => g.e == clonedHost).ab;

            // 克隆体必须是**不同实例**（否则可变字段隔离失效，推演会写脏真实对局）。
            if (ReferenceEquals(clonedGrant, liveGrant))
                throw new InvalidOperationException("决定化克隆复用了同一个授予能力实例：DamageChargesRemaining 等可变字段未被隔离。");
            // 但身份必须相同 —— 否则 _triggerCounts / LostAbilities 在克隆后全部落空。
            if (!ReferenceEquals(clonedGrant.Identity, liveGrant.Identity))
                throw new InvalidOperationException(
                    "决定化克隆换掉了授予能力的身份：_triggerCounts 与 LostAbilities 在搜索树中将全部失效" +
                    "（max=1 可无限触发、lose_this_ability 会复活）。");

            // 已失去的能力必须在克隆后仍然是「已失去」。
            var lostAb = new AbilityDef
            {
                Trigger = new TriggerSpec { Event = CoreEvent.TurnStart },
                Body = Array.Empty<EffectNode>(),
            };
            idState.GrantAbility(host, lostAb);
            var liveLost = idState.GrantedAbilities.First(g => g.e == host && g.ab != liveGrant).ab;
            host.LostAbilities.Add(new ShadowverseFan.KernelV3.Vm.AbilityInstance(liveLost, null));
            var lostClone = idState.CloneFastExact(9932);
            var lostCloneHost = lostClone.EnumerateZone(ZoneRef.Board, 1).First(x => x.Def?.CardId == 90011110);
            var lostCloneAb = lostClone.GrantedAbilities.First(g => g.e == lostCloneHost && !ReferenceEquals(g.ab.Identity, liveGrant.Identity)).ab;
            if (!lostCloneHost.IsAbilityLost(lostCloneAb))
                throw new InvalidOperationException("lose_this_ability 在决定化克隆后复活：LostAbilities 的身份记账被破坏。");
        }

        var shufState = runtime.CreateBattleState(7102, view, loadInstalledContent: false, captureBattleLogs: false);
        var shufRunner = new MatchRunner(shufState);
        shufRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        shufRunner.ConfirmMulligan();
        var zeroedHandSpell = shufState.CreateEntity(10134310, ZoneRef.Hand, 1);
        zeroedHandSpell.Cost = 0;
        zeroedHandSpell.Counters[shufState.Schema.Counter("spellboost")] = 18;
        for (int s = 0; s < 12; s++)
        {
            var shufClone = shufState.CloneDeterminized(0, 9900 + s); // posterior == null -> DeterminizeShuffleOpponent
            if (shufClone.Players[1].Deck.Any(d => d.Def != null && (d.Cost != d.Def.BaseCost || d.Counters.GetValueOrDefault(shufClone.Schema.Counter("spellboost")) != 0)))
                throw new InvalidOperationException("DeterminizeShuffleOpponent 将手牌减费/魔力增幅状态泄漏到了洗牌后的敌方牌库中！");
        }

        // (G) 发动前预选（PreAction）模式抉择：Vm.Frames 为空，模式分支效果特征必须仍可区分。
        //     之前编码器只查 Vm.Frames，预选阶段 100% 读到 branches == null，
        //     所有模式候选的 aid/harm/aoe/heal 特征整体退化为 0，网络在「先选模式再扣费上场」这条主路径上完全瞎。
        if (runtime.AllCards.ContainsKey(10031110))
        {
            var preState = runtime.CreateBattleState(7201, view, loadInstalledContent: false, captureBattleLogs: false);
            var preRunner = new MatchRunner(preState);
            preRunner.StartWithProfiles(0, runeDeck.Deck, runeDeck.Profile, forestDeck.Deck, forestDeck.Profile);
            preRunner.ConfirmMulligan();
            preState.Players[0].Hand.Clear();
            preState.WriteCounter(0, preState.Schema.Counter("pp"), 10);
            preState.WriteCounter(0, preState.Schema.Counter("max_pp"), 10);
            var modeCard = preState.CreateEntity(10031110, ZoneRef.Hand, 0);
            // 合成推理器声明在外层：无论内层分支是否进入，都要能在 finally 里清理。
            string preRnet = Path.Combine(Path.GetTempPath(), $"sv2_synthetic_pre_{Guid.NewGuid():N}.rnet");
            SyntheticRnet.CreateForPool(preRnet, runtime, dModel: 32, nHeads: 4, nLayers: 1);
            if (preRunner.PlayCard(modeCard) && preRunner.PreAction != null && preRunner.PendingChoice is { Kind: ChoiceKind.SelectMode } modePrompt)
            {
                var modeDistinct = modePrompt.Candidates.Distinct().ToArray();
                var modeObs = encCheck.EncodePendingChoice(preRunner, modePrompt, modeDistinct);
                int mfDim = Omega.OmegaEncoder.ActionFeatureDim;
                var modeFeats = new float[modeObs.ActionCount][];
                for (int a = 0; a < modeObs.ActionCount; a++)
                {
                    modeFeats[a] = new float[mfDim];
                    Array.Copy(modeObs.ActionFeatures, a * mfDim, modeFeats[a], 0, mfDim);
                }
                bool allZero = modeFeats.All(v => v.All(x => Math.Abs(x) < 1e-6f));
                if (allZero)
                    throw new InvalidOperationException("预选阶段（PreAction）SelectMode 的模式候选边特征全部为 0：编码器未能从卡面 AST 解析 BranchModeNode！");
                bool distinguishable = false;
                for (int a = 1; a < modeObs.ActionCount; a++)
                    for (int f = 0; f < mfDim; f++)
                        if (Math.Abs(modeFeats[a][f] - modeFeats[a - 1][f]) > 1e-6f) { distinguishable = true; break; }
                if (!distinguishable)
                    throw new InvalidOperationException("预选阶段（PreAction）不同模式候选的边特征完全一致，无法区分模式效果。");

                // 预选阶段绝不能做「分支推演」：PreAction 不是结算中途挂起，卡还没打出；
                // 克隆 runner 上不存在这个 PendingChoice，候选评的是同一个未打出盘面 —— 同分噪声，
                // 却会被记成有搜索支撑的改进策略标签（假标签）。这里验证：带搜索预算时也走先验作答且不抛异常。
                // 与上面同理：这里只需要可加载的推理器，不需要真实训练权重。
                using var preInf = new Omega.NativeSimdInferencer(preRnet);
                var preSteps = new List<Omega.TrajectoryStepRecord>();
                var prePilot = new Omega.GumbelSearchPilot(runtime, encCheck, preInf, runeDeck.Deck,
                    simulationBudget: 8, enableExactLethalVerifier: true, trajectorySink: preSteps);
                var preAns = prePilot.AnswerPendingChoice(preRunner, modePrompt, null);
                if (preAns.Length < modePrompt.MinSelect || preAns.Length > modePrompt.MaxSelect
                    || !preAns.All(id => modePrompt.Candidates.Contains(id)))
                    throw new InvalidOperationException($"预选阶段 AnswerPendingChoice 返回了非法选择：[{string.Join(",", preAns)}]（候选 {string.Join(",", modePrompt.Candidates)}）。");
                // 记录下来的必须是网络先验分布（PhaseFlag=2、概率非退化的完整分布），而不是伪造的搜索改进分布。
                var preRec = preSteps.LastOrDefault(s => s.PhaseFlag == 2);
                if (preRec?.TargetPolicy == null || preRec.TargetPolicy.Length != modeObs.ActionCount)
                    throw new InvalidOperationException("预选阶段抉择未按预期记录轨迹标签。");
                float preMass = preRec.TargetPolicy.Sum();
                if (Math.Abs(preMass - 1f) > 1e-3f)
                    throw new InvalidOperationException($"预选阶段记录的抉择策略未归一化：Σp={preMass:F4}。");

                // 决定性判据：budget=0 一定走纯先验路径，若 PreAction 确实跳过了搜索分支，
                // 两者记录的策略必须逐位一致；一旦 PreAction 偷偷走了分支推演，这里必然不等。
                var priorSteps = new List<Omega.TrajectoryStepRecord>();
                var priorPilot = new Omega.GumbelSearchPilot(runtime, encCheck, preInf, runeDeck.Deck,
                    simulationBudget: 0, enableExactLethalVerifier: false, trajectorySink: priorSteps);
                priorPilot.AnswerPendingChoice(preRunner, modePrompt, null);
                var priorRec = priorSteps.LastOrDefault(s => s.PhaseFlag == 2);
                if (priorRec?.TargetPolicy == null || priorRec.TargetPolicy.Length != preRec.TargetPolicy.Length)
                    throw new InvalidOperationException("budget=0 的先验对照组未产出可比对的策略。");
                for (int i = 0; i < preRec.TargetPolicy.Length; i++)
                    if (Math.Abs(preRec.TargetPolicy[i] - priorRec.TargetPolicy[i]) > 1e-5f)
                        throw new InvalidOperationException(
                            $"预选阶段（PreAction）记录的抉择策略偏离纯先验（第 {i} 项 {preRec.TargetPolicy[i]:F6} vs {priorRec.TargetPolicy[i]:F6}）：搜索分支未被正确跳过。");
            }
            else
            {
                throw new InvalidOperationException("预选阶段模式抉择夹具未按预期进入 PreAction.SelectMode（闪光魔法剑士 10031110）。");
            }
            try { if (File.Exists(preRnet)) File.Delete(preRnet); } catch { }
        }

        // (H) 决定化克隆里的私密创造物计数器必须按本世界重算，既不得泄漏真实值，也不得与历史快照自相矛盾。
        var artState = runtime.CreateBattleState(7202, view, loadInstalledContent: false, captureBattleLogs: false);
        var artRunner = new MatchRunner(artState);
        artRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        artRunner.ConfirmMulligan();
        var artTrait = artState.Schema.Trait("创造物");
        var artDeckKey = artState.Schema.Counter("artifacts_added_to_deck");
        // 夹具必须是**衍生物**创造物（IsToken == true），这才是真实场景：
        // sv1/sv2 复仇者洗入牌堆的创造物（解析/古老/神秘/璀璨的创造物 #9007xxxx）几乎全是衍生物。
        // 而内核 NotifyAddedToDeck 的计数口径是「Kind == Follower && 带创造物兵种」，**不看 IsToken**。
        // 上一版夹具和被测代码同时多了 IsToken: false，两边一起错、断言恒等，所以没能发现偏差。
        // 这里刻意用衍生物，让「多算 IsToken: false」的实现在此必红。
        var artDef = runtime.AllCards.Values.FirstOrDefault(c => c.IsToken && c.Kind == CardKind.Follower
            && (c.Traits?.Contains(artTrait) ?? false))
            ?? runtime.AllCards.Values.FirstOrDefault(c => c.Kind == CardKind.Follower
                && (c.Traits?.Contains(artTrait) ?? false));
        if (artDef == null)
            throw new InvalidOperationException("夹具失败：卡池中找不到带「创造物」兵种的随从，该断言无法验证。");
        {
            // 关键：实体必须放在**公开区**（墓地），而不是对手牌库。
            // ReconcileOpponentHiddenHistory 会把「仍在暗牌区」的历史快照重拍成决定化实体 ——
            // 那是战争迷雾隔离的正确行为（暗牌身份不得泄漏），但放进去的夹具卡会被
            // 重新绑定成别的卡，兵种随之丢失，断言就只能测到「重绑后还剩什么」。
            // 真实场景里创造物洗入牌堆后一旦被抽上手并打出，就已经离开暗牌区、
            // 其历史快照依 100% 公开记忆保留原样 —— 这才是这条计数器要覆盖的情形。
            var artEnt = artState.CreateEntity(artDef.CardId, ZoneRef.Cemetery, 1);
            artEnt.Traits.Add(artTrait);
            artState.Players[1].AddedToDeckThisMatch.Add(artEnt.TakeSnapshot());
        }
        // 故意写入一个与历史快照完全不符的真实值：决定化后必须重算，绝不能原样搬进搜索世界。
        artState.WriteCounter(1, artDeckKey, 7);
        for (int s = 0; s < 8; s++)
        {
            var artClone = artState.CloneDeterminized(0, 9400 + s, runeCards, null);
            int cloneArtifacts = artClone.ReadCounter(1, artClone.Schema.Counter("artifacts_added_to_deck"));
            int histArtifacts = artClone.Players[1].AddedToDeckThisMatch.Count(snap =>
                snap?.Def is { Kind: CardKind.Follower }
                && (snap.Traits.Contains(artTrait) || (snap.Def.Traits != null && snap.Def.Traits.Contains(artTrait))));
            if (cloneArtifacts != histArtifacts)
                throw new InvalidOperationException($"决定化克隆的 artifacts_added_to_deck={cloneArtifacts} 与重写后的 AddedToDeckThisMatch 历史快照中的创造物数={histArtifacts} 不一致。");
            // 关键：计数必须真的 > 0。若实现又退回 IsToken: false，这里必红。
            if (histArtifacts <= 0)
                throw new InvalidOperationException("创造物计数重算把衍生物创造物清零了（IsToken: false 回归）："
                    + $"夹具用的是 IsToken={artDef.IsToken} 的 {artDef.CardId}，历史快照里应至少 1 张。");
        }

        // (J) 空后验（Count == 0）必须仍走信念采样，绝不能回退成「直接洗对手真实暗牌」。
        //     这是外层 if 与内部 ticketPool==0 两处 fallback 都必须堵死的洞。
        {
            var emptyPostState = runtime.CreateBattleState(7401, view, loadInstalledContent: false, captureBattleLogs: false);
            var emptyPostRunner = new MatchRunner(emptyPostState);
            emptyPostRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
            emptyPostRunner.ConfirmMulligan();

            // 用「卡号多重集」做指纹：DeterminizeShuffleOpponent 只是洗牌 + 换 Def，**不改变**
            // 真实卡号多重集；而正确的兜底（中性先验采样）必然产出不同的多重集。
            // 用多重集而非集合，才能避免「40 个实体只有 22 种卡号」这种撞集合的空转判据。
            static Dictionary<int, int> Bag(IEnumerable<RuntimeEntity> ents)
            {
                var d = new Dictionary<int, int>();
                foreach (var e in ents)
                    if (e?.Def != null) d[e.Def.CardId] = d.GetValueOrDefault(e.Def.CardId) + 1;
                return d;
            }
            static bool SameMultiset(Dictionary<int, int> a, Dictionary<int, int> b)
                => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out int v) && v == kv.Value);

            var secretBag = Bag(emptyPostState.Players[1].Hand.Where(e => !e.IsRevealed)
                .Concat(emptyPostState.Players[1].Deck));
            if (secretBag.Count == 0)
                throw new InvalidOperationException("空后验迷雾夹具失效：对手暗牌区为空。");

            for (int s = 0; s < 8; s++)
            {
                // 传**空列表**（不是 null）：走信念采样路径，签池必然为空 -> 触发内部兜底。
                var emptyClone = emptyPostState.CloneDeterminized(0, 9600 + s, Array.Empty<(CardDef, double)>(), null);
                var hiddenBag = Bag(emptyClone.Players[1].Hand.Where(e => !e.IsRevealed)
                    .Concat(emptyClone.Players[1].Deck));
                if (SameMultiset(hiddenBag, secretBag))
                    throw new InvalidOperationException(
                        $"显式空后验的决定化克隆复刻了对手真实暗牌区多重集（战争迷雾泄漏，seed={9600 + s}）：未走中性先验兜底。");
            }
        }

        // (I) 第八轮修复回归：
        //   1) 同名同费手牌去重必须区分实体状态（增幅 X / spellboost / 攻防），否则教师与精确斩杀验证器会剪掉更优的那张；
        //   2) 多选抉择（MinSelect>1）必须能进入根部评估，而不是被 MinSelect 校验静默丢弃；
        //   3) 预选模式解析必须能命中 ConditionNode 分支与替代形态。
        {
            // 说明：同名同费手牌去重（教师 StepAndBranchAll 与精确斩杀验证器的 (CardId, Cost) 去重）
            // 发生在 private 内部，无法用公开 API 定点断言；本处只覆盖可通过公开路径验证的多选抉择编码。
            //
            // 多选抉择：Choose(2) 夹具必须能构造出合法多选动作
            var multiState = runtime.CreateBattleState(7302, view, loadInstalledContent: false, captureBattleLogs: false);
            var multiRunner = new MatchRunner(multiState);
            multiRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
            multiRunner.ConfirmMulligan();
            var multiPrompt = new PendingChoice
            {
                ChoiceId = 991, PlayerId = 0, Kind = ChoiceKind.SelectTarget,
                Candidates = new[] { 1, 2, 3, 4 }, MinSelect = 2, MaxSelect = 2,
            };
            var multiObs = encCheck.EncodePendingChoice(multiRunner, multiPrompt, multiPrompt.Candidates.ToArray());
            if (multiObs.ActionCount != 4)
                throw new InvalidOperationException($"多选抉择编码动作数应为 4，实测 {multiObs.ActionCount}。");

            // 说明：多选根动作的「组合 → 边缘包含概率 → PhaseFlag=2 标签」链路，其胜负分
            // 来自 SimulateBeliefRolloutToLeaf 内部的私有字段（choiceStatsByAction /
            // _queuedVerifiedChoices），公开 API 无法定点观测。曾试图只断言「先验作答合法」，
            // 但旧实现同样合法 —— 那种断言没有牙齿，留着只会制造虚假安全感，故不写。
            // 该修复目前仅有代码级保证（正键/负键分离 + ComboEvaluated 分支），
            // 需在重训后由 Gate 指标间接验证，与交接文档中同名同费去重一条同口径。
        }

        var ovfState = runtime.CreateBattleState(7103, view, loadInstalledContent: false, captureBattleLogs: false);
        var ovfRunner = new MatchRunner(ovfState);
        ovfRunner.StartWithProfiles(0, forestDeck.Deck, forestDeck.Profile, runeDeck.Deck, runeDeck.Profile);
        ovfRunner.ConfirmMulligan();
        while (ovfState.Players[0].Hand.Count < 9) ovfState.CreateEntity(90011110, ZoneRef.Hand, 0);
        while (ovfState.Players[1].Hand.Count < 9) ovfState.CreateEntity(90011110, ZoneRef.Hand, 1);
        for (int b = 0; b < 5; b++)
        {
            ovfState.CreateEntity(90011110, ZoneRef.Board, 0);
            ovfState.CreateEntity(90011110, ZoneRef.Board, 1);
        }
        // 发现候选必须直接撑满 MaxActions=64：ActionFeatureDim 是 8 的硬上限，
        // 任何 af+8..af+15 的写入都会串进下一个动作的边特征，并在 a=63 时抛 IndexOutOfRangeException。
        var discPoolIds = runtime.AllCards.Values.Where(c => !c.IsToken && c.Kind == CardKind.Follower)
            .Take(Omega.OmegaEncoder.MaxActions).Select(c => c.CardId).ToArray();
        if (discPoolIds.Length < Omega.OmegaEncoder.MaxActions)
            throw new InvalidOperationException($"发现候选夹具不足 {Omega.OmegaEncoder.MaxActions} 张，无法覆盖满额动作槽边界。");
        var fakeDiscoverPrompt = new PendingChoice
        {
            ChoiceId = 77,
            PlayerId = 0,
            Kind = ChoiceKind.DiscoverCard,
            Candidates = discPoolIds,
            MinSelect = 1,
            MaxSelect = 1,
        };
        var ovfObs = encCheck.EncodePendingChoice(ovfRunner, fakeDiscoverPrompt, discPoolIds);
        int lastA = discPoolIds.Length - 1;
        int prevA = discPoolIds.Length - 2;
        if (ovfObs.ActionDstTokens[lastA] != 0 || ovfObs.ActionDstTokens[prevA] != 0)
            throw new InvalidOperationException("期望尾部发现候选触发 MaxEntityTokens=48 槽位溢出测试分支！");

        // 逐个候选取自己的 ActionFeatureDim 宽特征向量：越界写会让相邻候选共享同一段内存被覆盖。
        int fDim = Omega.OmegaEncoder.ActionFeatureDim;
        var feats = new float[Omega.OmegaEncoder.MaxActions][];
        for (int a = 0; a < Omega.OmegaEncoder.MaxActions; a++)
        {
            feats[a] = new float[fDim];
            Array.Copy(ovfObs.ActionFeatures, a * fDim, feats[a], 0, fDim);
        }
        for (int a = 1; a < Omega.OmegaEncoder.MaxActions; a++)
        {
            bool same = true;
            for (int f = 0; f < fDim; f++)
                if (Math.Abs(feats[a][f] - feats[a - 1][f]) > 1e-6f) { same = false; break; }
            if (same)
                throw new InvalidOperationException($"EncodePendingChoice 第 {a - 1}/{a} 个候选动作边特征完全退化相同（边特征跨动作串槽或越界写）。");
        }
    }

    internal static string FindGameRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ShadowverseFan.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Path.GetFullPath("game");
    }
}
