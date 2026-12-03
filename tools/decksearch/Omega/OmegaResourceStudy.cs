using System.Diagnostics;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record OmegaResourceTrial(string Family, int Life, int HealingCopies, bool FutureBoss,
    int Seed, int Continuation, string ActionA, string ActionB, int WinnerA, int WinnerB,
    int InitialHand, int InitialDeck, int AfterHandA, int AfterDeckA, int AfterPpA,
    bool HealDrawnA, bool HealPlayedA, int EpSpentA, int EpSpentB, double Seconds);

internal static class OmegaResourceStudy
{
    private const int HealingCard = 10002110; // Neutral Lucifer: legal healing through evolution in this pool.
    internal static int Run(int worlds, int workers, int baseSeed)
    {
        if (worlds < 2 || workers is < 1 or > 128 || baseSeed == 0) throw new ArgumentException("Invalid resource study budget.");
        string game = Stage1SelfTest.FindGameRoot();
        string output = OmegaResearchRun.CreateRunDirectory(game, "resource-study");
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(game);
        var pools = Enumerable.Range(0, workers).Select(_ => settings.LoadPool(game)).ToArray();
        var encoder = new OmegaEncoder(pools[0]);
        var profiles = encoder.SemanticProfiles.ToDictionary();
        (string Family, int Life, int Heals, bool Boss)[] cases = [
            ("dimension-heal", 3, 0, true), ("dimension-heal", 3, 2, true),
            ("dimension-heal", 20, 0, true), ("dimension-heal", 20, 2, true),
            ("last-ep", 3, 0, true), ("last-ep", 20, 0, true),
            ("last-ep", 3, 0, false), ("last-ep", 20, 0, false),
            ("william", 3, 0, true), ("william", 20, 0, true) ];
        var trials = new OmegaResourceTrial[cases.Length * worlds * 2];
        string rules = OmegaEvidence.Fingerprint(encoder.BuildAstBank());
        var inputs = new { protocol = "resource-terminal-pairs-v1", worlds, workers, baseSeed,
            cases = cases.Select(c => new { c.Family, c.Life, c.Heals, c.Boss }).ToArray(), rules, healingCard = HealingCard,
            runtime = OmegaEvidence.RuntimeIdentity(), rootInterventions = new { dimension = "cast now vs EndTurn now",
                ep = "evolve a small follower now vs EndTurn now", william = "cast William now vs cast the two-drop now" },
            continuations = new[] { "fair-beam-w2-d2", "fair-beam-w4-d3" },
            uncertainty = "public frozen legal rosters; remaining decks shuffled independently by registered world seed" };
        OmegaResearchRun.WriteJson(Path.Combine(output, "inputs.json"), inputs);
        ProgressDocLogger.Log("", "Resource study " + output);
        Parallel.For(0, workers, worker =>
        {
            var pool = pools[worker];
            for (int index = worker; index < trials.Length; index += workers)
            {
                int continuation = index % 2, world = index / 2 % worlds, caseIndex = index / (2 * worlds);
                var condition = cases[caseIndex];
                int seed = Seeds.Combine(baseSeed, world);
                var watch = Stopwatch.StartNew();
                var (runner, own, foe, keyA, keyB) = Fixture(pool, profiles, condition.Family,
                    condition.Life, condition.Heals, condition.Boss);
                if (world == 0 && continuation == 0)
                    OmegaResearchRun.WriteJson(Path.Combine(output, $"fixture-{caseIndex:D2}.json"), new
                    {
                        own = OmegaEvidence.DescribeDeck(own), foe = OmegaEvidence.DescribeDeck(foe),
                        observation = encoder.EncodeMainPhase(runner, runner.GetLegalActions(), 0),
                        rootA = keyA, rootB = keyB,
                        ownRemaining = runner.State.Players[0].Deck.GroupBy(e => e.Def.CardId).OrderBy(g => g.Key)
                            .Select(g => new { card = g.Key, count = g.Count() }).ToArray()
                    });
                int hand = runner.State.Players[0].Hand.Count, deck = runner.State.Players[0].Deck.Count;
                // One complete hidden world is frozen before either root intervention is executed.
                var foeCards = runner.State.Players[1].Deck.Select(e => e.Def).ToArray();
                new Random(Seeds.Combine(seed, 31991)).Shuffle(foeCards);
                var snapshot = runner.State.CloneExplicitHiddenWorld(0, seed == 0 ? 31993 : seed, new([], foeCards));
                var a = Rollout(keyA);
                var b = Rollout(keyB);
                var trial = new OmegaResourceTrial(condition.Family, condition.Life, condition.Heals, condition.Boss,
                    seed, continuation, System.Text.Json.JsonSerializer.Serialize(keyA), System.Text.Json.JsonSerializer.Serialize(keyB),
                    a.Winner, b.Winner, hand, deck, a.Hand, a.Deck, a.Pp, a.HealDrawn, a.HealPlayed,
                    a.Ep, b.Ep, watch.Elapsed.TotalSeconds);
                trials[index] = trial;
                OmegaResearchRun.WriteJson(Path.Combine(output, $"trial-{index:D6}.json"), trial);

                (int Winner, int Hand, int Deck, int Pp, bool HealDrawn, bool HealPlayed, int Ep) Rollout(ActionKey root)
                {
                    var state = snapshot.CloneFastExact(Seeds.Combine(seed, 31997));
                    var branch = MatchRunner.AttachPlaying(state, runner);
                    var matches = branch.GetLegalActions().Where(a => ActionKey.From(a) == root).ToArray();
                    if (matches.Length != 1 || !branch.Execute(matches[0])) throw new InvalidDataException("Ambiguous or rejected root intervention.");
                    int afterHand = state.Players[0].Hand.Count, afterDeck = state.Players[0].Deck.Count;
                    int afterPp = state.ReadCounter(0, state.Schema.Counter("pp"));
                    bool healDrawn = state.Players[0].Hand.Any(e => e.Def.CardId == HealingCard);
                    int beam = continuation == 0 ? 2 : 4, depth = continuation == 0 ? 2 : 3;
                    ITacticalAgent[] pilots = [new BootstrapBeamTeacher(pool, own.Deck, profiles, beamWidth: beam, maxDepth: depth,
                        bridgeTopK: 0, determinizations: 1), new BootstrapBeamTeacher(pool, foe.Deck, profiles,
                        beamWidth: beam, maxDepth: depth, bridgeTopK: 0, determinizations: 1)];
                    for (int decision = 0; decision < 400 && branch.Phase != MatchPhase.Finished; decision++)
                    {
                        if (branch.Vm.Status == VmStatus.Faulted) break;
                        int player = branch.PendingChoice?.PlayerId ?? branch.ActivePlayer;
                        if (branch.PendingChoice is { } prompt)
                        {
                            if (!branch.SubmitChoice(prompt.ChoiceId, pilots[player].AnswerPendingChoice(branch, prompt))) break;
                        }
                        else
                        {
                            var legal = Arena.SmartLegalActions(branch);
                            if (legal.Count == 0) break;
                            int chosen = pilots[player].ChooseActionIndex(branch, legal, Seeds.Combine(seed, decision + 32003));
                            if (chosen < 0 || chosen >= legal.Count || !branch.Execute(legal[chosen])) break;
                        }
                        healDrawn |= state.Players[0].Hand.Any(e => e.Def.CardId == HealingCard);
                    }
                    return (branch.Phase == MatchPhase.Finished ? branch.Winner() : -1, afterHand, afterDeck, afterPp,
                        healDrawn, state.Players[0].PlayedThisMatch.Any(c => c.CardId == HealingCard),
                        state.EventLog.Where(e => e.Kind == CoreEvent.OnSpendEp && e.PlayerId == 0).Sum(e => e.Amount));
                }
            }
        });
        var groups = trials.GroupBy(t => (t.Family, t.Life, t.HealingCopies, t.FutureBoss, t.Continuation)).Select(group =>
        {
            var valid = group.Where(t => OmegaEvaluationProtocol.IsValid(t.WinnerA) && OmegaEvaluationProtocol.IsValid(t.WinnerB)).ToArray();
            double Score(int winner) => winner == 0 ? 1 : winner == -2 ? .5 : 0;
            double[] delta = valid.Select(t => Score(t.WinnerA) - Score(t.WinnerB)).ToArray();
            double mean = delta.Length == 0 ? 0 : delta.Average();
            double radius = delta.Length == 0 ? 1 : Math.Sqrt(2 * Math.Log(2.0 * cases.Length * 2 / .05) / delta.Length);
            return new { condition = new { group.Key.Family, group.Key.Life, group.Key.HealingCopies, group.Key.FutureBoss, group.Key.Continuation }, requested = group.Count(), valid = valid.Length,
                scoreA = valid.Length == 0 ? (double?)null : valid.Average(t => Score(t.WinnerA)),
                scoreB = valid.Length == 0 ? (double?)null : valid.Average(t => Score(t.WinnerB)), meanDelta = mean,
                low95Familywise = Math.Max(-1, mean - radius), high95Familywise = Math.Min(1, mean + radius),
                status = valid.Length != group.Count() ? "invalid-pairs" : mean - radius > .03 ? "A-stronger" :
                    mean + radius < -.03 ? "B-stronger" : "unresolved" };
        }).ToArray();
        var safety = TacticalBenchmarkSuite.EvaluateAll(pools[0], (pool, deck) => new BootstrapBeamTeacher(pool, deck, profiles,
            beamWidth: 4, maxDepth: 3, bridgeTopK: 0, determinizations: 1)).Where(r => r.Safety != null)
            .Select(r => new { r.Id, legacyPassed = r.Passed, r.Certificate, r.Safety }).ToArray();
        OmegaResearchRun.WriteJson(Path.Combine(output, "resource-report.json"), new { inputs, groups, safety, trials });
        return trials.Any(t => !OmegaEvaluationProtocol.IsValid(t.WinnerA) || !OmegaEvaluationProtocol.IsValid(t.WinnerB)) ? 2 : 0;
    }

    private static (MatchRunner Runner, Candidate Own, Candidate Foe, ActionKey A, ActionKey B) Fixture(CardPoolRuntime pool,
        Dictionary<int, CardSemanticProfile> profiles, string family, int life, int heals, bool boss)
    {
        var view = pool.ToCardPoolView();
        int two = pool.AllCards.Values.Where(c => !c.IsToken && c.Clan.Name == "巫师" && c.Kind == CardKind.Follower && c.BaseCost == 2)
            .OrderBy(c => c.CardId).First().CardId;
        int enemy = pool.AllCards.Values.Where(c => !c.IsToken && c.Clan.Name == "皇家护卫" && c.Kind == CardKind.Follower && c.BaseCost <= 2)
            .OrderBy(c => c.CardId).First().CardId;
        var required = new Dictionary<int, int> { [TacticalBenchmarkSuite.CardDimensionClimb] = 1,
            [TacticalBenchmarkSuite.CardCocytus] = 1, [HealingCard] = 2,
            [TacticalBenchmarkSuite.CardWilliam] = 1, [two] = 1 };
        var own = new SynergyDeckGenerator(pool, view, new AiSettings { Id = "resource-wizard", LeaderClan = "巫师",
            IncludeNeutral = true, RequiredCopies = required }, profiles).SampleTabulaRasa(new Random(32009), .6, .7);
        var foe = new SynergyDeckGenerator(pool, view, new AiSettings { Id = "resource-royal", LeaderClan = "皇家护卫",
            IncludeNeutral = true, RequiredCopies = new() { [enemy] = 2 } }, profiles).SampleTabulaRasa(new Random(32011), .4, .3);
        var state = pool.CreateBattleState(32013, view, loadInstalledContent: false, captureBattleLogs: false);
        var runner = new MatchRunner(state);
        runner.StartWithProfiles(0, own.Deck, own.Profile, foe.Deck, foe.Profile);
        runner.ConfirmMulligan();
        foreach (var player in state.Players) { player.Hand.Clear(); player.Deck.Clear(); player.Board.Clear(); player.Cemetery.Clear(); }
        state.ActivePlayer = 0; state.TurnNumber = family == "william" ? 6 : 9; runner.Vm.CurrentTurnOwner = 0;
        state.Players[0].Leader.Life = life; state.Players[1].Leader.Life = 20;
        state.Players[0].ManualEvolvedThisTurn = false; state.Players[0].EpUnlocked = true;
        state.WriteCounter(0, state.Schema.Counter("ep"), 1); state.WriteCounter(0, state.Schema.Counter("sep"), 0);
        int pp = family == "william" ? 6 : 9;
        state.WriteCounter(0, state.Schema.Counter("pp"), pp); state.WriteCounter(0, state.Schema.Counter("max_pp"), pp);
        state.WriteCounter(1, state.Schema.Counter("pp"), pp); state.WriteCounter(1, state.Schema.Counter("max_pp"), pp);
        int[] hand = family == "dimension-heal" ? [TacticalBenchmarkSuite.CardDimensionClimb] :
            family == "william" ? [TacticalBenchmarkSuite.CardWilliam, two] : [];
        var counts = own.Deck.Cards.ToDictionary(c => c.cardId, c => c.count);
        foreach (int id in hand)
        {
            var card = state.CreateEntity(id, ZoneRef.Hand, 0, cost: id == TacticalBenchmarkSuite.CardDimensionClimb ? 0 : -1);
            if (id == TacticalBenchmarkSuite.CardWilliam) { card.Counters[state.Schema.Counter("X")] = 5; card.Counters[state.Schema.Counter("spellboost")] = 5; }
            counts[id]--;
        }
        if (family == "last-ep")
        {
            var follower = state.CreateEntity(two, ZoneRef.Board, 0, 1, 1);
            follower.EnteredTurn = 0; counts[two]--;
        }
        var remaining = new List<int>();
        foreach (var (id, count) in counts.OrderBy(c => c.Key))
        {
            int wanted = id == HealingCard ? heals :
                id == TacticalBenchmarkSuite.CardCocytus ? (boss ? 1 : 0) : count;
            for (int i = 0; i < count; i++)
                if (i < wanted) remaining.Add(id); else state.CreateEntity(id, ZoneRef.Cemetery, 0);
        }
        // Keep the ten-card draw pool explicit, with registered healing and future-resource copies.
        var priority = remaining.Where(id => id == HealingCard || id == TacticalBenchmarkSuite.CardCocytus).ToList();
        var deck = priority.Concat(remaining.Except(priority.Distinct())).Take(10).ToList();
        foreach (int id in deck) { state.CreateEntity(id, ZoneRef.Deck, 0); remaining.Remove(id); }
        foreach (int id in remaining) state.CreateEntity(id, ZoneRef.Cemetery, 0);
        foreach (var (id, count) in foe.Deck.Cards)
            for (int i = 0; i < count; i++)
            {
                bool threat = id == enemy && i < 2;
                var card = state.CreateEntity(id, threat ? ZoneRef.Board : ZoneRef.Deck, 1,
                    threat ? (family == "william" ? 1 : 4) : 0, threat ? 1 : 0);
                if (threat) card.EnteredTurn = 0;
            }
        var legal = runner.GetLegalActions();
        PlayerAction A = family == "last-ep" ? legal.Single(a => a.Kind == PlayerActionKind.Evolve) :
            legal.Single(a => a.Kind == PlayerActionKind.PlayCard && a.Subject.Def.CardId ==
                (family == "william" ? TacticalBenchmarkSuite.CardWilliam : TacticalBenchmarkSuite.CardDimensionClimb));
        PlayerAction B = family == "william" ? legal.Single(a => a.Kind == PlayerActionKind.PlayCard && a.Subject.Def.CardId == two) :
            legal.Single(a => a.Kind == PlayerActionKind.EndTurn);
        return (runner, own, foe, ActionKey.From(A), ActionKey.From(B));
    }
}
