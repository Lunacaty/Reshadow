using System.Text.Json;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class OmegaModelRegistry
{
    internal static (string Checkpoint, string Weights) Resolve(string root)
    {
        string models = Path.Combine(root, "tools", "decksearch", "models");
        string pointer = Path.Combine(models, "omega-active.json");
        if (!File.Exists(pointer))
            return (Path.Combine(models, "sv2_01_omega.pt"), Path.Combine(models, "sv2_01_omega.rnet"));
        using var doc = JsonDocument.Parse(File.ReadAllText(pointer));
        var info = doc.RootElement;
        string checkpoint = info.GetProperty("checkpoint").GetString()!;
        string weights = info.GetProperty("rnet").GetString()!;
        if (!File.Exists(checkpoint) || !File.Exists(weights))
            throw new FileNotFoundException("The active Omega checkpoint is missing.");
        return (checkpoint, weights);
    }

    public static int Promote(string candidatePath, string transferReportPath)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(candidatePath));
        using var evaluation = JsonDocument.Parse(File.ReadAllText(transferReportPath));
        var candidate = manifest.RootElement;
        var transfer = evaluation.RootElement;
        string weights = candidate.GetProperty("rnet").GetString()!;
        string checkpoint = candidate.GetProperty("checkpoint").GetString()!;
        string digest = OmegaResearchRun.HashFile(weights);
        if (digest != candidate.GetProperty("weightsSha256").GetString()
            || digest != transfer.GetProperty("candidateSha256").GetString()
            || candidate.GetProperty("trainingRosterSha256").GetString() != transfer.GetProperty("trainingRosterSha256").GetString()
            || transfer.GetProperty("referenceSha256").GetString() == digest
            || transfer.GetProperty("protocol").GetString() != "frozen-transfer-v1"
            || transfer.GetProperty("panel").GetProperty("kind").GetString() != "B"
            || transfer.GetProperty("status").GetString() != "passed")
            throw new InvalidOperationException("Promotion requires an independently passing panel B with a distinct reference and matching candidate.");

        string report = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(candidatePath))!, "training-report.json");
        if (OmegaResearchRun.HashFile(report) != candidate.GetProperty("reportSha256").GetString())
            throw new InvalidOperationException("Training report digest does not match the candidate.");
        using var doc = JsonDocument.Parse(File.ReadAllText(report));
        var metrics = doc.RootElement;
        var duel = metrics.GetProperty("reshadowZeroVsShallowTeacher");
        var interval = duel.GetProperty("interval");
        if (duel.GetProperty("invalidGames").GetInt32() != 0
            || interval.GetProperty("mean").GetDouble() <= 0.58 || interval.GetProperty("low95").GetDouble() <= 0.53
            || metrics.GetProperty("tacticalPuzzlesPassed").GetInt32() != 12)
            throw new InvalidOperationException("Promotion requires the fair teacher and tactical regression gates.");
        if (OmegaResearchRun.HashFile(checkpoint) != candidate.GetProperty("checkpointSha256").GetString())
            throw new InvalidOperationException("Checkpoint digest does not match the candidate.");
        string root = Stage1SelfTest.FindGameRoot();
        string models = Path.Combine(root, "tools", "decksearch", "models");
        Directory.CreateDirectory(models);
        OmegaResearchRun.WriteJson(Path.Combine(models, "omega-active.json"), new
        {
            checkpoint, rnet = weights, weightsSha256 = digest,
            candidateSha256 = OmegaResearchRun.HashFile(candidatePath),
            evaluationSha256 = OmegaResearchRun.HashFile(transferReportPath)
        });
        ProgressDocLogger.Log("", $"Activated checkpoint {digest}");
        return 0;
    }
}
