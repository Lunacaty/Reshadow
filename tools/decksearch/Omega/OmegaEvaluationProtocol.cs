namespace ShadowverseFan.DeckSearch.Omega;

public sealed record OmegaScheduleBlock(int Index, int Seed, string DeckA, string DeckB, string ClanA, string ClanB);
public sealed record OmegaStratum(string ClanA, string ClanB, int RequestedBlocks, int ValidBlocks, double? Mean);

internal static class OmegaEvaluationProtocol
{
    internal const string Version = "four-game-clan-strata-v3";
    internal const string ConfidenceMethod = "stratified-weighted-hoeffding-95";
    internal const string FinalPolicy = "4B-终审 最终裸网络 vs 旧贪心";
    internal const string Stage4Policy = "4B Stage4 裸网络 vs 旧贪心";
    internal const string Teacher = "5A ReshadowZero vs 集束教师(w5,d4)";
    internal const string Mask = "5C seen-card ID ablation";

    internal static int AuditReport(string path)
    {
        var report = System.Text.Json.JsonSerializer.Deserialize<OmegaTrainingReport>(File.ReadAllText(path), SearchSettings.JsonOptions)
            ?? throw new InvalidDataException("The report is empty.");
        var duels = new[] { report.PureNetVsLegacyGreedy, report.ReshadowZeroVsLegacyGreedy,
            report.ReshadowZeroVsPureNet, report.ReshadowZeroVsShallowTeacher, report.ZeroShotAstMaskedVsFullNet };
        foreach (var duel in duels)
        {
            if (duel?.Blocks is not { Count: > 0 }) throw new InvalidDataException("A reported duel has no raw blocks.");
            var valid = duel.Blocks.Where(b => b.Winners.Length == 4 && b.Winners.All(IsValid)).ToArray();
            var outcomes = valid.SelectMany(b => b.Winners).ToArray();
            if (outcomes.Length != duel.Games || outcomes.Count(w => w == 0) != duel.Wins ||
                outcomes.Count(w => w == 1) != duel.Losses || outcomes.Count(w => w == -2) != duel.Draws ||
                duel.Blocks.Sum(b => b.Winners.Count(w => !IsValid(w))) != duel.InvalidGames)
                throw new InvalidDataException($"Raw scores disagree with the report: {duel.Challenger} vs {duel.Defender}");
            if (report.ProtocolVersion == null &&
                EmpiricalBernstein.Compute(valid.Select(b => b.Winners.Average(Score)).ToArray()) != duel.Interval)
                throw new InvalidDataException($"Historical interval mismatch: {duel.Challenger} vs {duel.Defender}");
        }
        var gates = new[] { BeliefGate(report.Stage4BootstrapMetrics), DuelGate(Stage4Policy, report.Stage4PureNetVsLegacy),
            DuelGate(FinalPolicy, report.PureNetVsLegacyGreedy), DuelGate(Teacher, report.ReshadowZeroVsShallowTeacher),
            TacticsGate(report), DuelGate(Mask, report.ZeroShotAstMaskedVsFullNet) };
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(gates, SearchSettings.JsonOptions));
        return 0;
    }

    internal static OmegaScheduleBlock[] BuildSchedule(
        IReadOnlyList<Candidate> decks, int count, int firstBlock, int seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstBlock);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var groups = decks.GroupBy(d => d.Deck.LeaderClan, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.OrderBy(d => d.Key, StringComparer.Ordinal).ToArray()).ToArray();
        if (groups.Length == 0 || decks.Select(d => d.Key).Distinct().Count() != decks.Count)
            throw new ArgumentException("The schedule requires nonempty, uniquely keyed decks.", nameof(decks));
        var cells = (from a in Enumerable.Range(0, groups.Length)
                     from b in Enumerable.Range(a, groups.Length - a)
                     select (A: groups[a], B: groups[b])).ToArray();
        var schedule = new OmegaScheduleBlock[count];
        for (int i = 0; i < count; i++)
        {
            int index = checked(firstBlock + i);
            int cellIndex = index % cells.Length;
            var (a, b) = cells[cellIndex];
            int blockSeed = Seeds.Combine(seed, index);
            var rng = new Random(Seeds.Combine(blockSeed, 671));
            int ai = rng.Next(a.Length);
            int bi = ReferenceEquals(a, b) && b.Length > 1
                ? (ai + 1 + rng.Next(b.Length - 1)) % b.Length
                : rng.Next(b.Length);
            schedule[i] = new(index, blockSeed, a[ai].Key, b[bi].Key,
                a[ai].Deck.LeaderClan, b[bi].Deck.LeaderClan);
        }
        return schedule;
    }

    internal static (BernsteinInterval Interval, OmegaStratum[] Strata, bool Complete)
        Summarize(IReadOnlyList<OmegaDuelBlock> blocks, int expectedStrata, bool legacyInterval = false)
    {
        var strataData = blocks.GroupBy(b => (b.ClanA, b.ClanB)).Select(g =>
        {
            var scores = g.Where(b => b.Winners.Length == 4 && b.Winners.All(IsValid))
                .Select(b => b.Winners.Average(Score)).ToArray();
            double? sMean = scores.Length == 0 ? null : scores.Average();
            double sVar = scores.Length >= 2
                ? scores.Sum(x => (x - sMean!.Value) * (x - sMean!.Value)) / (scores.Length - 1)
                : 0.25;
            return (Stratum: new OmegaStratum(g.Key.ClanA, g.Key.ClanB, g.Count(), scores.Length, sMean), Variance: sVar);
        }).ToArray();
        var strata = strataData.Select(x => x.Stratum).ToArray();
        var observed = strataData.Where(s => s.Stratum.Mean.HasValue).ToArray();
        int n = observed.Sum(s => s.Stratum.ValidBlocks);
        double mean = observed.Length == 0 ? 0.5 : observed.Average(s => s.Stratum.Mean.Value);
        bool complete = strata.Length == expectedStrata && observed.Length == expectedStrata;
        if (!complete) return (new(n, mean, 0, 0, 1), strata, false);

        double invS2 = 1.0 / ((double)expectedStrata * expectedStrata);
        double varOfMean = observed.Sum(s => s.Variance / s.Stratum.ValidBlocks) * invS2;
        double sumSquaredWeights = observed.Sum(s => 1.0 / s.Stratum.ValidBlocks) * invS2;
        // Each independent block has a bounded mean in [0, 1] and a fixed
        // weight of 1 / (strata * blocks in its stratum).
        double radius = Math.Sqrt(Math.Log(40.0) * sumSquaredWeights / 2.0);
        if (legacyInterval)
        {
            double maxWeight = observed.Max(s => 1.0 / (expectedStrata * s.Stratum.ValidBlocks));
            double logTerm = Math.Log(60.0);
            double historicalRadius = Math.Sqrt(2.0 * Math.Max(0.0, varOfMean) * logTerm)
                + (7.0 / 3.0) * maxWeight * logTerm;
            radius = Math.Min(radius, historicalRadius);
        }
        return (new(n, mean, varOfMean, Math.Max(0, mean - radius), Math.Min(1, mean + radius)), strata, true);
    }

    internal static int BlocksForHoeffdingRadius(int strata, double radius)
    {
        if (strata < 1 || !(radius > 0 && radius < .5))
            throw new ArgumentOutOfRangeException(nameof(radius));
        return checked(strata * (int)Math.Ceiling(Math.Log(40) / (2 * strata * radius * radius)));
    }

    internal static GateOutcome DuelGate(string gate, AblationMatchupSummary duel)
    {
        string requirement = gate switch
        {
            Teacher => "mean > 0.58 and 95% lower > 0.53",
            Mask => "95% lower >= 0.47",
            Stage4Policy or FinalPolicy => "95% lower >= 0.75",
            _ => throw new ArgumentOutOfRangeException(nameof(gate))
        };
        var ci = duel?.Interval;
        string status;
        if (ci == null || ci.Pairs == 0 && duel.InvalidGames == 0) status = "missing-evidence";
        else if (duel.InvalidGames != 0 || duel.Games != duel.RequestedGames) status = "invalid-run";
        else if (duel.Strata != null && !Recomputes(duel)) status = "invalid-run";
        else if (duel.CompleteCoverage == false ||
            gate != Mask && duel.Strata != null && duel.Strata.Count != 28)
            status = "insufficient-precision";
        else if (gate == Teacher)
            status = ci.Mean > 0.58 && ci.Low95 > 0.53 ? "passed" :
                ci.High95 <= 0.58 ? "failed" : "insufficient-precision";
        else
        {
            double threshold = gate == Mask ? 0.47 : 0.75;
            status = ci.Low95 >= threshold ? "passed" :
                ci.High95 < threshold ? "failed" : "insufficient-precision";
        }
        return Outcome(gate, requirement, ci?.Mean, status);
    }

    private static bool Recomputes(AblationMatchupSummary duel)
    {
        if (duel.Blocks is not { Count: > 0 } || duel.Blocks.Count * 4 != duel.RequestedGames ||
            duel.Blocks.Select(b => b.Index).Distinct().Count() != duel.Blocks.Count ||
            duel.Blocks.Any(b => b.Winners is not { Length: 4 } ||
                b.Winners.Any(w => !IsValid(w)) || string.CompareOrdinal(b.ClanA, b.ClanB) > 0))
            return false;
        int clans = duel.Strata.SelectMany(s => new[] { s.ClanA, s.ClanB }).Distinct().Count();
        if (duel.ConfidenceMethod != null && duel.ConfidenceMethod != ConfidenceMethod) return false;
        var (interval, strata, complete) = Summarize(duel.Blocks, clans * (clans + 1) / 2,
            legacyInterval: duel.ConfidenceMethod == null);
        // An incomplete prefix may use a clan panel larger than the clans we can infer from its raw blocks.
        if (duel.CompleteCoverage == false)
            return strata.SequenceEqual(duel.Strata) && duel.Interval.Low95 == 0 && duel.Interval.High95 == 1;
        return complete && duel.Interval == interval && strata.SequenceEqual(duel.Strata);
    }

    internal static GateOutcome BeliefGate(System.Text.Json.JsonElement metrics)
    {
        const string name = "4A 职业条件信念诊断";
        const string requirement = "超过职业均匀和训练频率，至少 256 个验证局面";
        if (metrics.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !metrics.TryGetProperty("beliefRecall", out var belief) ||
            belief.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !belief.TryGetProperty("modelTop10Recall", out var model) ||
            !belief.TryGetProperty("clanUniformTop10Recall", out var clan) ||
            !belief.TryGetProperty("trainFrequencyTop10Recall", out var frequency) ||
            !belief.TryGetProperty("samples", out var samples))
            return Outcome(name, requirement, null, "missing-evidence");
        double score = model.GetDouble() - Math.Max(clan.GetDouble(), frequency.GetDouble());
        return Outcome(name, requirement, score,
            samples.GetInt32() < 256 ? "insufficient-precision" : score > 0 ? "passed" : "failed");
    }

    internal static GateOutcome TacticsGate(int passed, int total) =>
        Outcome("5B 12道标准战术残局通过数", "== 12", passed,
            total != 12 ? "invalid-run" : passed == 12 ? "passed" : "failed");

    internal static GateOutcome TacticsGate(OmegaTrainingReport report) => report.TacticalEvidence == null
        ? TacticsGate(report.TacticalPuzzlesPassed, report.TacticalPuzzlesTotal)
        : TacticsGate(report.TacticalEvidence);

    internal static GateOutcome TacticsGate(TacticalReview review)
    {
        const string name = "5B terminal-outcome-v1";
        if (review == null) return Outcome(name, "six terminal outcomes", null, "missing-evidence");
        if (review.Protocol != "terminal-outcome-v1" || review.ExecutableSha256?.Length != 64 ||
            review.RulesSha256?.Length != 64 || review.TerminalCases == null ||
            !review.TerminalCases.Keys.Order().SequenceEqual(TacticalBenchmarkSuite.TerminalCaseIds.Order()))
            return Outcome(name, "six terminal outcomes", null, "invalid-run");
        int passed = review.TerminalCases.Count(pair => pair.Value != null &&
            pair.Value.Viewer == (pair.Key == "P09" ? 1 : 0) && pair.Value.Winner == pair.Value.Viewer &&
            pair.Value.ExecutedSteps is { Length: > 0 } steps && steps.All(s => !string.IsNullOrWhiteSpace(s)));
        return Outcome(name, "six terminal outcomes", passed, passed == 6 ? "passed" : "failed");
    }

    private static GateOutcome Outcome(string name, string requirement, double? measured, string status) =>
        new(name, requirement, measured, status == "passed", status);

    internal static bool IsValid(int winner) => winner is 0 or 1 or -2;
    internal static double Score(int winner) => winner == 0 ? 1 : winner == -2 ? 0.5 : 0;
}
