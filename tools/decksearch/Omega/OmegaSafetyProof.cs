using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

public sealed record TacticalSafetyProof(string Scope, int Viewer, int ExpandedNodes, int SurvivingBranches,
    int LosingBranches, int UnresolvedBranches, string[] Counterexample)
{
    public bool ProvenWithinScope => SurvivingBranches > 0 && LosingBranches == 0 && UnresolvedBranches == 0;
}

internal static class OmegaSafetyProof
{
    // Exhaustive legal responses in this synthetic world, with the declared seed at each cloned branch.
    // This deliberately makes no information-set or all-random-outcomes claim.
    internal static TacticalSafetyProof ThroughOpponentTurn(MatchRunner source, int viewer, int seed = 112233,
        int nodeLimit = 10000, int depthLimit = 40)
    {
        int nodes = 0, surviving = 0, losing = 0, unresolved = 0;
        string[] counterexample = null;
        var state = source.State.CloneFastExact(seed);
        var root = MatchRunner.AttachPlaying(state, source);
        if (root.Phase != MatchPhase.Finished && root.ActivePlayer == viewer)
            return new("synthetic-world-seeded-branches-all-legal-responses-through-opponent-turn", viewer, 0, 0, 0, 1, null);
        Explore(root, [], 0);
        return new("synthetic-world-seeded-branches-all-legal-responses-through-opponent-turn", viewer,
            nodes, surviving, losing, unresolved, counterexample);

        void Explore(MatchRunner runner, List<string> path, int depth)
        {
            int winner = runner.Winner();
            if (winner == 1 - viewer)
            {
                losing++;
                counterexample ??= path.ToArray();
                return;
            }
            if (winner == viewer || winner == -2 || runner.Phase != MatchPhase.Finished && runner.ActivePlayer == viewer)
            { surviving++; return; }
            if (++nodes > nodeLimit || depth >= depthLimit || runner.Vm.Status == VmStatus.Faulted)
            { unresolved++; return; }
            if (runner.PendingChoice is { } pending)
            {
                var candidates = pending.Candidates.Distinct().ToArray();
                if (candidates.Length > 12) { unresolved++; return; }
                bool any = false;
                for (int mask = 0; mask < 1 << candidates.Length; mask++)
                {
                    int selected = System.Numerics.BitOperations.PopCount((uint)mask);
                    if (selected < pending.MinSelect || selected > pending.MaxSelect) continue;
                    any = true;
                    var branch = MatchRunner.AttachPlaying(runner.State.CloneFastExact(seed), runner);
                    int[] answer = candidates.Where((_, index) => (mask & 1 << index) != 0).ToArray();
                    if (!branch.SubmitChoice(branch.PendingChoice.ChoiceId, answer)) { unresolved++; continue; }
                    Explore(branch, [.. path, "choice:" + string.Join(",", answer)], depth + 1);
                }
                if (!any) unresolved++;
                return;
            }
            var actions = runner.GetLegalActions();
            if (actions.Count == 0) { unresolved++; return; }
            var keys = actions.Select(ActionKey.From).ToArray();
            if (keys.Distinct().Count() != keys.Length) { unresolved++; return; }
            foreach (var key in keys)
            {
                if (nodes >= nodeLimit) { unresolved++; break; }
                var branch = MatchRunner.AttachPlaying(runner.State.CloneFastExact(seed), runner);
                var matching = branch.GetLegalActions().Where(a => ActionKey.From(a) == key).ToArray();
                if (matching.Length != 1 || !branch.Execute(matching[0])) { unresolved++; continue; }
                Explore(branch, [.. path, System.Text.Json.JsonSerializer.Serialize(key)], depth + 1);
            }
        }
    }
}
