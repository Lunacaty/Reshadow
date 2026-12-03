using System.Text.Json;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record OmegaReplayEvent(string Kind, int Player, string Context,
    int[] Values, ActionKey? Action = null, int? PlayedCardId = null);
internal sealed record OmegaReplayFile(string Protocol, string RulesSha256, string ExecutableSha256, int Seed, int FirstPlayer,
    int MaxDecisions, ConstructedDeck Deck0, ConstructedDeck Deck1, OmegaReplayEvent[] Events, int Winner,
    bool WideActionCatalog = false);
public sealed record OmegaReplayReference(string File, string Sha256, int Winner, int ScorePlayer = 0);

/// <summary>Offline engine evidence. Never supplied to a policy or a training observation.</summary>
internal interface IOmegaOpeningReplay
{
    int[] AnswerOpeningChoice(PendingChoice prompt);
}

internal sealed class OmegaReplayTrace
{
    internal readonly List<OmegaReplayEvent> Events = [];
    internal bool WideActionCatalog { get; set; }
    internal void Choice(PendingChoice prompt, int[] answer, bool opening = false)
        => Events.Add(new(opening ? "opening-choice" : "choice", prompt.PlayerId, ChoiceContext(prompt), answer.ToArray()));
    internal void Mulligan(BattleState state, int player, int[] answer)
        => Events.Add(new("mulligan", player, HandContext(state, player), answer.ToArray()));
    internal void Action(int player, IReadOnlyList<PlayerAction> legal, int index)
    {
        var chosen = legal[index];
        int? card = chosen.Kind == PlayerActionKind.PlayCard ? chosen.Subject?.Def?.CardId : null;
        Events.Add(new("action", player, ActionContext(legal), [], ActionKey.From(chosen), card));
    }

    internal static bool PlayedAny(string directory, OmegaReplayReference replay, IReadOnlySet<int> cards)
    {
        using var source = File.OpenRead(Path.GetFullPath(replay.File, directory));
        var trace = JsonSerializer.Deserialize<OmegaReplayFile>(source, SearchSettings.JsonOptions);
        return trace.Events.Any(e => e.Player == replay.ScorePlayer && e.PlayedCardId is { } id && cards.Contains(id));
    }
    private static string ChoiceContext(PendingChoice prompt)
        => OmegaEvidence.Fingerprint(new { prompt.ChoiceId, prompt.Kind, prompt.Candidates, prompt.MinSelect, prompt.MaxSelect });
    private static string HandContext(BattleState state, int player)
        => OmegaEvidence.Fingerprint(state.Players[player].Hand.Select(e => new { e.EntityId, card = e.Def.CardId }).ToArray());
    private static string ActionContext(IReadOnlyList<PlayerAction> actions)
        => OmegaEvidence.Fingerprint(actions.Select(ActionKey.From).ToArray());

    internal OmegaReplayReference Save(string directory, string name, string rulesSha256,
        Candidate d0, Candidate d1, int seed, int firstPlayer, int maxDecisions, int winner, int scorePlayer = 0)
    {
        if (!OmegaEvaluationProtocol.IsValid(winner)) return null;
        var trace = new OmegaReplayFile("omega-engine-replay-v1", rulesSha256,
            OmegaResearchRun.HashFile(typeof(OmegaReplayTrace).Assembly.Location), seed, firstPlayer, maxDecisions,
            SnapshotDeck(d0.Deck), SnapshotDeck(d1.Deck), Events.ToArray(), winner, WideActionCatalog);
        // Preserve attempts separately: an invalid, uncommitted block may be
        // retried with different floating point batching.
        string path = Path.Combine(directory, "replays", name + "-" + Guid.NewGuid().ToString("N") + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        OmegaResearchRun.WriteJson(path, trace);
        return new(Path.GetRelativePath(directory, path), OmegaResearchRun.HashFile(path), winner, scorePlayer);
    }

    internal static string Rules(CardPoolRuntime pool) => OmegaEvidence.Fingerprint(new OmegaEncoder(pool).BuildAstBank());
    private static ConstructedDeck SnapshotDeck(ConstructedDeck deck) => new()
    {
        DeckId = deck.DeckId, Name = deck.Name, PoolId = deck.PoolId, LeaderClan = deck.LeaderClan,
        Cards = deck.Cards.ToList(), ChosenExtraClans = deck.ChosenExtraClans.ToList()
    };

    internal static OmegaReplayReference Import(string sourceDirectory, string destinationDirectory, OmegaReplayReference replay)
    {
        if (replay == null) return null;
        string source = Path.GetFullPath(replay.File, sourceDirectory);
        if (OmegaResearchRun.HashFile(source) != replay.Sha256)
            throw new InvalidDataException("Shared reference replay is corrupt.");
        string target = Path.Combine(destinationDirectory, "replays", "reference-" + Path.GetFileName(source));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target))
        {
            if (OmegaResearchRun.HashFile(target) != replay.Sha256)
                throw new InvalidDataException("Imported reference replay conflicts with existing evidence.");
        }
        else File.Copy(source, target);
        return replay with { File = Path.GetRelativePath(destinationDirectory, target) };
    }

    internal static int Run(string path)
    {
        var setup = System.Diagnostics.Stopwatch.StartNew();
        string root = Stage1SelfTest.FindGameRoot();
        var pool = OmegaTrainingPipeline.CreateStandardSubsetSettings(root).LoadPool(root);
        string rules = Rules(pool);
        string[] paths = File.Exists(path) ? [Path.GetFullPath(path)]
            : Directory.GetFiles(path, "*.json", SearchOption.AllDirectories)
                .Where(p => Path.GetFileName(Path.GetDirectoryName(p)) == "replays").Order().ToArray();
        if (paths.Length == 0) throw new InvalidDataException("No action traces found.");
        double setupSeconds = setup.Elapsed.TotalSeconds;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long allocations = GC.GetTotalAllocatedBytes();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (string trace in paths) Verify(trace, pool, rules);
        string output = File.Exists(path) ? Path.GetDirectoryName(Path.GetFullPath(path))! : Path.GetFullPath(path);
        OmegaResearchRun.WriteJson(Path.Combine(output, "engine-replay-report.json"), new
        {
            protocol = "engine-action-replay-cost-v1", verifiedGames = paths.Length, setupSeconds,
            seconds = watch.Elapsed.TotalSeconds, cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds,
            allocatedBytes = GC.GetTotalAllocatedBytes() - allocations, parallelism = 1,
            rules, executable = OmegaResearchRun.HashFile(typeof(OmegaReplayTrace).Assembly.Location),
            traces = paths.Select(p => new { path = p, sha256 = OmegaResearchRun.HashFile(p) }).ToArray(),
            interpretation = "pure engine plus trace/context checks; no search, inference, or model initialization"
        });
        Console.WriteLine($"Engine replay verified: {paths.Length}/{paths.Length} terminal games, no policy inference.");
        return 0;
    }

    internal static int Verify(string path, CardPoolRuntime pool, string rulesSha256 = null)
    {
        var expected = JsonSerializer.Deserialize<OmegaReplayFile>(File.ReadAllText(path), SearchSettings.JsonOptions)
            ?? throw new InvalidDataException("Empty engine replay.");
        if (expected.Protocol != "omega-engine-replay-v1" || expected.RulesSha256 != (rulesSha256 ?? Rules(pool)) ||
            expected.ExecutableSha256 != OmegaResearchRun.HashFile(typeof(OmegaReplayTrace).Assembly.Location))
            throw new InvalidDataException("Replay protocol or rules differ.");
        var view = pool.ToCardPoolView();
        var d0 = OmegaTransferStudy.ToCandidate(expected.Deck0, view);
        var d1 = OmegaTransferStudy.ToCandidate(expected.Deck1, view);
        var player = new ReplayAgent(expected.Events);
        var actual = new OmegaReplayTrace { WideActionCatalog = expected.WideActionCatalog };
        var (_, winner) = OmegaTrainingPipeline.PlayAndRecordMatch(pool, view, null, d0, d1, player, player,
            expected.Seed, expected.FirstPlayer, maxDecisions: expected.MaxDecisions, replayTrace: actual,
            wideActionCatalog: expected.WideActionCatalog);
        if (winner != expected.Winner || !OmegaEvaluationProtocol.IsValid(winner) ||
            !player.Complete || OmegaEvidence.Fingerprint(actual.Events) != OmegaEvidence.Fingerprint(expected.Events))
            throw new InvalidDataException("Recorded actions do not reproduce the complete terminal result.");
        return winner;
    }

    private sealed class ReplayAgent(OmegaReplayEvent[] events) : ITacticalAgent, IOmegaOpeningReplay
    {
        private int _cursor;
        internal bool Complete => _cursor == events.Length;
        private OmegaReplayEvent Next(string kind, int player, string context)
        {
            if (_cursor >= events.Length) throw new InvalidDataException("Replay ended before the engine.");
            var next = events[_cursor++];
            if (next.Kind != kind || next.Player != player || next.Context != context)
                throw new InvalidDataException("Replay decision context diverged.");
            return next;
        }
        public int[] AnswerOpeningChoice(PendingChoice prompt)
            => Next("opening-choice", prompt.PlayerId, ChoiceContext(prompt)).Values.ToArray();

        public int[] Mulligan(BattleState state, int player)
            => Next("mulligan", player, HandContext(state, player)).Values.ToArray();
        public int[] AnswerPendingChoice(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
            => Next("choice", prompt.PlayerId, ChoiceContext(prompt)).Values.ToArray();
        public int ChooseActionIndex(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed,
            PublicHandTracker handTracker = null)
        {
            var next = Next("action", runner.ActivePlayer, ActionContext(legalActions));
            int[] matches = Enumerable.Range(0, legalActions.Count).Where(i => ActionKey.From(legalActions[i]) == next.Action).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("Replay action must identify exactly one legal move.");
            return matches[0];
        }
    }
}
