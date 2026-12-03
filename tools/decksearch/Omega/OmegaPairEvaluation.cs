using System.Collections.Concurrent;
using System.Diagnostics;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record OmegaPairJob(Candidate A, Candidate B, int Seed);

internal static class OmegaPairEvaluation
{
    internal static int Run(CardPoolRuntime[] pools, OmegaEncoder encoder,
        Dictionary<int, CardSemanticProfile> profiles, IOmegaInferencer model,
        IReadOnlyList<OmegaPairJob> jobs, int simulations, int maxDecisions,
        ConcurrentDictionary<(string A, string B), List<double>> scores,
        string evidenceRoot, string phase, ref int invalidPairs, CancellationToken cancellation,
        Action<int> onGamesAdded = null, Action<OmegaDuelBlock> onBlock = null, bool recordReplays = false)
    {
        if (jobs.Count == 0) return 0;
        var schedule = jobs.Select((j, i) => new OmegaScheduleBlock(i, j.Seed,
            j.A.Key, j.B.Key, j.A.Deck.LeaderClan, j.B.Deck.LeaderClan)).ToArray();
        var inputs = new
        {
            schedule, simulations, maxDecisions, recordReplays,
            weights = model.WeightFingerprint, bank = OmegaEvidence.Fingerprint(encoder.BuildAstBank()),
            decks = jobs.Select(j => new { a = OmegaEvidence.DescribeDeck(j.A), b = OmegaEvidence.DescribeDeck(j.B) }).ToArray(),
            runtime = OmegaEvidence.RuntimeIdentity()
        };
        string fingerprint = OmegaEvidence.Fingerprint(inputs);
        string directory = Path.Combine(evidenceRoot, phase, fingerprint);
        Directory.CreateDirectory(directory);
        using var journal = new OmegaDuelJournal(directory, fingerprint, gamesPerBlock: 2);
        OmegaResearchRun.WriteJson(Path.Combine(directory, "inputs.json"), inputs);
        int cursor = -1, completedGames = 0, invalid = 0, completedBlocks = 0;
        var views = pools.Select(p => p.ToCardPoolView()).ToArray();
        bool syncMode = Environment.GetEnvironmentVariable("OMEGA_SYNCHRONOUS_MATCHES") == "1";
        int fanout = syncMode ? 1 : (int.TryParse(Environment.GetEnvironmentVariable("OMEGA_ASYNC_FANOUT"), out int f) ? Math.Clamp(f, 1, 4) : 2);
        int totalRunners = Math.Min(Math.Max(1, jobs.Count), pools.Length * fanout);
        Parallel.ForEachAsync(Enumerable.Range(0, totalRunners),
            new ParallelOptions { MaxDegreeOfParallelism = totalRunners, CancellationToken = cancellation },
            async (slot, token) =>
            {
                int worker = slot % pools.Length;
                int index;
                while ((index = Interlocked.Increment(ref cursor)) < jobs.Count)
                {
                    token.ThrowIfCancellationRequested();
                    var job = jobs[index];
                    var fixture = schedule[index];
                    var block = journal.Restore(fixture);
                    if (block == null)
                    {
                        var watch = Stopwatch.StartNew();
                        var winners = new int[2];
                        var replays = recordReplays ? new OmegaReplayReference[2] : null;
                        if (syncMode)
                        {
                            for (int first = 0; first < 2; first++)
                            {
                                var a = new GumbelSearchPilot(pools[worker], encoder, model, job.A.Deck,
                                    simulationBudget: simulations, enableExactLethalVerifier: simulations > 0, sharedProfiles: profiles, skipForcedPredictions: true);
                                var b = new GumbelSearchPilot(pools[worker], encoder, model, job.B.Deck,
                                    simulationBudget: simulations, enableExactLethalVerifier: simulations > 0, sharedProfiles: profiles, skipForcedPredictions: true);
                                var trace = recordReplays ? new OmegaReplayTrace() : null;
                                var (_, winner) = OmegaTrainingPipeline.PlayAndRecordMatch(
                                    pools[worker], views[worker], null, job.A, job.B, a, b, job.Seed, first,
                                    maxDecisions: maxDecisions, replayTrace: trace);
                                winners[first] = winner;
                                if (trace != null && OmegaEvaluationProtocol.IsValid(winner))
                                    replays[first] = trace.Save(directory, $"{index:D8}-{first}-{Guid.NewGuid():N}",
                                        OmegaReplayTrace.Rules(pools[worker]), job.A, job.B, job.Seed, first, maxDecisions, winner);
                            }
                        }
                        else
                        {
                            // 异步模式并发跑换座两局（first=0 与 first=1 同时挂起等待 GPU 批处理），吞吐直接翻倍
                            async Task RunSeatAsync(int first)
                            {
                                var a = new GumbelSearchPilot(pools[worker], encoder, model, job.A.Deck,
                                    simulationBudget: simulations, enableExactLethalVerifier: simulations > 0, sharedProfiles: profiles, skipForcedPredictions: true);
                                var b = new GumbelSearchPilot(pools[worker], encoder, model, job.B.Deck,
                                    simulationBudget: simulations, enableExactLethalVerifier: simulations > 0, sharedProfiles: profiles, skipForcedPredictions: true);
                                var trace = recordReplays ? new OmegaReplayTrace() : null;
                                var (_, winner) = await OmegaTrainingPipeline.PlayAndRecordMatchAsync(
                                    pools[worker], views[worker], null, job.A, job.B, a, b, job.Seed, first,
                                    maxDecisions: maxDecisions, cancellation: token, replayTrace: trace).ConfigureAwait(false);
                                winners[first] = winner;
                                if (trace != null && OmegaEvaluationProtocol.IsValid(winner))
                                    replays[first] = trace.Save(directory, $"{index:D8}-{first}-{Guid.NewGuid():N}",
                                        OmegaReplayTrace.Rules(pools[worker]), job.A, job.B, job.Seed, first, maxDecisions, winner);
                            }
                            await Task.WhenAll(RunSeatAsync(0), RunSeatAsync(1)).ConfigureAwait(false);
                        }
                        block = new(index, fixture.Seed, fixture.DeckA, fixture.DeckB,
                            fixture.ClanA, fixture.ClanB, winners, watch.Elapsed.TotalSeconds, replays);
                        journal.Commit(block);
                        OmegaTiming.Count("ecology-new-games", 2);
                    }
                    else OmegaTiming.Count("ecology-restored-games", 2);
                    if (block.Winners.All(OmegaEvaluationProtocol.IsValid))
                    {
                        double score = block.Winners.Average(w => w == 0 ? 1d : w == 1 ? 0d : .5d);
                        var list = scores.GetOrAdd((job.A.Key, job.B.Key), _ => []);
                        lock (list) list.Add(score);
                        onBlock?.Invoke(block);
                    }
                    else Interlocked.Increment(ref invalid);
                    int done = Interlocked.Add(ref completedGames, 2);
                    if (Interlocked.Increment(ref completedBlocks) % 8 == 0 || done == jobs.Count * 2)
                        onGamesAdded?.Invoke(Volatile.Read(ref completedGames));
                }
            }).GetAwaiter().GetResult();
        invalidPairs += invalid;
        return completedGames;
    }
}
