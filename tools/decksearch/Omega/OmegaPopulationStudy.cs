using System.Diagnostics;
using System.Collections.Concurrent;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class OmegaPopulationStudy
{
    public static int Run(string weights, int rounds, int repeats, int workers, int seed, int pairsPerCell, int populationSize)
    {
        if (rounds < 1 || repeats < 1 || workers is < 1 or > 128 || pairsPerCell < 1)
            throw new ArgumentException("Rounds, repeats, workers and pairs per cell must be positive.");
        if (populationSize < 25 || populationSize > 2500 || populationSize % 25 != 0)
            throw new ArgumentException("Population size must be a positive multiple of 25 up to 2500.");
        int adaptive = populationSize / 25 * 18;
        int loyalPerClan = populationSize / 25;
        string root = Stage1SelfTest.FindGameRoot();
        string run = OmegaResearchRun.CreateRunDirectory(root, "population");
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        var pools = Enumerable.Range(0, workers).Select(_ => settings.LoadPool(root)).ToArray();
        var views = pools.Select(p => p.ToCardPoolView()).ToArray();
        var encoder = new OmegaEncoder(pools[0]);
        var profiles = encoder.SemanticProfiles.ToDictionary();
        var generators = settings.Ais.Select(ai => new DeckFactory(pools[0], views[0], ai)).ToArray();
        if (generators.Length != 7) throw new InvalidDataException("72/28 requires seven clan pools.");
        string modelPath = Path.Combine(run, "frozen.rnet");
        using var frozen = new OmegaFrozenModel(root, run, "frozen", weights, encoder);
        var net = frozen.Model;
        if (net.NumCards != encoder.NumCards) throw new InvalidDataException("Model and card pool differ.");

        var rng = new Random(seed);
        var entries = generators.Select(g => g.Propose(rng, null)
            ?? throw new InvalidDataException($"Cannot construct a deck for {g.LeaderClan}.")).ToArray();
        var slots = entries.Select((d, i) => new ArchetypeSlot(i, d.Key, d.Deck.LeaderClan, "initial", 0, 0, d)).ToArray();
        var cells = (from i in Enumerable.Range(0, entries.Length)
                     from j in Enumerable.Range(i + 1, entries.Length - i - 1)
                     select (I: i, J: j)).ToArray();
        var samples = new double?[cells.Length][];
        var timer = Stopwatch.StartNew();
        string previous = Environment.GetEnvironmentVariable("OMEGA_POPULATION_RESUME_FROM");
        string evidenceRoot = previous ?? run;
        string identityPath = Path.Combine(evidenceRoot, "run-inputs");
        if (previous != null && !File.Exists(Path.Combine(identityPath, "identity.json")))
            throw new InvalidDataException("Population resume is missing its frozen input identity.");
        var inputs = new { seed, rounds, repeats, pairsPerCell, populationSize, adaptive, loyalPerClan,
            artifacts = frozen.Artifacts.Select(OmegaResearchRun.HashFile).ToArray(),
            rosters = entries.Select(OmegaEvidence.DescribeDeck).ToArray(), runtime = OmegaEvidence.RuntimeIdentity() };
        using var lease = new OmegaDuelJournal(identityPath, OmegaEvidence.Fingerprint(inputs));
        OmegaResearchRun.WriteJson(Path.Combine(identityPath, "inputs.json"), inputs);
        var initialJobs = cells.SelectMany((cell, index) => Enumerable.Range(0, pairsPerCell).Select(pair =>
            new OmegaPairJob(entries[cell.I], entries[cell.J], Seeds.Combine(seed, index * pairsPerCell + pair)))).ToArray();
        for (int cell = 0; cell < cells.Length; cell++) samples[cell] = new double?[pairsPerCell];
        int invalidMatrix = 0;
        var initialCache = new ConcurrentDictionary<(string A, string B), List<double>>();
        OmegaPairEvaluation.Run(pools, encoder, profiles, net, initialJobs, 0, 900, initialCache,
            evidenceRoot, "initial-matrix", ref invalidMatrix, default, onBlock: block =>
        {
            samples[block.Index / pairsPerCell][block.Index % pairsPerCell] = block.Winners.All(Valid)
                ? block.Winners.Average(Score) : null;
        });
        var matrix = Matrix(null);
        var equilibrium = matrix == null ? null : MetaEcologySolver.Solve(slots, matrix);
        var bootstrap = new List<EcologyEquilibrium>();
        if (matrix != null)
        {
            for (int i = 0; i < 100 && pairsPerCell >= 2; i++)
                bootstrap.Add(MetaEcologySolver.Solve(slots, Matrix(rng), iterations: 1000));
        }
        var shares = settings.Ais.ToDictionary(x => x.LeaderClan, x =>
        {
            var dist = bootstrap.Select(b => b.ClanShares[x.LeaderClan]).Order().ToArray();
            return dist.Length == 0 ? null : new[] { dist[2], dist[97] };
        });

        var repetitions = new List<object>();
        int invalid = 0;
        for (int repeat = 0; repeat < repeats; repeat++)
        {
            int repeatSeed = Seeds.Combine(seed, 100000 + repeat);
            var players = Enumerable.Range(0, populationSize).Select(i => new Player(i,
                i < adaptive ? -1 : (i - adaptive) / loyalPerClan,
                new Random(Seeds.Combine(repeatSeed, i)), entries)).ToArray();
            var draw = new Random(repeatSeed);
            var history = new List<object>();
            int[] byes = Enumerable.Range(0, populationSize).OrderBy(_ => draw.Next()).ToArray();
            for (int round = 0; round < rounds; round++)
            {
                // Every participant commits before receiving any results from this round.
                var selected = players.Select(p => p.Choose(generators)).ToArray();
                int bye = populationSize % 2 == 0 ? -1 : byes[round % byes.Length];
                var order = players.Where(p => p.Id != bye).OrderBy(_ => draw.Next()).ToArray();
                var games = new (int P0, int P1, int Winner, int Seed, int First)[order.Length / 2];
                int[] seeds = games.Select(_ => draw.Next()).ToArray();
                var schedule = games.Select((_, g) =>
                {
                    int p0 = order[2 * g].Id, p1 = order[2 * g + 1].Id;
                    return new OmegaScheduleBlock(g, seeds[g], selected[p0].Key, selected[p1].Key,
                        selected[p0].Deck.LeaderClan, selected[p1].Deck.LeaderClan);
                }).ToArray();
                var roundInputs = new { repeat, round, schedule, rosters = selected.Select(OmegaEvidence.DescribeDeck).ToArray() };
                string roundDirectory = Path.Combine(evidenceRoot, "rounds", $"{repeat:D4}-{round:D6}", OmegaEvidence.Fingerprint(roundInputs));
                using var journal = new OmegaDuelJournal(roundDirectory, OmegaEvidence.Fingerprint(roundInputs), gamesPerBlock: 1);
                OmegaResearchRun.WriteJson(Path.Combine(roundDirectory, "inputs.json"), roundInputs);
                Parallel.ForEachAsync(Enumerable.Range(0, workers), new ParallelOptions { MaxDegreeOfParallelism = workers }, async (w, token) =>
                {
                    for (int g = w; g < games.Length; g += workers)
                    {
                        int p0 = order[2 * g].Id, p1 = order[2 * g + 1].Id;
                        int first = (g + round) & 1;
                        var block = journal.Restore(schedule[g]);
                        if (block == null)
                        {
                            var watch = Stopwatch.StartNew();
                            int winner = await Play(w, selected[p0], selected[p1], seeds[g], first).ConfigureAwait(false);
                            block = new(g, seeds[g], selected[p0].Key, selected[p1].Key,
                                schedule[g].ClanA, schedule[g].ClanB, [winner], watch.Elapsed.TotalSeconds);
                            journal.Commit(block);
                        }
                        games[g] = (p0, p1, block.Winners[0], seeds[g], first);
                    }
                }).GetAwaiter().GetResult();
                foreach (var g in games)
                {
                    if (!Valid(g.Winner)) { invalid++; continue; }
                    players[g.P0].Observe(selected[g.P0], Score(g.Winner));
                    players[g.P1].Observe(selected[g.P1], 1 - Score(g.Winner));
                }
                history.Add(new
                {
                    round, bye,
                    players = players.Select((p, i) => new { p.Id, loyalClan = p.Clan < 0 ? null : entries[p.Clan].Deck.LeaderClan,
                        deck = selected[i].Key, clan = selected[i].Deck.LeaderClan }).ToArray(),
                    games = games.Select(g => new { g.P0, g.P1, g.Winner, g.Seed, g.First }).ToArray()
                });
            }
            repetitions.Add(new { repeatSeed, history,
                decks = players.SelectMany(p => p.KnownDecks).DistinctBy(x => x.Key).Select(x => new { x.Key, x.Deck }).ToArray() });
        }

        OmegaResearchRun.WriteJson(Path.Combine(run, "population-report.json"), new
        {
            protocol = "omega-population-v1", seed, rounds, repeats, workers, pairsPerCell, populationSize, adaptive, loyalPerClan,
            weightsSha256 = OmegaResearchRun.HashFile(modelPath), elapsedSeconds = timer.Elapsed.TotalSeconds,
            actualBackend = net.BackendName, inferenceCounters = (net as ManagedCudaInferencer)?.Counters,
            invalidMatrixPairs = invalidMatrix, evidenceRoot,
            entries = entries.Select(d => new { d.Key, d.Deck }),
            cells = cells.Select((c, i) => new { c.I, c.J, pairedScores = samples[i] }),
            equilibrium, bootstrappedClanShares = shares, invalidPopulationGames = invalid, repetitions
        });
        frozen.RequireHealthy();
        ProgressDocLogger.Log("", $"Population study {run}");
        return invalid == 0 && equilibrium != null ? 0 : 1;

        double[,] Matrix(Random resample)
        {
            if (samples.Any(x => x.Any(y => !y.HasValue))) return null;
            var data = new double[entries.Length, entries.Length];
            for (int i = 0; i < entries.Length; i++) data[i, i] = 0.5;
            for (int c = 0; c < cells.Length; c++)
            {
                var (i, j) = cells[c];
                var values = samples[c];
                double score = resample == null ? values.Average().Value
                    : Enumerable.Range(0, values.Length).Average(_ => values[resample.Next(values.Length)].Value);
                data[i, j] = score;
                data[j, i] = 1 - score;
            }
            return data;
        }

        async Task<int> Play(int w, Candidate a, Candidate b, int matchSeed, int first)
        {
            var p0 = new GumbelSearchPilot(pools[w], encoder, net, a.Deck, simulationBudget: 0, enableExactLethalVerifier: false);
            var p1 = new GumbelSearchPilot(pools[w], encoder, net, b.Deck, simulationBudget: 0, enableExactLethalVerifier: false);
            var result = await OmegaTrainingPipeline.PlayAndRecordMatchAsync(pools[w], views[w], null, a, b, p0, p1, matchSeed, first).ConfigureAwait(false);
            return result.Winner;
        }
    }

    private static bool Valid(int result) => result is 0 or 1 or -2;
    private static double Score(int result) => result == 0 ? 1 : result == 1 ? 0 : 0.5;

    private sealed class Player(int id, int clan, Random random, Candidate[] initial)
    {
        private readonly Dictionary<string, (double Points, int Games)> _results = new();
        private readonly Dictionary<string, Candidate> _decks = (clan < 0 ? initial : [initial[clan]])
            .ToDictionary(d => d.Key);
        private int _games;
        public int Id => id;
        public int Clan => clan;
        public IEnumerable<Candidate> KnownDecks => _decks.Values;

        public Candidate Choose(DeckFactory[] generators)
        {
            if (random.NextDouble() < 0.15)
            {
                int index = clan < 0 ? random.Next(generators.Length) : clan;
                var parent = _decks.Values.Where(d => d.Deck.LeaderClan == generators[index].LeaderClan)
                    .MaxBy(d => Mean(d.Key));
                var proposal = generators[index].Propose(random, parent);
                if (proposal != null)
                {
                    _decks.TryAdd(proposal.Key, proposal);
                    return proposal;
                }
            }
            return _decks.Values.MaxBy(d =>
            {
                var (_, played) = _results.GetValueOrDefault(d.Key);
                return Mean(d.Key) + 0.2 * Math.Sqrt(Math.Log(2 + _games) / (1 + played)) + random.NextDouble() * 0.005;
            });
        }

        public void Observe(Candidate deck, double points)
        {
            var (score, games) = _results.GetValueOrDefault(deck.Key);
            _results[deck.Key] = (score + points, games + 1);
            _games++;
        }

        private double Mean(string key)
        {
            var (points, games) = _results.GetValueOrDefault(key);
            return (points + 1) / (games + 2);
        }
    }
}
