using System.Security.Cryptography;
using System.Text.Json;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class OmegaEvidence
{
    internal static ShadowverseFan.KernelV3.Packs.ConstructedDeck FrozenDeck(ShadowverseFan.KernelV3.Packs.ConstructedDeck deck)
        => new() { DeckId = DeckKey(deck)[..16], Name = deck.LeaderClan + " frozen roster", PoolId = deck.PoolId,
            LeaderClan = deck.LeaderClan, ChosenExtraClans = (deck.ChosenExtraClans ?? []).Order(StringComparer.Ordinal).ToList(),
            Cards = deck.Cards.GroupBy(c => c.cardId).OrderBy(g => g.Key).Select(g => (g.Key, g.Sum(c => c.count))).ToList() };
    internal static string DeckKey(ShadowverseFan.KernelV3.Packs.ConstructedDeck deck) => Fingerprint(new
    {
        deck.PoolId, deck.LeaderClan,
        chosen = (deck.ChosenExtraClans ?? []).Order(StringComparer.Ordinal).ToArray(),
        cards = deck.Cards.GroupBy(c => c.cardId).OrderBy(g => g.Key)
            .Select(g => new[] { g.Key, g.Sum(c => c.count) }).ToArray()
    });
    internal static object DescribeDeck(Candidate candidate) => new
    {
        candidate.Key, candidate.Deck.PoolId, candidate.Deck.LeaderClan,
        chosenExtraClans = (candidate.Deck.ChosenExtraClans ?? []).Order(StringComparer.Ordinal).ToArray(),
        cards = candidate.Deck.Cards.OrderBy(c => c.cardId).Select(c => new[] { c.cardId, c.count }).ToArray()
    };
    internal static string Fingerprint(object inputs) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs, SearchSettings.JsonOptions)));

    internal static object RuntimeIdentity(IReadOnlySet<string> provenanceOnlyVariables = null) => new
    {
        executable = OmegaResearchRun.HashFile(typeof(OmegaEvidence).Assembly.Location),
        runtime = Environment.Version.ToString(),
        processorCount = Environment.ProcessorCount,
        gc = GC.GetConfigurationVariables(),
        environment = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(k => k.StartsWith("OMEGA_", StringComparison.Ordinal) && !k.Contains("RESUME", StringComparison.Ordinal)
                && !(provenanceOnlyVariables?.Contains(k) ?? false))
            .OrderBy(k => k, StringComparer.Ordinal).ToDictionary(k => k, Environment.GetEnvironmentVariable)
    };

    internal static OmegaDuelJournal OpenDuel(string directory, string challenger, string defender,
        OmegaScheduleBlock[] schedule, IReadOnlyList<string> files, IReadOnlyList<Candidate> decks = null, int gamesPerBlock = 4)
    {
        if (files is not { Count: > 0 }) throw new ArgumentException("Evaluation needs frozen input files.", nameof(files));
        var inputs = new
        {
            protocol = OmegaEvaluationProtocol.Version, challenger, defender, schedule, gamesPerBlock,
            roster = decks?.OrderBy(d => d.Key, StringComparer.Ordinal).Select(DescribeDeck).ToArray(),
            artifacts = files.Select(OmegaResearchRun.HashFile).ToArray(), runtime = RuntimeIdentity()
        };
        string fingerprint = Fingerprint(inputs);
        string resume = Environment.GetEnvironmentVariable("OMEGA_EVALUATION_RESUME_FROM");
        if (resume != null && !Directory.Exists(resume)) throw new DirectoryNotFoundException("Evaluation resume root is missing.");
        string previousRole = resume == null ? null : Path.Combine(resume, "duels", Path.GetFileName(directory));
        bool hasPreviousRole = previousRole != null && Directory.Exists(previousRole);
        string parent = hasPreviousRole ? previousRole : directory;
        string journal = Path.Combine(parent, fingerprint);
        if (hasPreviousRole && !File.Exists(Path.Combine(journal, "identity.json")))
            throw new InvalidDataException("Evaluation resume inputs do not match a saved journal.");
        Directory.CreateDirectory(journal);
        var result = new OmegaDuelJournal(journal, fingerprint, gamesPerBlock);
        try { OmegaResearchRun.WriteJson(Path.Combine(journal, "inputs.json"), inputs); }
        catch { result.Dispose(); throw; }
        ProgressDocLogger.Log("", "Evaluation journal " + journal);
        return result;
    }
}
