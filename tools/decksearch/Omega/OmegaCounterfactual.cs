using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class OmegaCounterfactual
{
    internal static int Collect(CardPoolRuntime[] pools, OmegaEncoder encoder, IReadOnlyList<Candidate> decks,
        int games, int baseSeed, string path, HashSet<int> maskedCards)
    {
        var views = pools.Select(p => p.ToCardPoolView()).ToArray();
        var episodes = new (int Seed, List<TrajectoryStepRecord> Rows)[games];
        Parallel.For(0, pools.Length, w =>
        {
            for (int i = w; i < games; i += pools.Length)
            {
                int seed = Seeds.Combine(baseSeed, i);
                var ours = decks[i % decks.Count];
                var foe = decks[(i + 1 + i / decks.Count) % decks.Count];
                var rows = new List<TrajectoryStepRecord>();
                int decisions = 0;
                var (_, winner) = OmegaTrainingPipeline.PlayAndRecordMatch(pools[w], views[w], encoder, ours, foe,
                    new LegacyPilotAdapter(new Pilot(ours.Ai, 77)), new LegacyPilotAdapter(new Pilot(foe.Ai, 77)),
                    seed, i & 1, maskedZeroShotCardIds: maskedCards,
                    onDecision: (runner, actions, owner, tracker) =>
                    {
                        if (rows.Count >= 32 || actions.Count < 2 || ++decisions % 3 != 0) return;
                        var obs = encoder.EncodeMainPhase(runner, actions, owner, tracker, maskedCards);
                        rows.AddRange(Explore(runner, actions, obs, owner, Seeds.Combine(seed, decisions), encoder.NumCards));
                    });
                if (winner is 0 or 1 or -2) episodes[i] = (seed, rows);
            }
        });
        using var writer = new BinaryWriter(File.Create(path));
        foreach (var (seed, rows) in episodes)
            if (rows is { Count: > 0 })
                TrajectorySerializer.AppendMatchSteps(writer, rows, -2, encoder.NumCards, episodeId: seed);
        int count = episodes.Sum(e => e.Rows?.Count ?? 0);
        if (count == 0) throw new InvalidOperationException("No paired public transitions were generated.");
        return count;
    }

    private static TrajectoryStepRecord[] Explore(MatchRunner source, IReadOnlyList<PlayerAction> actions,
        EncodedObservation obs, int viewer, int seed, int cardCount)
    {
        var rng = new Random(seed);
        int a = rng.Next(obs.ActionCount);
        int b = (a + rng.Next(1, obs.ActionCount)) % obs.ActionCount;
        var before = PublicState(source.State, viewer);
        var rows = new List<TrajectoryStepRecord>(2);
        foreach (int index in new[] { a, b })
        {
            var clone = source.State.CloneDeterminized(viewer, seed, Array.Empty<(CardDef, double)>());
            var runner = MatchRunner.AttachPlaying(clone, source);
            var key = ActionKey.From(actions[index]);
            var action = Arena.SmartLegalActions(runner).FirstOrDefault(x => ActionKey.From(x) == key);
            if (action == null || !runner.Execute(action) || runner.IsWaitingForInput || runner.Vm.Status == VmStatus.Faulted)
                return [];
            var after = PublicState(clone, viewer);
            var target = after.Zip(before, (x, y) => Math.Clamp(x - y, -2, 2)).ToArray();
            var actionMask = new float[obs.ActionCount];
            actionMask[index] = 1f;
            rows.Add(new(viewer, source.State.PlayerTurnNumber(viewer), before[0], before[1], 3, obs,
                actionMask, new byte[cardCount], Enumerable.Repeat((short)-1, OmegaEncoder.MaxEntityTokens).ToArray(),
                target, LabelSource.PublicTransition));
        }
        return rows.ToArray();
    }

    private static float[] PublicState(BattleState state, int viewer) =>
    [
        state.Players[viewer].Leader.Life / 20f,
        state.Players[1 - viewer].Leader.Life / 20f,
        state.ReadCounter(viewer, state.Schema.Counter("pp")) / 10f,
        (state.Players[viewer].Board.Count - state.Players[1 - viewer].Board.Count) / 5f
    ];
}
