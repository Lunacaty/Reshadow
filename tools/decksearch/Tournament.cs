using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch;

internal sealed record ScoreCard(int Wins, int Draws, int Losses, int ValidPairs, int InvalidPairs,
    double? Score, double? ScoreLow95, double? ScoreHigh95);
internal sealed record DeckEntryResult(int CardId, string Name, int Count);
internal sealed record OpponentResult(string OpponentAi, string OpponentDeck, ScoreCard Result);
internal sealed record RatedDeck(string Ai, string Key, string LeaderClan, IReadOnlyList<string> ChosenExtraClans, IReadOnlyList<DeckEntryResult> Cards,
    ScoreCard Result, IReadOnlyList<OpponentResult> Matchups);
internal sealed record SearchRound(int Generation, int ProposedDecks, int PlayedGames, int InvalidPairs,
    IReadOnlyList<RatedDeck> Leaders);
internal sealed record GameFailure(string CandidateAi, string CandidateDeck, string OpponentAi, string OpponentDeck,
    int Seed, int FirstPlayer, string Reason);
internal sealed record PolicyTrainingResult(PolicyWeights Used, PolicyWeights Proposed, ScoreCard Validation, int Games,
    IReadOnlyList<ScoreCard> TrainingRounds);
internal sealed record SearchReport(string Pool, int Seed, string[] EnabledPacks, AiSettings[] Profiles,
    int GamesPlayed, int InvalidPairs, IReadOnlyList<SearchRound> Rounds,
    IReadOnlyList<RatedDeck> Finalists, IReadOnlyList<RatedDeck> FinalOpponents, IReadOnlyList<GameFailure> Failures,
    PolicyTrainingResult PolicyTraining);
internal sealed record SearchProgress(string Phase, int Round, int Games, int StageGames, int StageTotal, int InvalidPairs);

internal sealed class Tournament
{
    private readonly SearchSettings _settings;
    private readonly CardPoolRuntime _pool;
    private readonly Arena[] _arenas;
    private readonly DeckFactory[] _factories;
    private readonly List<GameFailure> _failures = new();
    private int _games, _invalidPairs;
    private string _phase;
    private int _round;
    private Action<SearchProgress> _observe;
    private Action<MatchSample> _sample;
    private record PairJob(Candidate Candidate, Candidate Opponent, int Seed, PolicyWeights PolicyA, PolicyWeights PolicyB);
    private record PairResult(GameResult First, GameResult Second);
    private record Rating(Candidate Deck, ScoreCard Score, IReadOnlyList<OpponentResult> Matchups);

    internal Tournament(SearchSettings settings, Func<CardPoolRuntime> load)
    {
        _settings = settings;
        _pool = load();
        _arenas = new[] { new Arena(_pool, settings.MaxDecisions) }
            .Concat(Enumerable.Range(1, settings.Workers - 1).Select(_ => new Arena(load(), settings.MaxDecisions))).ToArray();
        _factories = settings.Ais.Select(ai => new DeckFactory(_pool, _arenas[0].View, ai)).ToArray();
    }

    internal SearchReport Run(Action<string> progress, CancellationToken cancellation,
        Action<SearchProgress> observe = null, Action<MatchSample> sample = null)
    {
        _observe = observe;
        _sample = sample;
        _phase = "preparing";
        Observe(0, 0, 0);
        var random = new Random(_settings.Seed);
        int aiCount = _factories.Length;
        var populations = _factories.Select(factory => Propose(factory, factory.SeedDecks, random)).ToArray();
        var policyTraining = TrainPolicy(populations, progress, cancellation);
        var anchors = populations.Select(x => x.Take(_settings.OpponentsPerAi).ToArray()).ToArray();
        var archives = anchors.Select(x => x.ToList()).ToArray();
        var rounds = new List<SearchRound>();
        var pastLeaders = _factories.Select(_ => new List<Candidate>()).ToArray();
        Candidate[] finalists = Array.Empty<Candidate>();

        for (int round = 0; round < _settings.Generations; round++)
        {
            cancellation.ThrowIfCancellationRequested();
            _phase = "search";
            _round = round + 1;
            var field = populations.SelectMany(x => x).ToArray();
            var opponents = Panel(anchors, archives, random);
            int before = _games, invalidBefore = _invalidPairs;
            var ranked = Evaluate(field, opponents, _settings.ScreeningPairs, Seeds.Combine(_settings.Seed, round), policyTraining.Used, cancellation);
            var survivors = Enumerable.Range(0, aiCount).Select(ai =>
                ranked.Where(r => ReferenceEquals(r.Deck.Ai, _settings.Ais[ai]) && r.Score.InvalidPairs == 0)
                    .Take(_settings.SurvivorsPerAi).Select(r => r.Deck).ToArray()).ToArray();
            for (int ai = 0; ai < aiCount; ai++)
            {
                archives[ai].AddRange(survivors[ai]);
                archives[ai] = archives[ai].DistinctBy(x => x.Key).TakeLast(_settings.SurvivorsPerAi * 5).ToList();
                if (survivors[ai].Length > 0) pastLeaders[ai].Add(survivors[ai][0]);
            }
            rounds.Add(new SearchRound(round + 1, field.Length, _games - before, _invalidPairs - invalidBefore,
                ranked.Where(r => r.Score.InvalidPairs == 0).DistinctBy(r => r.Deck.Ai.Id).Select(Render).ToArray()));
            progress?.Invoke($"第 {round + 1} 轮  {field.Length} 副牌  {_games - before} 局  无效对战对 {_invalidPairs - invalidBefore}");
            finalists = survivors.SelectMany((decks, i) => decks.Concat(pastLeaders[i].AsEnumerable().Reverse())
                .DistinctBy(x => x.Key).Take(_settings.SurvivorsPerAi * 2)).ToArray();
            if (round + 1 < _settings.Generations)
                populations = _factories.Select((factory, i) => Propose(factory, survivors[i], random)).ToArray();
        }

        var finalPanel = Panel(anchors, archives, random);
        _phase = "final";
        _round = 0;
        var final = Evaluate(finalists, finalPanel, _settings.FinalPairs, Seeds.Combine(_settings.Seed, int.MaxValue), policyTraining.Used, cancellation);
        progress?.Invoke($"复验完成  {final.Length} 副入围牌  累计 {_games} 局");
        return new SearchReport(_pool.PoolId, _settings.Seed, _pool.EnabledPackIds.Order().ToArray(), _settings.Ais,
            _games, _invalidPairs, rounds, final.Select(Render).ToArray(),
            finalPanel.Select(deck => Render(new Rating(deck, null, Array.Empty<OpponentResult>()))).ToArray(), _failures, policyTraining);
    }

    private PolicyTrainingResult TrainPolicy(Candidate[][] populations, Action<string> progress, CancellationToken cancellation)
    {
        var baseline = PolicyWeights.Baseline;
        var champion = baseline;
        var rounds = new List<ScoreCard>();
        if (_settings.PolicyTrainingRounds == 0) return new(baseline, null, null, 0, rounds);

        var usable = populations.Where(p => p.Length > 1 && p[0].Ai.Pilot == PilotKind.Tactical).ToArray();
        if (usable.Length == 0)
        {
            progress?.Invoke("策略训练需要至少一个战术 AI 组拥有两副不同的合法构筑。使用初始策略。");
            return new(baseline, null, null, 0, rounds);
        }
        var train = usable.Select(p => p[0]).ToArray();
        var heldOut = usable.Select(p => p[1]).ToArray();
        int seed = Seeds.Combine(_settings.Seed, int.MinValue);
        var random = new Random(seed);

        _phase = "training";
        for (int round = 0; round < _settings.PolicyTrainingRounds; round++)
        {
            _round = round + 1;
            var mutated = Enumerable.Range(0, 4).Select(_ => champion.Mutate(random)).ToArray();
            var evaluated = mutated.Select((candidate, index) => (candidate, score: Duel(train, candidate, champion,
                Seeds.Combine(seed, round), _settings.PolicyTrainingPairs, index, mutated.Length))).ToArray();
            var best = evaluated.OrderBy(x => x.score.InvalidPairs != 0).ThenByDescending(x => x.score.Score).First();
            rounds.Add(best.score);
            if (best.score.InvalidPairs == 0 && best.score.Score > .5) champion = best.candidate;
            progress?.Invoke($"策略训练第 {round + 1} 轮  最佳变体对当前策略得分 {best.score.Score:P1}");
        }

        if (champion == baseline) return new(baseline, null, null, _games, rounds);
        _phase = "policyValidation";
        _round = 0;
        var validation = Duel(heldOut, champion, baseline, Seeds.Combine(seed, int.MaxValue), _settings.PolicyTrainingPairs * 2);
        bool promoted = validation.InvalidPairs == 0 && validation.ScoreLow95 > .5;
        progress?.Invoke($"策略复验得分 {validation.Score:P1}  {(promoted ? "采用训练策略" : "使用初始策略")}");
        return new(promoted ? champion : baseline, champion, validation, _games, rounds);

        ScoreCard Duel(Candidate[] panel, PolicyWeights challenger, PolicyWeights opponent, int duelSeed, int pairs,
            int batch = 0, int batches = 1)
        {
            var jobs = panel.SelectMany((deck, i) => Enumerable.Range(0, pairs).Select(pair =>
                new PairJob(deck, deck, Seeds.Combine(duelSeed, i * pairs + pair), challenger, opponent))).ToArray();
            var result = PlayPairs(jobs, cancellation, jobs.Length * 2 * batch, jobs.Length * 2 * batches);
            var score = Score(result);
            _invalidPairs += score.InvalidPairs;
            for (int i = 0; i < result.Length && _failures.Count < 40; i++) RecordFailures(jobs[i], result[i]);
            return score;
        }
    }

    private Candidate[] Propose(DeckFactory factory, Candidate[] parents, Random rng)
    {
        if (parents.Length > _settings.PopulationPerAi)
            throw new ArgumentException("初始构筑数量超过每组种群大小 populationPerAi。");
        var result = parents.ToDictionary(x => x.Key);
        int budget = _settings.PopulationPerAi * 45;
        while (result.Count < _settings.PopulationPerAi && budget-- > 0)
        {
            // 新随机牌组始终有入口，即使候选与当前冠军的打法完全不同。
            var parent = parents.Length > 0 && rng.NextDouble() < .80 ? parents[rng.Next(parents.Length)] : null;
            var candidate = factory.Propose(rng, parent);
            if (candidate != null) result.TryAdd(candidate.Key, candidate);
        }
        if (result.Count != 0) return result.Values.ToArray();
        throw new InvalidOperationException($"职业 {factory.LeaderClan} 在 {factory.EligibleCount} 张候选中"
            + "未找到合法构筑。请检查该 AI 的选卡范围、必带牌和赛制张数。");
    }

    private Candidate[] Panel(Candidate[][] anchors, List<Candidate>[] archives, Random rng)
        => archives.SelectMany((pool, i) =>
        {
            var historical = pool.Where(x => !anchors[i].Any(a => a.Key == x.Key))
                .OrderBy(_ => rng.Next()).Take(_settings.OpponentsPerAi);
            return anchors[i].Take(1).Concat(historical).Concat(anchors[i].Skip(1))
                .DistinctBy(c => c.Key).Take(_settings.OpponentsPerAi);
        }).ToArray();

    private PairResult[] PlayPairs(IReadOnlyList<PairJob> jobs, CancellationToken cancellation,
        int stageOffset = 0, int stageTotal = 0, int sampleIndex = -1)
    {
        var results = new PairResult[jobs.Count];
        int done = 0, invalid = 0;
        var publish = new object();
        int total = stageTotal > 0 ? stageTotal : jobs.Count * 2;
        Observe(0, total, 0, stageOffset);
        Parallel.For(0, Math.Min(jobs.Count, _arenas.Length), new ParallelOptions { CancellationToken = cancellation },
            worker =>
            {
                for (int i = worker; i < jobs.Count; i += _arenas.Length)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var job = jobs[i];
                    var arena = _arenas[worker];
                    var frames = i == sampleIndex ? new List<ReplayFrame>() : null;
                    results[i] = new PairResult(
                        arena.Play(job.Candidate, job.Opponent, job.Seed, 0, job.PolicyA, job.PolicyB, frames, cancellation),
                        arena.Play(job.Candidate, job.Opponent, job.Seed, 1, job.PolicyA, job.PolicyB, cancellation: cancellation));
                    if (frames != null)
                        _sample(new MatchSample(job.Candidate.Ai.Id, job.Opponent.Ai.Id, job.Seed,
                            results[i].First.Winner, results[i].First.Error, frames));
                    if (_observe != null)
                    {
                        lock (publish)
                        {
                            if (results[i].First.Error != null || results[i].Second.Error != null) invalid++;
                            if (++done == jobs.Count || done == 1 || done % 4 == 0)
                                Observe(done * 2, total, invalid, stageOffset);
                        }
                    }
                }
            });
        _games += jobs.Count * 2;
        return results;
    }

    private void Observe(int games, int total, int invalid, int offset = 0)
        => _observe?.Invoke(new SearchProgress(_phase, _round, _games + games, offset + games, total, _invalidPairs + invalid));

    private Rating[] Evaluate(Candidate[] decks, Candidate[] opponents, int pairCount, int stageSeed,
        PolicyWeights policy, CancellationToken cancellation)
    {
        var jobs = new List<PairJob>();
        foreach (var deck in decks)
            for (int foe = 0; foe < opponents.Length; foe++)
                for (int pair = 0; pair < pairCount; pair++)
                    jobs.Add(new PairJob(deck, opponents[foe], Seeds.Combine(stageSeed, foe * pairCount + pair), policy, policy));
        int sampleIndex = _phase == "final" && _sample != null && jobs.Count > 0
            ? Math.Max(0, jobs.FindIndex(job => job.Candidate.Ai.Id != job.Opponent.Ai.Id)) : -1;
        var results = PlayPairs(jobs, cancellation, sampleIndex: sampleIndex);
        var ratings = new List<Rating>();
        for (int deck = 0; deck < decks.Length; deck++)
        {
            var matchups = new List<OpponentResult>();
            var whole = new List<PairResult>();
            for (int foe = 0; foe < opponents.Length; foe++)
            {
                int start = (deck * opponents.Length + foe) * pairCount;
                var series = results.AsSpan(start, pairCount).ToArray();
                whole.AddRange(series);
                var score = Score(series);
                _invalidPairs += score.InvalidPairs;
                matchups.Add(new OpponentResult(opponents[foe].Ai.Id, opponents[foe].Key, score));
                for (int k = 0; k < series.Length && _failures.Count < 40; k++) RecordFailures(jobs[start + k], series[k]);
            }
            ratings.Add(new Rating(decks[deck], Score(whole), matchups));
        }
        return ratings.OrderBy(r => r.Score.InvalidPairs != 0).ThenByDescending(r => r.Score.Score)
            .ThenBy(r => r.Deck.Ai.Id, StringComparer.Ordinal).ThenBy(r => r.Deck.Key, StringComparer.Ordinal).ToArray();
    }

    private void RecordFailures(PairJob job, PairResult pair)
    {
        Save(pair.First, 0);
        Save(pair.Second, 1);

        void Save(GameResult result, int first)
        {
            if (result.Error != null && _failures.Count < 40)
                _failures.Add(new GameFailure(job.Candidate.Ai.Id, job.Candidate.Key, job.Opponent.Ai.Id,
                    job.Opponent.Key, job.Seed, first, result.Error));
        }
    }

    private static ScoreCard Score(IEnumerable<PairResult> series)
    {
        int wins = 0, draws = 0, losses = 0, invalid = 0;
        var samples = new List<double>();
        foreach (var pair in series)
        {
            if (pair.First.Error != null || pair.Second.Error != null)
            {
                invalid++;
                continue;
            }
            samples.Add((Value(pair.First) + Value(pair.Second)) / 2);
        }
        if (samples.Count == 0) return new ScoreCard(0, 0, 0, 0, invalid, null, null, null);
        double mean = samples.Average();
        // 每对先后手结果合为一个 [0,1] 样本；Hoeffding 界也覆盖全胜、全负的小样本。
        double? radius = samples.Count < 2 ? null
            : Math.Sqrt(Math.Log(40) / (2 * samples.Count));
        return new ScoreCard(wins, draws, losses, samples.Count, invalid, mean,
            radius is { } r ? Math.Max(0, mean - r) : null, radius is { } s ? Math.Min(1, mean + s) : null);

        double Value(GameResult result)
        {
            if (result.Winner == 0) { wins++; return 1; }
            if (result.Winner == 1) { losses++; return 0; }
            draws++;
            return .5;
        }
    }

    private RatedDeck Render(Rating rate)
        => new(rate.Deck.Ai.Id, rate.Deck.Key, rate.Deck.Deck.LeaderClan, rate.Deck.Deck.ChosenExtraClans, rate.Deck.Deck.Cards.Select(x =>
        {
            var card = _pool.AllCards[x.cardId];
            return new DeckEntryResult(x.cardId, Arena.CardName(card), x.count);
        }).ToArray(), rate.Score, rate.Matchups);
}
