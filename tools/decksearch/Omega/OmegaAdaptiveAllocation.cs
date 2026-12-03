using System.Security.Cryptography;
using System.Text.Json;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record OmegaAllocationOptions(string Mode, IReadOnlyDictionary<string, double> PairSeconds)
{
    internal static OmegaAllocationOptions Load()
    {
        string mode = Environment.GetEnvironmentVariable("OMEGA_ECOLOGY_ALLOCATION") ?? "uniform";
        if (mode is not ("uniform" or "adaptive")) throw new ArgumentException("Unknown ecology allocation mode.");
        string path = Environment.GetEnvironmentVariable("OMEGA_ALLOCATION_COSTS");
        var costs = path == null ? new Dictionary<string, double>()
            : JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Empty allocation cost table.");
        if (costs.Values.Any(v => !double.IsFinite(v) || v <= 0))
            throw new InvalidDataException("Allocation costs must be positive seconds per pair.");
        return new(mode, costs.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value));
    }

    internal double Cost(string clanA, string clanB)
    {
        string key = string.CompareOrdinal(clanA, clanB) <= 0 ? clanA + "|" + clanB : clanB + "|" + clanA;
        return PairSeconds.GetValueOrDefault(key, 1);
    }
}

internal sealed record OmegaAllocationCell(int Candidate, string Group, string EvidenceKey,
    double Weight, IReadOnlyList<double> Scores, double Seconds, double? KnownScore = null);

internal static class OmegaAdaptiveAllocation
{
    internal static int PairSeed(int seed, string a, string b, int ordinal)
    {
        string key = string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;
        var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        int domain = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(digest);
        int result = Seeds.Combine(Seeds.Combine(seed, domain), ordinal);
        return result == 0 ? 1 : result;
    }

    // Returns physical pair indices for one frozen allocation wave.
    internal static int[] Allocate(IReadOnlyList<OmegaAllocationCell> cells, int count, int seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (cells.Any(c => !double.IsFinite(c.Weight) || c.Weight < 0 || !double.IsFinite(c.Seconds) || c.Seconds <= 0 ||
            (c.KnownScore is double known && (!double.IsFinite(known) || known < 0 || known > 1)) ||
            c.Scores.Any(s => !double.IsFinite(s) || s < 0 || s > 1)))
            throw new ArgumentException("Invalid allocation observations.");
        var groups = Enumerable.Range(0, cells.Count).Where(i => cells[i].KnownScore == null)
            .GroupBy(i => cells[i].EvidenceKey, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray());
        if (count > 0 && groups.Count == 0) throw new ArgumentException("No sampleable pair.");
        var visits = groups.ToDictionary(g => g.Key, g => cells[g.Value[0]].Scores.Count);
        foreach (var pair in groups)
            if (pair.Value.Any(i => cells[i].Scores.Count != visits[pair.Key]))
                throw new ArgumentException("Two views of a pair disagree about sample count.");
        var means = cells.Select(c => c.KnownScore ?? (c.Scores.Count == 0 ? .5 : c.Scores.Average())).ToArray();
        var variances = cells.Select((c, i) => c.KnownScore != null ? 0 : Math.Min(.25,
            (.5 + c.Scores.Sum(s => (s - means[i]) * (s - means[i]))) / (c.Scores.Count + 1))).ToArray();
        var candidateRows = Enumerable.Range(0, cells.Count).GroupBy(i => cells[i].Candidate)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var candidateMeans = candidateRows.ToDictionary(p => p.Key, p => p.Value.Sum(i => cells[i].Weight * means[i]));
        var cutoffs = candidateRows.Keys.GroupBy(c => cells[candidateRows[c][0]].Group)
            .ToDictionary(g => g.Key, g =>
            {
                var ordered = g.Select(c => candidateMeans[c]).OrderDescending().ToArray();
                int keep = Math.Min(ordered.Length, Math.Max(2, (ordered.Length + 1) / 2));
                return keep == ordered.Length ? ordered[^1] : .5 * (ordered[keep - 1] + ordered[keep]);
            });
        var representatives = groups.Values.Select(indices => indices[0]).ToArray();
        var rng = new Random(seed);
        var selected = new int[count];
        for (int step = 0; step < count; step++)
        {
            int chosen = representatives.FirstOrDefault(i => visits[cells[i].EvidenceKey] == 0, -1);
            if (chosen < 0 && rng.NextDouble() < .10)
                chosen = representatives[rng.Next(representatives.Length)];
            if (chosen < 0)
            {
                var candidateVariance = candidateRows.ToDictionary(p => p.Key, p => p.Value.Sum(i =>
                    cells[i].KnownScore != null ? 0 : cells[i].Weight * cells[i].Weight * variances[i] /
                    Math.Max(1, visits[cells[i].EvidenceKey])));
                chosen = representatives.MaxBy(i =>
                {
                    string key = cells[i].EvidenceKey;
                    double n = visits[key];
                    double gain = 0;
                    foreach (int view in groups[key])
                    {
                        var cell = cells[view];
                        double gap = candidateMeans[cell.Candidate] - cutoffs[cell.Group];
                        double ambiguity = Math.Exp(-gap * gap / (2 * Math.Max(1e-9, candidateVariance[cell.Candidate])));
                        gain += (.01 + ambiguity) * cell.Weight * cell.Weight * variances[view] / (n * (n + 1));
                    }
                    return gain / cells[i].Seconds;
                });
            }
            selected[step] = chosen;
            visits[cells[chosen].EvidenceKey]++;
        }
        return selected;
    }
}
