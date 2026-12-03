using System.Text.Json;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class OmegaExposureAudit
{
    internal static bool GradientIsolationComplete(JsonElement audit, IReadOnlySet<int> heldOutCards)
    {
        return audit.TryGetProperty("gradientIsolationProtocol", out var protocol) &&
            protocol.GetString() == "heldout-candidate-gradient-v1" &&
            audit.TryGetProperty("gradientIsolationStatus", out var status) && status.GetString() == "passed" &&
            audit.TryGetProperty("heldOutCardIds", out var cards) && cards.ValueKind == JsonValueKind.Array &&
            heldOutCards.Count > 0 && heldOutCards.SetEquals(cards.EnumerateArray().Select(c => c.GetInt32()));
    }

    internal static bool CoreIsolationComplete(JsonElement audit, int[][] combinations)
    {
        if (!audit.TryGetProperty("coreIsolationStatus", out var status) || status.GetString() != "passed" ||
            !audit.TryGetProperty("heldOutCoreCombinations", out var declared) || declared.ValueKind != JsonValueKind.Array ||
            !audit.TryGetProperty("heldOutCoreExposures", out var exposures) || exposures.ValueKind != JsonValueKind.Array)
            return false;
        string Key(IEnumerable<int> core) => string.Join(",", core.Distinct().Order());
        string JsonKey(JsonElement core)
        {
            if (core.ValueKind != JsonValueKind.Array) return null;
            var cards = new List<int>();
            foreach (var item in core.EnumerateArray())
                if (item.TryGetInt32(out int card)) cards.Add(card); else return null;
            return cards.Distinct().Count() >= 2 ? Key(cards) : null;
        }
        var expected = combinations.Select(Key).ToHashSet(StringComparer.Ordinal);
        var actual = declared.EnumerateArray().Select(JsonKey).ToArray();
        var measured = exposures.EnumerateArray().ToArray();
        return expected.Count > 0 && actual.Length == expected.Count && expected.SetEquals(actual) &&
            measured.Length == expected.Count && measured.All(core => core.ValueKind == JsonValueKind.Object &&
                core.TryGetProperty("coreCardIds", out var cards) && expected.Contains(JsonKey(cards)) &&
                core.TryGetProperty("rows", out var rows) && rows.TryGetInt32(out int count) && count == 0 &&
                core.TryGetProperty("episodes", out var episodes) && episodes.TryGetInt32(out int n) && n == 0) &&
            expected.SetEquals(measured.Select(core => JsonKey(core.GetProperty("coreCardIds"))));
    }

    internal static bool IsComplete(JsonElement audit, string candidate, string checkpoint, string roster, string vocabulary)
    {
        if (!audit.TryGetProperty("protocol", out var protocol) ||
            protocol.GetString() != "omega-training-exposure-audit-v1") return false;
        bool Matches(string key, string expected) => audit.TryGetProperty(key, out var digest) &&
            string.Equals(digest.GetString(), expected, StringComparison.OrdinalIgnoreCase);
        return audit.TryGetProperty("status", out var status) && status.GetString() == "passed" &&
            Matches("candidateSha256", candidate) && Matches("checkpointSha256", checkpoint) &&
            Matches("trainingRosterSha256", roster) && Matches("vocabularySha256", vocabulary) &&
            audit.TryGetProperty("trajectories", out var trajectories) && trajectories.ValueKind == JsonValueKind.Object &&
            trajectories.EnumerateObject().Any() && audit.TryGetProperty("learnerLineage", out var lineage) &&
            lineage.ValueKind == JsonValueKind.Object && lineage.EnumerateObject().Any();
    }
}
