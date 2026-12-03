using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>
/// 双臂挑战复用留出牌组和按职业分层的四局对阵协议。每一臂可以指定独立模型。
/// </summary>
internal static class OmegaChallengeStudy
{
    public sealed record PairedBootstrapSummary(
        int BlockCount,
        double MeanDelta,
        double CiLow95,
        double CiHigh95,
        double PracticalMargin,
        string Status);

    public static PairedBootstrapSummary ComputePairedBootstrap(
        IReadOnlyList<double> blockDeltas,
        double practicalMargin = 0.02,
        int resamples = 2000,
        int seed = 713001)
    {
        int n = blockDeltas.Count;
        if (n == 0)
            return new PairedBootstrapSummary(0, 0.0, 0.0, 0.0, practicalMargin, "incomplete");

        double mean = blockDeltas.Average();
        if (n == 1)
            return new PairedBootstrapSummary(1, mean, mean, mean, practicalMargin, "insufficient-precision");

        var rng = new Random(seed);
        var boot = new double[resamples];
        for (int r = 0; r < resamples; r++)
        {
            double s = 0.0;
            for (int i = 0; i < n; i++)
                s += blockDeltas[rng.Next(n)];
            boot[r] = s / n;
        }
        Array.Sort(boot);
        double lo = boot[(int)(0.025 * (resamples - 1))];
        double hi = boot[(int)(0.975 * (resamples - 1))];

        string status = lo > practicalMargin ? "passed"
            : hi <= 0.0 ? "below-margin"
            : "insufficient-precision";
        return new PairedBootstrapSummary(n, Math.Round(mean, 5), Math.Round(lo, 5), Math.Round(hi, 5), practicalMargin, status);
    }

    /// <summary>计算 S2 泛化驾驶差：skill_gap(d) = score(specialist, d) - score(universal, d)。</summary>
    public static double ComputeSkillGap(double specialistScore, double universalScore)
        => specialistScore - universalScore;

    public static int RunFromConfigFile(CardPoolRuntime pool, string configPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
        var config = doc.RootElement;
        string experiment = config.TryGetProperty("experiment", out var name) ? name.GetString() ?? "challenge-dev" : "challenge-dev";
        string output = config.TryGetProperty("outDir", out var directory) ? directory.GetString() : null;
        output ??= Path.Combine(".omega-work", experiment);
        config.TryGetProperty("schedule", out var schedule);
        config.TryGetProperty("report", out var report);
        int seed = IntOption(schedule, "seed", 713001);
        int blocks = IntOption(schedule, "blocks", 28);
        int workers = Math.Clamp(IntOption(schedule, "workers", 4), 1, 32);
        int firstBlock = IntOption(schedule, "firstBlock", 0);
        double margin = report.ValueKind == JsonValueKind.Object && report.TryGetProperty("practicalMargin", out var pm)
            ? pm.GetDouble() : 0.02;
        if (!double.IsFinite(margin) || margin is < 0 or >= 0.5)
            throw new ArgumentOutOfRangeException(nameof(margin));

        string sharedWeights = config.TryGetProperty("rnetPath", out var rp) ? rp.GetString() : null;
        config.TryGetProperty("arms", out var arms);
        var armA = ReadArm(arms, "A", "gumbel", sharedWeights);
        var armB = ReadArm(arms, "B", "history", sharedWeights);
        Directory.CreateDirectory(output);
        OmegaActionAudit.Reset();

        string root = Stage1SelfTest.FindGameRoot();
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        var encoder = new OmegaEncoder(pool);
        var (_, holdout) = OmegaTrainingPipeline.BuildDisjointTrainAndHoldoutDecks(
            pool, pool.ToCardPoolView(), settings, encoder, OmegaTrainingPipeline.SelectHeldOutZeroShotCardIds(pool));
        var pools = new[] { pool }.Concat(Enumerable.Range(1, Math.Min(workers, Math.Max(1, blocks)) - 1)
            .Select(_ => settings.LoadPool(root))).ToArray();
        using var modelA = new NativeSimdInferencer(armA.Weights);
        using var modelB = new NativeSimdInferencer(armB.Weights);
        const bool wideActionCatalog = true;
        var duel = OmegaTrainingPipeline.EvaluatePairedDuel(
            $"B/{armB.Pilot}/{armB.Simulations}", $"A/{armA.Pilot}/{armA.Simulations}",
            pools, holdout, blocks, seed,
            (rt, deck) => CreatePilot(armB, rt, encoder, modelB, deck.Deck),
            (rt, deck) => CreatePilot(armA, rt, encoder, modelA, deck.Deck),
            firstBlock, evidenceDirectory: Path.Combine(output, "paired"), evidenceFiles: [armA.Weights, armB.Weights],
            wideActionCatalog: wideActionCatalog);

        var ci = duel.Interval;
        string status = duel.InvalidGames != 0 || duel.Games != duel.RequestedGames ? "invalid-run"
            : duel.CompleteCoverage != true ? "insufficient-precision"
            : ci.Low95 > 0.5 + margin ? "passed"
            : ci.High95 <= 0.5 + margin ? "below-margin"
            : "insufficient-precision";
        var summary = new
        {
            blockCount = duel.Games / 4, meanDelta = ci.Mean - 0.5,
            ciLow95 = ci.Low95 - 0.5, ciHigh95 = ci.High95 - 0.5,
            practicalMargin = margin, status,
        };
        string outputPath = Path.Combine(output, "analysis.json");
        OmegaResearchRun.WriteJson(outputPath, new
        {
            schema = "challenge-study-analysis-v2",
            protocol = OmegaEvaluationProtocol.Version,
            experiment,
            armA = new { pilot = armA.Pilot, simulations = armA.Simulations, armA.Temperature, weightFingerprint = modelA.WeightFingerprint },
            armB = new { pilot = armB.Pilot, simulations = armB.Simulations, armB.Temperature, weightFingerprint = modelB.WeightFingerprint },
            duel.InvalidGames,
            wideActionCatalog,
            blockDeltas = duel.Blocks.Where(b => b.Winners.All(OmegaEvaluationProtocol.IsValid))
                .Select(b => b.Winners.Average(OmegaEvaluationProtocol.Score) - 0.5).ToArray(),
            duel, summary,
            actionAudit = OmegaActionAudit.ExportSummary(),
        });
        Console.WriteLine($"[challenge-study] {experiment} status={status} delta={summary.meanDelta:+0.0000;-0.0000} CI=[{summary.ciLow95:+0.0000;-0.0000}, {summary.ciHigh95:+0.0000;-0.0000}] -> {outputPath}");
        return status == "passed" ? 0 : 2;
    }

    private sealed record Arm(string Pilot, int Simulations, string Weights, float Temperature);

    private static int IntOption(JsonElement element, string key, int fallback) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value.GetInt32() : fallback;

    private static Arm ReadArm(JsonElement arms, string key, string fallback, string sharedWeights)
    {
        var arm = arms.ValueKind == JsonValueKind.Object && arms.TryGetProperty(key, out var value) ? value : default;
        string pilot = arm.ValueKind == JsonValueKind.Object && arm.TryGetProperty("pilot", out var p)
            ? p.GetString()?.ToLowerInvariant() : fallback;
        if (pilot is not ("gumbel" or "history" or "bare" or "sampled-bare"))
            throw new ArgumentException($"Unknown challenge pilot for arm {key}: {pilot}");
        int simulations = IntOption(arm, "simulations", pilot is "bare" or "sampled-bare" ? 0 : 8);
        if (simulations < 0 || (pilot is "bare" or "sampled-bare") && simulations != 0)
            throw new ArgumentOutOfRangeException(nameof(simulations));
        string weights = arm.ValueKind == JsonValueKind.Object && arm.TryGetProperty("rnetPath", out var path)
            ? path.GetString() : sharedWeights;
        if (string.IsNullOrWhiteSpace(weights) || !File.Exists(weights))
            throw new FileNotFoundException($"Challenge arm {key} needs an existing rnetPath.", weights);
        float temperature = arm.ValueKind == JsonValueKind.Object && arm.TryGetProperty("temperature", out var tempValue)
            ? tempValue.GetSingle() : 1f;
        if (!float.IsFinite(temperature) || temperature < 1e-3f)
            throw new ArgumentOutOfRangeException(nameof(temperature));
        return new Arm(pilot, simulations, Path.GetFullPath(weights), temperature);
    }

    private static IAsyncTacticalAgent CreatePilot(Arm arm, CardPoolRuntime pool, OmegaEncoder encoder,
        IOmegaInferencer model, ConstructedDeck deck) =>
        arm.Pilot == "gumbel"
            ? new GumbelSearchPilot(pool, encoder, model, deck, simulationBudget: arm.Simulations,
                addGumbelNoise: false, enableExactLethalVerifier: false)
            : new OmegaHistoryPilot(encoder, model, simulationBudget: arm.Simulations,
                sampleFromVisitDistribution: arm.Pilot == "sampled-bare", temperature: arm.Temperature);

    internal static ConstructedDeck[] BuildDefaultChallengeDecks(CardPoolRuntime pool)
    {
        var result = new List<ConstructedDeck>();
        foreach (string clanName in OmegaEncoder.CanonicalClans.Skip(1))
        {
            var cards = pool.AllCards.Values
                .Where(c => !c.IsToken && (c.Clan.Name == clanName || c.Clan.Name == "中立"))
                .OrderBy(c => c.BaseCost)
                .ThenBy(c => c.CardId)
                .ToArray();
            if (cards.Length < 14) continue;
            var entries = new List<(int cardId, int count)>();
            int total = 0;
            foreach (var c in cards)
            {
                int take = Math.Min(3, 40 - total);
                if (take <= 0) break;
                entries.Add((c.CardId, take));
                total += take;
            }
            if (total == 40)
            {
                result.Add(new ConstructedDeck
                {
                    DeckId = $"challenge-{clanName}",
                    Name = $"challenge-{clanName}",
                    PoolId = pool.PoolId,
                    LeaderClan = clanName,
                    Cards = entries,
                });
            }
        }
        return result.ToArray();
    }
}
