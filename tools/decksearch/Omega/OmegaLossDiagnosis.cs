using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>
/// 227.md §4 轻量级自动败局归因 + 未见卡上手/打出率统计：
/// 在 V2 输给公平集束教师（w=5, d=4）的对局中，逐决策步比对「V2 选择」与「教师选择」，
/// 自动归类到 6 个确定性失分桶：
///   1. missed_lethal        （明牌漏斩）
///   2. premature_end_turn   （留费/留攻击提前结束回合）
///   3. bad_trade_or_face    （攻击目标/解场与打脸分歧）
///   4. tempo_or_card_order  （出牌选择/进化时机分歧）
///   5. pending_choice_diff  （抉择/发现/模式选择分歧）
///   6. mulligan_diff        （起手换牌分歧）
/// 同时记录「单回合自身胜率骤降 > 0.25 的崩盘回合分布」与留出卡上手/可打/实际打出统计。
/// </summary>
internal static class OmegaLossDiagnosis
{
    public static int Run(CardPoolRuntime pool, string rnetPath, string outJsonPath, int games = 24, int seed = 20261203, int simulations = 8)
    {
        if (!File.Exists(rnetPath))
            throw new FileNotFoundException($"RNET not found: {rnetPath}");

        var encoder = new OmegaEncoder(pool);
        var sharedProfiles = new Dictionary<int, CardSemanticProfile>(encoder.SemanticProfiles);
        using var inferencer = new NativeSimdInferencer(rnetPath);
        var heldOutIds = OmegaTrainingPipeline.SelectHeldOutZeroShotCardIds(pool);
        var decks = OmegaChallengeStudy.BuildDefaultChallengeDecks(pool);
        var vw = pool.ToCardPoolView();

        var reasonCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["missed_lethal"] = 0,
            ["premature_end_turn"] = 0,
            ["bad_trade_or_face"] = 0,
            ["tempo_or_card_order"] = 0,
            ["pending_choice_diff"] = 0,
            ["mulligan_diff"] = 0,
        };
        var collapseTurnHist = new Dictionary<int, int>();
        var lossSummaries = new List<object>();

        int wins = 0, losses = 0, draws = 0, invalid = 0;
        int totalV2MainDecisionsInLosses = 0, totalDisagreementsInLosses = 0;
        int heldOutDrawn = 0, heldOutPlayable = 0, heldOutPlayed = 0;

        for (int g = 0; g < games; g++)
        {
            var d0 = decks[g % decks.Length];
            var d1 = decks[(g + 1) % decks.Length];
            int v2Seat = g % 2;
            int teacherSeat = 1 - v2Seat;
            int matchSeed = Seeds.Combine(seed, g * 97 + 13);

            var state = pool.CreateBattleState(matchSeed, vw, loadInstalledContent: false, captureBattleLogs: false);
            var runner = new MatchRunner(state);
            var prof0 = DeckRuleResolver.ResolveAndValidate(d0, vw);
            var prof1 = DeckRuleResolver.ResolveAndValidate(d1, vw);
            runner.StartWithProfiles(0, d0, prof0, d1, prof1);

            int openGuard = 0;
            while (runner.PendingChoice is { } openP && openGuard++ < 32)
            {
                if (!runner.SubmitChoice(openP.ChoiceId, openP.Candidates.Take(openP.MinSelect).ToArray())) break;
            }

            var v2Deck = v2Seat == 0 ? d0 : d1;
            var tDeck = teacherSeat == 0 ? d0 : d1;
            var v2Pilot = new GumbelSearchPilot(pool, encoder, inferencer, v2Deck,
                simulationBudget: simulations, addGumbelNoise: false, enableExactLethalVerifier: simulations > 0,
                sharedProfiles: sharedProfiles, skipForcedPredictions: true);
            var teacherPilot = new BootstrapBeamTeacher(pool, tDeck, sharedProfiles, beamWidth: 5, maxDepth: 4);
            // 复盘教练（站在 V2 视角，用同一套公平教师参数）
            var coachPilot = new BootstrapBeamTeacher(pool, v2Deck, sharedProfiles, beamWidth: 5, maxDepth: 4);

            var gameReasons = new Dictionary<string, int>(StringComparer.Ordinal);
            void BumpLocal(string k) => gameReasons[k] = gameReasons.GetValueOrDefault(k) + 1;

            // Mulligan + 对比
            var v2Mull = v2Pilot.Mulligan(state, v2Seat).ToHashSet();
            var coachMull = coachPilot.Mulligan(state, v2Seat).ToHashSet();
            if (!v2Mull.SetEquals(coachMull)) BumpLocal("mulligan_diff");
            var tMull = teacherPilot.Mulligan(state, teacherSeat).ToHashSet();

            // 232.md 维度6 修复：换牌前先记录初始手牌槽位，确保诊断对局的 KeptInMulligan 特征真实有效
            var trackers = new[] { new PublicHandTracker(0), new PublicHandTracker(1) };
            trackers[0].RecordPreMulliganHand(state);
            trackers[1].RecordPreMulliganHand(state);
            runner.Mulligan(v2Seat, state.Players[v2Seat].Hand.Where(e => v2Mull.Contains(e.EntityId)).ToArray());
            runner.Mulligan(teacherSeat, state.Players[teacherSeat].Hand.Where(e => tMull.Contains(e.EntityId)).ToArray());
            runner.ConfirmMulligan();
            trackers[0].RecordPostMulliganHand(state);
            trackers[1].RecordPostMulliganHand(state);

            int gameMainDec = 0, gameDisagree = 0;
            float prevWinScore = 0.5f;
            int worstDropTurn = -1;
            float worstDrop = 0f;
            var seenHeldOutInHand = new HashSet<int>();

            int guard = 0;
            while (runner.Phase != MatchPhase.Finished && guard++ < 600)
            {
                if (runner.IsWaitingForInput && runner.PendingChoice != null)
                {
                    var pr = runner.PendingChoice;
                    int cp = pr.PlayerId;
                    PublicHandTracker.SyncAndTrimEventLog(state, trackers[0], trackers[1], 64, midAbilityPending: runner.PreAction == null);
                    int[] ans;
                    if (cp == v2Seat)
                    {
                        ans = v2Pilot.AnswerPendingChoice(runner, pr, trackers[cp]);
                        var coachAns = coachPilot.AnswerPendingChoice(runner, pr, trackers[cp]);
                        if (!ans.OrderBy(x => x).SequenceEqual(coachAns.OrderBy(x => x)))
                        {
                            gameDisagree++;
                            BumpLocal("pending_choice_diff");
                        }
                    }
                    else
                    {
                        ans = teacherPilot.AnswerPendingChoice(runner, pr, trackers[cp]);
                    }
                    if (!runner.SubmitChoice(pr.ChoiceId, ans)) break;
                    continue;
                }

                int active = runner.ActivePlayer;
                var acts = Arena.SmartLegalActions(runner, capForFixedPolicy: false);
                if (acts.Count == 0) break;
                PublicHandTracker.SyncAndTrimEventLog(state, trackers[0], trackers[1], 64);

                int chosenIdx;
                if (active == v2Seat)
                {
                    foreach (var hc in state.Players[v2Seat].Hand)
                        if (hc.Def != null && heldOutIds.Contains(hc.Def.CardId) && seenHeldOutInHand.Add(hc.EntityId))
                            heldOutDrawn++;
                    bool anyHeldOutPlayable = acts.Any(a => a.Kind == PlayerActionKind.PlayCard && a.Subject?.Def != null && heldOutIds.Contains(a.Subject.Def.CardId));
                    if (anyHeldOutPlayable) heldOutPlayable++;

                    var obs = encoder.EncodeMainPhase(runner, acts, v2Seat, trackers[v2Seat]);
                    var pred = inferencer.Evaluate(obs);
                    float drop = prevWinScore - pred.WinScore;
                    if (drop > worstDrop) { worstDrop = drop; worstDropTurn = state.TurnNumber; }
                    prevWinScore = pred.WinScore;

                    chosenIdx = Math.Clamp(v2Pilot.ChooseActionIndex(runner, acts, Seeds.Combine(matchSeed, guard * 19), trackers[v2Seat]), 0, acts.Count - 1);
                    if (acts[chosenIdx].Kind == PlayerActionKind.PlayCard && acts[chosenIdx].Subject?.Def != null && heldOutIds.Contains(acts[chosenIdx].Subject.Def.CardId))
                        heldOutPlayed++;

                    if (acts.Count > 1)
                    {
                        gameMainDec++;
                        int coachIdx = Math.Clamp(coachPilot.ChooseActionIndex(runner, acts, Seeds.Combine(matchSeed, guard * 19), trackers[v2Seat]), 0, acts.Count - 1);
                        if (chosenIdx != coachIdx)
                        {
                            gameDisagree++;
                            var vAct = acts[chosenIdx];
                            var cAct = acts[coachIdx];
                            bool lethalAvailable = Enumerable.Range(0, obs.ActionCount)
                                .Any(a => obs.ActionFeatures[a * OmegaEncoder.ActionFeatureDim + 14] > 0.5f);
                            bool vPickedLethal = chosenIdx < obs.ActionCount && obs.ActionFeatures[chosenIdx * OmegaEncoder.ActionFeatureDim + 14] > 0.5f;

                            if (lethalAvailable && !vPickedLethal)
                                BumpLocal("missed_lethal");
                            else if (vAct.Kind == PlayerActionKind.EndTurn && cAct.Kind != PlayerActionKind.EndTurn)
                                BumpLocal("premature_end_turn");
                            else if (vAct.Kind == PlayerActionKind.Attack || cAct.Kind == PlayerActionKind.Attack)
                                BumpLocal("bad_trade_or_face");
                            else
                                BumpLocal("tempo_or_card_order");
                        }
                    }
                }
                else
                {
                    chosenIdx = Math.Clamp(teacherPilot.ChooseActionIndex(runner, acts, Seeds.Combine(matchSeed, guard * 19), trackers[teacherSeat]), 0, acts.Count - 1);
                }

                if (!runner.Execute(acts[chosenIdx])) break;
            }

            if (runner.Phase != MatchPhase.Finished) { invalid++; continue; }
            int winner = state.Winner();
            if (winner == v2Seat) wins++;
            else if (winner == teacherSeat)
            {
                losses++;
                totalV2MainDecisionsInLosses += gameMainDec;
                totalDisagreementsInLosses += gameDisagree;
                foreach (var kv in gameReasons)
                    reasonCounts[kv.Key] = reasonCounts.GetValueOrDefault(kv.Key) + kv.Value;
                if (worstDropTurn > 0 && worstDrop >= 0.20f)
                    collapseTurnHist[worstDropTurn] = collapseTurnHist.GetValueOrDefault(worstDropTurn) + 1;
                lossSummaries.Add(new
                {
                    game = g,
                    v2Clan = v2Deck.LeaderClan,
                    teacherClan = tDeck.LeaderClan,
                    finalTurn = state.TurnNumber,
                    worstDropTurn,
                    worstDrop = Math.Round(worstDrop, 3),
                    disagreements = gameDisagree,
                    decisions = gameMainDec,
                    reasons = gameReasons,
                });
            }
            else draws++;
        }

        int validGames = wins + losses + draws;
        double scoreRate = validGames > 0 ? (wins + 0.5 * draws) / validGames : 0.0;
        var report = new
        {
            schema = "omega-loss-diagnosis-v1",
            rnetPath,
            gamesRequested = games,
            validGames,
            wins,
            losses,
            draws,
            invalid,
            scoreRate = Math.Round(scoreRate, 4),
            simulations,
            disagreementRateInLosses = totalV2MainDecisionsInLosses > 0
                ? Math.Round((double)totalDisagreementsInLosses / totalV2MainDecisionsInLosses, 4) : 0.0,
            reasonCounts = reasonCounts.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
            collapseTurnHistogram = collapseTurnHist.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => kv.Value),
            heldOutCardUsage = new { drawn = heldOutDrawn, playableTurns = heldOutPlayable, played = heldOutPlayed },
            sampleLosses = lossSummaries.Take(10).ToArray(),
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outJsonPath))!);
        File.WriteAllText(outJsonPath, JsonSerializer.Serialize(report, SearchSettings.JsonOptions));
        Console.WriteLine($"[loss-diag] score={scoreRate:P1} ({wins}W/{losses}L/{draws}D) disagree={report.disagreementRateInLosses:P1} topReasons={JsonSerializer.Serialize(report.reasonCounts)} -> {outJsonPath}");
        return 0;
    }
}
