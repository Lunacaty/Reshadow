using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>
/// V2.1 纯在线策略轨迹步记录（OTRAJ005）：
///   - 严格记录真实采样动作 chosen_local、行为策略 old_logp、旧价值 old_v、是否真实在线策略行；
///   - 新增 AuxValidMask（逐维有效位）、StepIndex、DecisionId、PageIndex、PageCount，支持跨页（>64 动作）与任意温度精确回放；
///   - 保留 OwnLifeNorm / FoeLifeNorm 供终局后按真实对局生命变化与真实终局回合回填 KataGo 4 维辅助标签。
/// </summary>
internal sealed record OnPolicyStepRecord(
    long EpisodeId,
    byte Player,
    short TurnNumber,
    byte PhaseFlag,
    bool IsOnline,
    bool OutcomeValid,
    byte WdlLabel,
    short ChosenLocal,
    float OldLogp,
    float OldV,
    float TerminalReward,
    float[] AuxTargets,              // [4]
    EncodedObservation Obs,
    byte[] TrueOpponentHiddenBag,    // [NumCards]
    byte AuxValidMask = 0b1111,
    int StepIndex = 0,
    long DecisionId = 0,
    short PageIndex = 0,
    short PageCount = 1,
    float OwnLifeNorm = 1f,
    float FoeLifeNorm = 1f,
    byte[] SelectionOrder = null,
    short MinSelections = 0,
    short MaxSelections = 0,
    short[] TrueHiddenSlotCards = null);

internal static class OnPolicyTrajectorySerializer
{
    public const string Magic = "OTRAJ007";

    public static void WriteFile(
        string path,
        int numCards,
        IReadOnlyList<OnPolicyStepRecord> steps,
        string fingerprint = "",
        float samplingTemperature = 1.0f,
        long runId = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);

        bool hasSlots = steps.Any(step => step.TrueHiddenSlotCards != null);
        bw.Write(hasSlots ? "OTRAJ007"u8 : "OTRAJ006"u8);
        bw.Write(numCards);
        bw.Write(OmegaEncoder.EntityFeatureDim);
        bw.Write(OmegaEncoder.ActionFeatureDim);
        bw.Write(steps.Count);

        var fpBuf = new byte[64];
        if (!string.IsNullOrEmpty(fingerprint))
        {
            var raw = Encoding.UTF8.GetBytes(fingerprint);
            Array.Copy(raw, fpBuf, Math.Min(raw.Length, 64));
        }
        bw.Write(fpBuf);
        bw.Write(samplingTemperature);
        bw.Write(runId);

        int maxTok = OmegaEncoder.MaxEntityTokens;
        int maxAct = OmegaEncoder.MaxActions;
        var padBytes = new byte[maxTok];
        var legalBytes = new byte[maxAct];
        var emptySelection = new byte[maxAct];

        foreach (var s in steps)
        {
            var o = s.Obs;
            bw.Write(s.EpisodeId);
            bw.Write(s.Player);
            bw.Write(s.TurnNumber);
            bw.Write(s.PhaseFlag);
            bw.Write(s.IsOnline ? (byte)1 : (byte)0);
            bw.Write(s.OutcomeValid ? (byte)1 : (byte)0);
            bw.Write(s.WdlLabel);
            bw.Write(o.OpponentClanIdx);
            bw.Write((short)o.ActionCount);
            bw.Write(s.ChosenLocal);
            bw.Write(s.OldLogp);
            bw.Write(s.OldV);
            bw.Write(s.TerminalReward);

            for (int i = 0; i < 4; i++)
                bw.Write(s.AuxTargets != null && i < s.AuxTargets.Length ? s.AuxTargets[i] : 0f);

            bw.Write(MemoryMarshal.AsBytes(o.CardIndices.AsSpan(0, maxTok)));
            for (int t = 0; t < maxTok; t++) padBytes[t] = o.PadMask[t] ? (byte)1 : (byte)0;
            bw.Write(padBytes);
            bw.Write(MemoryMarshal.AsBytes(o.EntityFeatures.AsSpan(0, maxTok * OmegaEncoder.EntityFeatureDim)));
            bw.Write(o.OwnDeckBag, 0, numCards);
            bw.Write(o.ObservedOppBag, 0, numCards);
            bw.Write(o.ActionKinds, 0, maxAct);
            bw.Write(o.ActionSrcTokens, 0, maxAct);
            bw.Write(o.ActionDstTokens, 0, maxAct);
            bw.Write(MemoryMarshal.AsBytes(o.ActionFeatures.AsSpan(0, maxAct * OmegaEncoder.ActionFeatureDim)));
            for (int a = 0; a < maxAct; a++) legalBytes[a] = o.LegalActionMask[a] ? (byte)1 : (byte)0;
            bw.Write(legalBytes);

            if (s.TrueOpponentHiddenBag != null && s.TrueOpponentHiddenBag.Length >= numCards)
                bw.Write(s.TrueOpponentHiddenBag, 0, numCards);
            else
                bw.Write(new byte[numCards]);

            // OTRAJ005 扩展元数据（17 bytes）
            bw.Write(s.AuxValidMask);
            bw.Write(s.StepIndex);
            bw.Write(s.DecisionId);
            bw.Write(s.PageIndex);
            bw.Write(s.PageCount);
            bw.Write(s.SelectionOrder ?? emptySelection);
            bw.Write(s.MinSelections);
            bw.Write(s.MaxSelections);
            if (hasSlots)
            {
                if (s.TrueHiddenSlotCards is { } slots && slots.Length == maxTok)
                    bw.Write(MemoryMarshal.AsBytes(slots.AsSpan()));
                else
                    for (int t = 0; t < maxTok; t++) bw.Write((short)-1);
            }
        }
    }

    internal static (ConstructedDeck[] Decks, HashSet<int> HeldOutCards) LoadTrainDecksFromRoster(
        string rostersPath,
        CardPoolRuntime pool)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(rostersPath, Encoding.UTF8));
        var root = doc.RootElement;
        var heldOut = new HashSet<int>();
        if (root.TryGetProperty("heldOutCardIds", out var hoEl) && hoEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in hoEl.EnumerateArray())
                heldOut.Add(item.GetInt32());
        }
        var heldOutCombos = new List<int[]>();
        if (root.TryGetProperty("heldOutCoreCombinations", out var hcEl) && hcEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var combo in hcEl.EnumerateArray())
                heldOutCombos.Add(combo.EnumerateArray().Select(x => x.GetInt32()).ToArray());
        }

        var decks = new List<ConstructedDeck>();
        if (root.TryGetProperty("train", out var trEl) && trEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in trEl.EnumerateArray())
            {
                var d = entry.GetProperty("deck");
                var cards = new List<(int cardId, int count)>();
                var cardSet = new HashSet<int>();
                foreach (var c in d.GetProperty("cards").EnumerateArray())
                {
                    int cid = c.TryGetProperty("card_id", out var cid1) ? cid1.GetInt32() : c.GetProperty("cardId").GetInt32();
                    int cnt = c.GetProperty("count").GetInt32();
                    if (heldOut.Contains(cid))
                        throw new InvalidOperationException($"Train roster deck {d.GetProperty("deckId").GetString()} contains held-out card {cid}.");
                    cards.Add((cid, cnt));
                    cardSet.Add(cid);
                }
                foreach (var combo in heldOutCombos)
                {
                    if (combo.Length > 0 && combo.All(cardSet.Contains))
                        throw new InvalidOperationException($"Train roster deck {d.GetProperty("deckId").GetString()} contains held-out combo.");
                }
                decks.Add(new ConstructedDeck
                {
                    DeckId = d.GetProperty("deckId").GetString() ?? $"train-{decks.Count}",
                    Name = d.GetProperty("name").GetString() ?? $"train-{decks.Count}",
                    PoolId = pool.PoolId,
                    LeaderClan = d.GetProperty("leaderClan").GetString() ?? "精灵",
                    Cards = cards,
                });
            }
        }
        if (decks.Count < 2)
            throw new InvalidOperationException($"Roster file {rostersPath} yielded fewer than 2 train decks.");
        return (decks.ToArray(), heldOut);
    }

    /// <summary>
    /// 并行化真实自博弈 OTRAJ005 采集器（229.md 全量加固）：
    ///   - 强制 simulations == 0（搜索改进策略归搜索蒸馏路线，不混入裸网 PPO 比率）；
    ///   - 支持从课程 rosters.json 加载 84 副零样本隔离训练牌组并校验留出卡/组合零暴露；
    ///   - 独立安排主模型席位与先手（mainSeat = g % 2, firstPlayer = (g / 2) % 2），新开局先后手严格 50/50 平衡；
    ///   - 按真实对局生命变化与真实终局回合回填 4 维 KataGo 辅助标签及逐维 AuxValidMask。
    /// </summary>
    private sealed record MatchEvidence(long Episode, long Lineage, int OpponentSlot, int LearnerSeat,
        int FirstSeat, string LearnerClan, string OpponentClan, string DeckPair, bool Resumed, int? Winner, bool Excluded = false);

    public static int CollectRealSelfPlay(
        CardPoolRuntime pool,
        string rnetPath,
        string outOtrajPath,
        int games,
        int seed,
        float temperature = 1.0f,
        int simulations = 0,
        int workers = 0,
        string opponentRnetPath = null,
        float closeStateFraction = 0.35f,
        string rostersPath = null)
    {
        if (!File.Exists(rnetPath))
            throw new FileNotFoundException($"Model weights not found: {rnetPath}");
        if (simulations != 0)
            throw new ArgumentException($"On-policy PPO collection requires simulations=0 (got {simulations}); route search-improved policies to distillation.");
        if (!float.IsFinite(temperature) || temperature <= 0f)
            throw new ArgumentOutOfRangeException(nameof(temperature), $"Sampling temperature must be positive finite, got {temperature}");
        if (games < 1 || !float.IsFinite(closeStateFraction) || closeStateFraction is < 0 or > 1)
            throw new ArgumentException("Collection requires a positive game count and a close-state fraction in [0,1].");
        temperature = Math.Max(1e-3f, temperature);

        int parWorkers = workers > 0 ? Math.Clamp(workers, 1, 32) : Math.Clamp(Environment.ProcessorCount / 2, 4, 16);
        var encoder = new OmegaEncoder(pool);

        ConstructedDeck[] decks;
        var heldOutIndices = new List<int>();
        var excludedCardIds = new HashSet<int>();
        if (!string.IsNullOrWhiteSpace(rostersPath))
        {
            var (loadedDecks, heldOutCards) = LoadTrainDecksFromRoster(rostersPath, pool);
            decks = loadedDecks;
            foreach (int cid in heldOutCards)
            {
                if (!encoder.CardIdToIndex.TryGetValue(cid, out int cIdx))
                    throw new InvalidOperationException($"Held-out cardId {cid} from {rostersPath} is not in OmegaEncoder vocabulary.");
                heldOutIndices.Add(cIdx);
                excludedCardIds.Add(cid);
            }
        }
        else
        {
            decks = OmegaChallengeStudy.BuildDefaultChallengeDecks(pool);
        }
        if (decks.Length < 2) throw new InvalidDataException("Self-play requires at least two training decks.");

        // 与 Python zero_shot_mask 共享完全一致的留出候选屏蔽集合，避免留出卡经暗手信念反传梯度
        using var mainInf = new NativeSimdInferencer(rnetPath, heldOutIndices.Count > 0 ? heldOutIndices : null);
        // 支持逗号分隔的 PFSP 多对手路径列表（每局轮换混排 latest / ema / historical，防止单轮过拟合单一历史对手）
        var ownedOppInfs = new List<NativeSimdInferencer>();
        var oppPool = new List<NativeSimdInferencer>();
        string mainFull = Path.GetFullPath(rnetPath);
        if (!string.IsNullOrWhiteSpace(opponentRnetPath) && !string.Equals(opponentRnetPath, "none", StringComparison.OrdinalIgnoreCase))
        {
            var pathCache = new Dictionary<string, NativeSimdInferencer>(StringComparer.OrdinalIgnoreCase)
            {
                [mainFull] = mainInf,
            };
            foreach (string rawPart in opponentRnetPath.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(rawPart, "self", StringComparison.OrdinalIgnoreCase))
                {
                    oppPool.Add(mainInf);
                    continue;
                }
                if (!File.Exists(rawPart)) throw new FileNotFoundException("PFSP opponent snapshot not found.", rawPart);
                string full = Path.GetFullPath(rawPart);
                if (!pathCache.TryGetValue(full, out var inf))
                {
                    inf = new NativeSimdInferencer(full, heldOutIndices.Count > 0 ? heldOutIndices : null);
                    pathCache[full] = inf;
                    ownedOppInfs.Add(inf);
                }
                oppPool.Add(inf);
            }
        }
        if (oppPool.Count == 0)
            oppPool.Add(mainInf);

        try
        {

        var vw = pool.ToCardPoolView();
        var closePool = new OmegaCloseStatePool(capacity: 512, minTurn: 5, maxTurn: 9, minWinScore: 0.20f, maxWinScore: 0.80f);
        var perGameSteps = new List<OnPolicyStepRecord>[games];
        var deckKeys = decks.Select(OmegaEvidence.DeckKey).ToArray();
        int validGames = 0;
        int mainWins = 0, mainDraws = 0, resumedFromClose = 0, resumedValidGames = 0;
        int freshGames = 0, freshFirstGames = 0, freshSecondGames = 0, freshWins = 0, freshDraws = 0;
        int resumedWins = 0, resumedDraws = 0;
        var perOppGames = new int[oppPool.Count];
        var perOppWins = new int[oppPool.Count];
        var perOppDraws = new int[oppPool.Count];
        var matches = new MatchEvidence[games];
        var perOppFreshGames = new int[oppPool.Count];
        var perOppFreshWins = new int[oppPool.Count];
        var perOppFreshDraws = new int[oppPool.Count];
        object poolLock = new();
        var identity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = Magic, seed, games, temperature, closeStateFraction, deckKeys, heldOutIndices,
            weights = mainInf.WeightFingerprint,
            opponents = oppPool.Select(inf => inf.WeightFingerprint).ToArray(),
            engine = OmegaResearchRun.HashFile(typeof(OnPolicyTrajectorySerializer).Assembly.Location),
        });
        long runId = BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(identity));

        const int captureBlockSize = 16;
        var parallel = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = parWorkers };
        for (int start = 0; start < games; start += captureBlockSize)
        {
            int end = Math.Min(start + captureBlockSize, games);
            var captures = new List<OmegaCloseStatePool.CloseStateSnapshot>[end - start];
            System.Threading.Tasks.Parallel.For(start, end, parallel, g => Play(g, captures[g - start] = []));
            foreach (var gameCaptures in captures)
                foreach (var snapshot in gameCaptures) closePool.Store(snapshot);
        }

        void Play(int g, List<OmegaCloseStatePool.CloseStateSnapshot> captures)
        {
            // 236.md 5.2a 修复：与四局块 g / 4 对齐，确保同一四局块内 4 局 (席位0/1 × 先/后手) 使用同一副牌表对
            int pairIdx = g / 4;
            int deckRng = Seeds.Combine(seed, pairIdx * 7919 + 101);
            int idxA = (int)((uint)deckRng % (uint)decks.Length);
            int idxB = (idxA + 1 + (int)((uint)Seeds.Combine(deckRng, 37) % (uint)(decks.Length - 1))) % decks.Length;
            var d0 = decks[idxA];
            var d1 = decks[idxB];
            string deckPair = string.CompareOrdinal(deckKeys[idxA], deckKeys[idxB]) <= 0
                ? $"{deckKeys[idxA]}|{deckKeys[idxB]}" : $"{deckKeys[idxB]}|{deckKeys[idxA]}";
            int matchSeed = Seeds.Combine(seed, g * 31 + 17);
            long epId = ((long)seed << 32) | (uint)g;
            var epLog = new List<OnPolicyStepRecord>(64);
            // 229.md P1-5：独立解耦 mainSeat 与 firstPlayer，保证每 4 局严格 (先手/后手 × 席位0/1) 精确平衡
            long lineage = ((long)seed << 32) | (uint)(g / 4);
            int mainSeat = g % 2;
            int firstPlayer = (g / 2) % 2;

            int oppSlot = (g / 4) % oppPool.Count;
            var gameOppInf = oppPool[oppSlot];
            bool mirrorSelfPlay = ReferenceEquals(gameOppInf, mainInf);

            var p0 = new OmegaHistoryPilot(
                encoder, mainSeat == 0 || mirrorSelfPlay ? mainInf : gameOppInf, simulationBudget: 0,
                sampleFromVisitDistribution: true, temperature: temperature,
                onPolicyLog: (mainSeat == 0 || mirrorSelfPlay) ? epLog : null, episodeId: epId);
            var p1 = new OmegaHistoryPilot(
                encoder, mainSeat == 1 || mirrorSelfPlay ? mainInf : gameOppInf, simulationBudget: 0,
                sampleFromVisitDistribution: true, temperature: temperature,
                onPolicyLog: (mainSeat == 1 || mirrorSelfPlay) ? epLog : null, episodeId: epId);

            ShadowverseFan.KernelV3.Battle.MatchRunner runner = null;
            ShadowverseFan.KernelV3.Battle.BattleState state = null;
            PublicHandTracker[] trackers = null;
            // Keep the four seat/initiative strata together when choosing a start distribution.
            var rng = new Random(Seeds.Combine(seed, g / 4 * 991 + 83));
            bool isResumed = false;

            // 35% 概率从 T5~T9 焦灼中盘断点重开（并完整恢复双方公开手牌追踪器历史）
            if (closeStateFraction > 0f && closePool.Count >= 8 && rng.NextDouble() < closeStateFraction &&
                closePool.TrySampleResumedRunner(Seeds.Combine(matchSeed, 773), out var resRunner, out var resSnap))
            {
                runner = resRunner;
                state = runner.State;
                isResumed = true;
                deckPair = resSnap.DeckSignature;
                lineage = resSnap.TrainingLineage;
                if (resSnap.Tracker0 != null && resSnap.Tracker1 != null)
                {
                    trackers = new[] { resSnap.Tracker0.CloneForRollout(), resSnap.Tracker1.CloneForRollout() };
                }
                else
                {
                    trackers = new[] { new PublicHandTracker(0), new PublicHandTracker(1) };
                    trackers[0].RecordPostMulliganHand(state);
                    trackers[1].RecordPostMulliganHand(state);
                }
                System.Threading.Interlocked.Increment(ref resumedFromClose);
            }
            else
            {
                lock (poolLock)
                {
                    state = pool.CreateBattleState(matchSeed, vw, loadInstalledContent: false, captureBattleLogs: false);
                }
                runner = new ShadowverseFan.KernelV3.Battle.MatchRunner(state);
                var prof0 = DeckRuleResolver.ResolveAndValidate(d0, vw);
                var prof1 = DeckRuleResolver.ResolveAndValidate(d1, vw);
                runner.StartWithProfiles(firstPlayer, d0, prof0, d1, prof1);

                int openGuard = 0;
                while (runner.PendingChoice is { } openP && openGuard++ < 32)
                {
                    var agent = openP.PlayerId == 0 ? p0 : p1;
                    if (!runner.SubmitChoice(openP.ChoiceId,
                        agent.ChoosePending(runner, openP, null, Seeds.Combine(matchSeed, 8800 + openGuard)))) break;
                }
                // 换牌前先创建并记录初始手牌槽位，确保 ConfirmMulligan 后 KeptInMulligan 特征严格真实
                trackers = new[] { new PublicHandTracker(0), new PublicHandTracker(1) };
                trackers[0].RecordPreMulliganHand(state);
                trackers[1].RecordPreMulliganHand(state);

                var m0 = p0.SampleMulligan(state, 0, Seeds.Combine(matchSeed, 501), trackers[0]).ToHashSet();
                runner.Mulligan(0, state.Players[0].Hand.Where(e => m0.Contains(e.EntityId)).ToArray());
                var m1 = p1.SampleMulligan(state, 1, Seeds.Combine(matchSeed, 503), trackers[1]).ToHashSet();
                runner.Mulligan(1, state.Players[1].Hand.Where(e => m1.Contains(e.EntityId)).ToArray());
                runner.ConfirmMulligan();
                trackers[0].RecordPostMulliganHand(state);
                trackers[1].RecordPostMulliganHand(state);
            }

            int guard = 0;
            var turnBoundaries = new List<(int Turn, int Active, float Life0, float Life1)>();
            var lastCapturedTurn = new[] { -1, -1 };
            while (runner.Phase != ShadowverseFan.KernelV3.Battle.MatchPhase.Finished && guard++ < 600)
            {
                if (turnBoundaries.Count == 0 || turnBoundaries[^1].Turn != state.TurnNumber)
                    turnBoundaries.Add((state.TurnNumber, runner.ActivePlayer,
                        state.Players[0].Leader.Life / 20f, state.Players[1].Leader.Life / 20f));
                if (runner.IsWaitingForInput && runner.PendingChoice != null)
                {
                    var pr = runner.PendingChoice;
                    var ag = pr.PlayerId == 0 ? p0 : p1;
                    PublicHandTracker.SyncAndTrimEventLog(state, trackers[0], trackers[1], 64,
                        midAbilityPending: runner.PreAction == null);
                    if (!runner.SubmitChoice(pr.ChoiceId,
                        ag.ChoosePending(runner, pr, trackers[pr.PlayerId], Seeds.Combine(matchSeed, guard * 19)))) break;
                    continue;
                }
                int active = runner.ActivePlayer;
                var acts = Arena.SmartLegalActions(runner, capForFixedPolicy: false);
                if (acts.Count == 0) break;
                PublicHandTracker.SyncAndTrimEventLog(state, trackers[0], trackers[1], 64);
                var ag2 = active == 0 ? p0 : p1;
                int beforeLog = epLog.Count;
                int idx = ag2.ChooseActionIndex(runner, acts, Seeds.Combine(matchSeed, guard * 19), trackers[active]);
                // 231.md 维度4 修复：每回合每玩家至多抓拍 1 次，消除高 APM 回合 8x 过采样
                if (closeStateFraction > 0f && epLog.Count > beforeLog && state.TurnNumber is >= 5 and <= 9 && lastCapturedTurn[active] != state.TurnNumber)
                {
                    for (int li = epLog.Count - 1; li >= beforeLog; li--)
                    {
                        if (epLog[li].IsOnline)
                        {
                            var snapshot = closePool.CreateSnapshot(runner, active, epLog[li].OldV,
                                Seeds.Combine(matchSeed, guard * 29), trackers[0], trackers[1], deckPair, lineage);
                            if (snapshot != null)
                            {
                                captures.Add(snapshot);
                                lastCapturedTurn[active] = state.TurnNumber;
                            }
                            break;
                        }
                    }
                }
                if (!runner.Execute(acts[Math.Clamp(idx, 0, acts.Count - 1)])) break;
            }

            bool finished = runner.Phase == ShadowverseFan.KernelV3.Battle.MatchPhase.Finished;
            int winner = finished ? state.Winner() : -1;
            bool outcomeValid = finished && (winner is 0 or 1 or -2);
            bool excluded = excludedCardIds.Count > 0 &&
                (OmegaTrainingPipeline.CaptureContainsExcludedCard(state, excludedCardIds) ||
                 epLog.Any(step => heldOutIndices.Any(index => step.Obs.CardIndices.Contains((short)index) ||
                     step.Obs.OwnDeckBag[index] != 0 || step.Obs.ObservedOppBag[index] != 0 ||
                     step.TrueOpponentHiddenBag[index] != 0 || step.TrueHiddenSlotCards.Contains((short)index))));
            matches[g] = new(epId, lineage, oppSlot, mainSeat, isResumed ? -1 : firstPlayer,
                state.Players[mainSeat].Leader?.Def?.Clan.Name, state.Players[1 - mainSeat].Leader?.Def?.Clan.Name,
                deckPair, isResumed, outcomeValid && !excluded ? winner : null, excluded);
            if (excluded)
            {
                captures.Clear();
                OmegaTiming.Count("online-episodes-excluded-unseen-card-exposure", 1);
                return;
            }
            if (outcomeValid)
            {
                System.Threading.Interlocked.Increment(ref validGames);
                if (winner == mainSeat) System.Threading.Interlocked.Increment(ref mainWins);
                else if (winner == -2) System.Threading.Interlocked.Increment(ref mainDraws);
                System.Threading.Interlocked.Increment(ref perOppGames[oppSlot]);
                if (winner == mainSeat) System.Threading.Interlocked.Increment(ref perOppWins[oppSlot]);
                else if (winner == -2) System.Threading.Interlocked.Increment(ref perOppDraws[oppSlot]);

                if (isResumed)
                {
                    System.Threading.Interlocked.Increment(ref resumedValidGames);
                    if (winner == mainSeat) System.Threading.Interlocked.Increment(ref resumedWins);
                    else if (winner == -2) System.Threading.Interlocked.Increment(ref resumedDraws);
                }
                else
                {
                    System.Threading.Interlocked.Increment(ref freshGames);
                    System.Threading.Interlocked.Increment(ref perOppFreshGames[oppSlot]);
                    if (mainSeat == firstPlayer) System.Threading.Interlocked.Increment(ref freshFirstGames);
                    else System.Threading.Interlocked.Increment(ref freshSecondGames);
                    if (winner == mainSeat)
                    {
                        System.Threading.Interlocked.Increment(ref freshWins);
                        System.Threading.Interlocked.Increment(ref perOppFreshWins[oppSlot]);
                    }
                    else if (winner == -2)
                    {
                        System.Threading.Interlocked.Increment(ref freshDraws);
                        System.Threading.Interlocked.Increment(ref perOppFreshDraws[oppSlot]);
                    }
                }
            }

            // 229.md P1-3：使用引擎真实终局回合与真实终局血量计算 4 维 KataGo 辅助标签（与 GumbelSearchPilot 严格同约定）
            int finalTurn = Math.Max(state.TurnNumber, epLog.Count > 0 ? epLog.Max(s => (int)s.TurnNumber) : 1);
            float finalLife0 = Math.Max(0, state.Players[0].Leader.Life) / 20f;
            float finalLife1 = Math.Max(0, state.Players[1].Leader.Life) / 20f;

            var doneList = new List<OnPolicyStepRecord>(epLog.Count);
            for (int i = 0; i < epLog.Count; i++)
            {
                var st = epLog[i];
                byte wdl = !outcomeValid ? (byte)1 : winner == -2 ? (byte)1 : (winner == st.Player ? (byte)2 : (byte)0);
                float rew = !outcomeValid ? 0f : winner == -2 ? 0.5f : (winner == st.Player ? 1f : 0f);

                int next = turnBoundaries.FindIndex(turn => turn.Active == st.Player && turn.Turn > st.TurnNumber);
                var lives = next >= 0 ? (turnBoundaries[next].Life0, turnBoundaries[next].Life1) : (finalLife0, finalLife1);
                var (nextOwnLife, nextFoeLife) = st.Player == 0 ? lives : (lives.Item2, lives.Item1);
                float wonThisTurn = outcomeValid && winner == st.Player && st.TurnNumber >= finalTurn && st.PhaseFlag != 1 ? 1f : 0f;
                float ownLifeDelta = Math.Clamp((nextOwnLife - st.OwnLifeNorm) * 2f, -1.5f, 1.5f);
                float foeLifeLoss = Math.Clamp((st.FoeLifeNorm - nextFoeLife) * 2f, -1.5f, 1.5f);
                float remTurnsNorm = Math.Clamp((finalTurn - st.TurnNumber) / 10f, 0f, 1.5f);
                var aux = new[] { wonThisTurn, ownLifeDelta, foeLifeLoss, remTurnsNorm };
                byte auxValidMask = outcomeValid ? (byte)0b1111 : (byte)0b0000;

                doneList.Add(st with
                {
                    OutcomeValid = outcomeValid,
                    WdlLabel = wdl,
                    TerminalReward = rew,
                    AuxTargets = aux,
                    AuxValidMask = auxValidMask,
                });
            }
            perGameSteps[g] = doneList;
        }

        var allSteps = new List<OnPolicyStepRecord>();
        for (int g = 0; g < games; g++)
            if (perGameSteps[g] != null) allSteps.AddRange(perGameSteps[g]);

        WriteFile(outOtrajPath, encoder.NumCards, allSteps, fingerprint: mainInf.WeightFingerprint, samplingTemperature: temperature, runId: runId);
        OmegaResearchRun.WriteJson(outOtrajPath + ".matches.json", new
        {
            protocol = "omega-onpolicy-match-evidence-v1",
            trajectorySha256 = OmegaResearchRun.HashFile(outOtrajPath),
            learner = mainInf.WeightFingerprint,
            opponents = oppPool.Select(inf => inf.WeightFingerprint).ToArray(),
            matches
        });
        double mainScore = validGames > 0 ? (mainWins + 0.5 * mainDraws) / validGames : 0.5;
        double freshScore = freshGames > 0 ? (freshWins + 0.5 * freshDraws) / freshGames : 0.5;
        double resumedScore = resumedValidGames > 0 ? (resumedWins + 0.5 * resumedDraws) / resumedValidGames : 0.5;
        string oppScoresStr = string.Join(",", Enumerable.Range(0, oppPool.Count).Select(oi =>
        {
            double os = perOppGames[oi] > 0 ? (perOppWins[oi] + 0.5 * perOppDraws[oi]) / perOppGames[oi] : 0.5;
            return $"{oi}:{os:F4}/{perOppGames[oi]}";
        }));
        string oppFreshScores = string.Join(",", Enumerable.Range(0, oppPool.Count).Select(oi =>
            $"{oi}:{perOppFreshWins[oi]}/{perOppFreshDraws[oi]}/{perOppFreshGames[oi]}"));
        Console.WriteLine(
            $"[collect-onpolicy] format={Magic} games={validGames}/{games} steps={allSteps.Count} mainScore={mainScore:F4} " +
            $"fresh={freshGames}(1st={freshFirstGames},2nd={freshSecondGames},score={freshScore:F4}) " +
            $"excluded={matches.Count(match => match.Excluded)} closeResumed={resumedFromClose}(score={resumedScore:F4}) temp={temperature:F3} decks={decks.Length} " +
            $"oppPool={oppPool.Count} oppScores={oppScoresStr} oppFreshCounts={oppFreshScores} fp={mainInf.WeightFingerprint[..12]} -> {outOtrajPath}");
        return validGames > 0 && allSteps.Count > 0 ? 0 : 1;
        }
        finally
        {
            foreach (var oi in ownedOppInfs) oi.Dispose();
        }
    }
}
