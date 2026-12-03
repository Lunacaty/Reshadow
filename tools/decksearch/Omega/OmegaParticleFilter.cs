namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record OmegaWeightedWorld<T>(T World, double Weight);
internal sealed record OmegaWorldTransition<T>(T World, double JointProbability);

// Enumeration is also the small-state reference. Resampling bounds the large-state posterior.
internal sealed class OmegaParticleFilter<T>(IEnumerable<OmegaWeightedWorld<T>> prior,
    Func<T, string> key, int capacity, int seed)
{
    private List<OmegaWeightedWorld<T>> _worlds = Normalize(prior);
    internal IReadOnlyList<OmegaWeightedWorld<T>> Worlds => _worlds;
    internal double EffectiveSize => 1 / _worlds.Sum(x => x.Weight * x.Weight);
    internal int Resamples { get; private set; }
    internal long LastSequence { get; private set; }

    internal bool Observe(long sequence, Func<T, IEnumerable<OmegaWorldTransition<T>>> transitions)
    {
        if (sequence != LastSequence + 1) throw new InvalidDataException("Particle observation sequence mismatch.");
        var expanded = new List<OmegaWeightedWorld<T>>();
        foreach (var before in _worlds)
        {
            var outgoing = transitions(before.World).ToArray();
            if (outgoing.Any(x => !double.IsFinite(x.JointProbability) || x.JointProbability < 0) ||
                outgoing.Sum(x => x.JointProbability) > 1 + 1e-10)
                throw new InvalidDataException("Invalid joint public transition probability.");
            expanded.AddRange(outgoing.Where(x => x.JointProbability > 0)
                .Select(x => new OmegaWeightedWorld<T>(x.World, before.Weight * x.JointProbability)));
        }
        var merged = expanded.GroupBy(x => key(x.World), StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(group => new OmegaWeightedWorld<T>(group.First().World, group.Sum(x => x.Weight))).ToArray();
        if (merged.Length == 0 || merged.Sum(x => x.Weight) <= 0) return false;
        _worlds = Normalize(merged);
        LastSequence = sequence;
        if (capacity > 0 && (_worlds.Count > capacity || EffectiveSize < Math.Min(capacity, _worlds.Count) / 2.0))
            Resample(sequence);
        return true;
    }

    private void Resample(long sequence)
    {
        var rng = new Random(Seeds.Combine(seed, checked((int)sequence)));
        var sample = new List<OmegaWeightedWorld<T>>(capacity);
        double start = rng.NextDouble() / capacity, cumulative = _worlds[0].Weight;
        int index = 0;
        for (int i = 0; i < capacity; i++)
        {
            double point = start + (double)i / capacity;
            while (index + 1 < _worlds.Count && point > cumulative) cumulative += _worlds[++index].Weight;
            sample.Add(new(_worlds[index].World, 1.0 / capacity));
        }
        // 235.md P0 修复：重采样后按 WorldKey 合并重复粒子并聚合权重，避免下轮 Observe 对相同世界重复展开、浪费算力与扭曲 ESS
        _worlds = sample
            .GroupBy(x => key(x.World), StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(g => new OmegaWeightedWorld<T>(g.First().World, g.Sum(x => x.Weight)))
            .ToList();
        Resamples++;
    }

    private static List<OmegaWeightedWorld<T>> Normalize(IEnumerable<OmegaWeightedWorld<T>> entries)
    {
        var result = entries.ToArray();
        double mass = result.Sum(x => x.Weight);
        if (result.Length == 0 || result.Any(x => !double.IsFinite(x.Weight) || x.Weight < 0) || !double.IsFinite(mass) || mass <= 0)
            throw new InvalidDataException("Posterior has no finite positive support.");
        return result.Where(x => x.Weight > 0).Select(x => x with { Weight = x.Weight / mass }).ToList();
    }
}
