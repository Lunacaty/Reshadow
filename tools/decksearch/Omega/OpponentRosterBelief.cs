using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Packs;
using System.Text.Json;
using System.Collections.Immutable;

namespace ShadowverseFan.DeckSearch.Omega;

// First experimental model: exchangeable draws from a mixture of whole legal rosters.
// Histories with ambiguous deck provenance remain on the established sampler.
internal sealed class OpponentRosterBelief
{
    private readonly (Candidate Candidate, double Weight)[] _rosters;

    internal OpponentRosterBelief(IEnumerable<Candidate> candidates)
        : this(candidates.Select(c => (c, 1.0))) { }

    private OpponentRosterBelief(IEnumerable<(Candidate Candidate, double Weight)> candidates)
    {
        _rosters = candidates.GroupBy(x => x.Candidate.Key, StringComparer.Ordinal)
            .Select(group => (group.First().Candidate, Weight: group.Sum(x => x.Weight)))
            .OrderBy(x => x.Candidate.Key, StringComparer.Ordinal).ToArray();
        if (_rosters.Length == 0 || _rosters.Any(x => !double.IsFinite(x.Weight) || x.Weight <= 0))
            throw new InvalidDataException("The public roster requires finite positive prior weights.");
    }

    private sealed record RosterEntry(ConstructedDeck Deck, double Weight);

    internal OpponentRosterBelief WithUnknownVariants(CardPoolRuntime pool, SearchSettings settings,
        IReadOnlyDictionary<int, CardSemanticProfile> profiles, IReadOnlyList<Candidate> holdout, int perClan = 64)
    {
        var result = new List<(Candidate, double)>();
        foreach (var group in _rosters.GroupBy(x => x.Candidate.Deck.LeaderClan).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            double mass = group.Sum(x => x.Weight);
            result.AddRange(group.Select(x => (x.Candidate, .8 * x.Weight / mass)));
            var generator = new SynergyDeckGenerator(pool, pool.ToCardPoolView(),
                new AiSettings { Id = "unknown-" + group.Key, LeaderClan = group.Key, IncludeNeutral = true }, profiles);
            var rng = new Random(Seeds.Combine(settings.Seed, group.First().Candidate.Deck.Cards.Sum(c => c.cardId % 100003)));
            var unknown = new Dictionary<string, Candidate>(StringComparer.Ordinal);
            for (int attempt = 0; attempt < perClan * 20 && unknown.Count < perClan; attempt++)
            {
                var candidate = generator.SampleTabulaRasa(rng, rng.NextDouble(), rng.NextDouble());
                if (candidate == null || holdout.Any(h => OmegaTransferStudy.Overlap(h.Deck, candidate.Deck) >= .85)) continue;
                string key = "unknown:" + OmegaEvidence.DeckKey(candidate.Deck);
                unknown.TryAdd(key, candidate with { Key = key });
            }
            if (unknown.Count == 0) throw new InvalidDataException("No isolated unknown roster variants could be frozen.");
            result.AddRange(unknown.Values.Select(candidate => (candidate, .2 / unknown.Count)));
        }
        return new(result);
    }

    internal object Snapshot() => _rosters.Select(x => new { roster = x.Candidate.Key,
        deck = OmegaEvidence.DescribeDeck(x.Candidate), prior = x.Weight }).ToArray();

    internal static OpponentRosterBelief Load(string path, CardPool pool, IReadOnlyList<Candidate> holdout)
    {
        var roster = JsonSerializer.Deserialize<RosterEntry[]>(File.ReadAllText(path), SearchSettings.JsonOptions)
            ?? throw new InvalidDataException("The public roster is missing.");
        return new OpponentRosterBelief(roster.Select(entry =>
        {
            if (entry.Deck == null || !double.IsFinite(entry.Weight) || entry.Weight <= 0)
                throw new InvalidDataException("Each public roster row needs a deck and positive prior weight.");
            if (holdout.Any(d => OmegaTransferStudy.Overlap(d.Deck, entry.Deck) >= 0.85))
                throw new InvalidDataException("A public roster deck is too close to a held-out deck.");
            return (OmegaTransferStudy.ToCandidate(entry.Deck, pool), entry.Weight);
        }));
    }

    private static double LogBinom(int n, int k)
    {
        if (k < 0 || k > n) return double.NegativeInfinity;
        if (k == 0 || k == n) return 0.0;
        if (k > n - k) k = n - k;
        double acc = 0.0;
        for (int i = 1; i <= k; i++)
            acc += Math.Log(n - k + i) - Math.Log(i);
        return acc;
    }

    internal Hypothesis[] Condition(string clan, IReadOnlyDictionary<int, int> reveals, int remaining,
        IReadOnlyDictionary<string, double> actionEvidence = null)
    {
        var hypotheses = new List<Hypothesis>();
        int totalRevealed = reveals.Values.Sum();
        foreach (var (candidate, weight) in _rosters)
        {
            if (!string.Equals(candidate.Deck.LeaderClan, clan, StringComparison.Ordinal)) continue;
            var cards = candidate.Deck.Cards.ToDictionary(c => c.cardId, c => c.count);
            int totalDeck = cards.Values.Sum();
            if (reveals.Any(r => cards.GetValueOrDefault(r.Key) < r.Value)) continue;
            // 无放回超几何对数似然：sum_i log C(n_i, k_i) - log C(N, K)
            double hyperLogLik = -LogBinom(totalDeck, totalRevealed);
            foreach (var (id, exposed) in reveals)
            {
                hyperLogLik += LogBinom(cards[id], exposed);
                cards[id] -= exposed;
            }
            if (cards.Values.Sum() != remaining) continue;
            hypotheses.Add(new(candidate.Key, cards.OrderBy(c => c.Key)
                .SelectMany(c => Enumerable.Repeat(c.Key, c.Value)).ToArray(),
                Math.Log(weight) + hyperLogLik + (actionEvidence?.GetValueOrDefault(candidate.Key) ?? 0)));
        }
        return hypotheses.ToArray();
    }

    internal sealed record Hypothesis(string RosterKey, int[] RemainingCards, double LogWeight);

    internal sealed record ParticlePosterior(OmegaParticleFilter<OmegaRosterWorld> Filter, string FallbackReason,
        int Replays, string ObservationDigest);

    internal ParticlePosterior ConditionParticles(string clan, OmegaPublicHistory history, int count, int seed,
        IReadOnlyList<int> generatedDomain,
        Func<OmegaRosterWorld, OmegaPublicObservation, double> likelihood = null,
        Action<IReadOnlyList<OmegaRosterWorld>, OmegaPublicObservation> primeLikelihood = null)
    {
        if (count is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(count));
        var unsupported = history.Events.FirstOrDefault(observation => observation.Kind == OmegaObservationKind.Unsupported);
        if (unsupported != null)
            return new(null, unsupported.Detail ?? "unsupported-public-transition", 0, history.Digest);
        var prior = _rosters.Where(x => string.Equals(x.Candidate.Deck.LeaderClan, clan, StringComparison.Ordinal))
            .Select(x => new OmegaWeightedWorld<OmegaRosterWorld>(new(x.Candidate.Key,
                x.Candidate.Deck.Cards.ToImmutableDictionary(c => c.cardId, c => c.count),
                x.Candidate.Deck.Cards.OrderBy(c => c.cardId).SelectMany(c => Enumerable.Repeat(
                    new OmegaParticleCard(c.cardId, OmegaCardOrigin.Original, 0), c.count)).ToImmutableArray(),
                ImmutableDictionary<string, OmegaParticleCard>.Empty, ImmutableDictionary<string, OmegaParticleCard>.Empty), x.Weight)).ToArray();
        if (prior.Length == 0) return new(null, "no-prior-roster", 0, history.Digest);
        var revealedSlots = history.Events.Where(o => o.Slot != null && o.Card != null &&
            o.Kind is OmegaObservationKind.Reveal or OmegaObservationKind.LeaveHand)
            .GroupBy(o => o.Slot, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Card.Value, StringComparer.Ordinal);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var filter = new OmegaParticleFilter<OmegaRosterWorld>(prior, world => world.Key,
                Math.Min(16384, count * (1 << (attempt * 2))), Seeds.Combine(seed, 9411 + attempt));
            bool supported = true;
            foreach (var observation in history.Events)
            {
                if (observation.Kind == OmegaObservationKind.Action)
                    primeLikelihood?.Invoke(filter.Worlds.Select(world => world.World).ToArray(), observation);
                if (!filter.Observe(observation.Sequence,
                    world => world.Transition(observation, generatedDomain, likelihood,
                        observation.Kind == OmegaObservationKind.Draw && revealedSlots.TryGetValue(observation.Slot, out int card) ? card : null)))
                {
                    supported = false;
                    if (observation.Kind == OmegaObservationKind.Unsupported)
                        return new(null, observation.Detail ?? "unsupported-public-transition", attempt, history.Digest);
                    break;
                }
            }
            if (supported) return new(filter, null, attempt, history.Digest);
        }
        return new(null, "history-outside-particle-support", 3, history.Digest);
    }

    internal static OmegaHiddenWorld SampleParticles(ParticlePosterior posterior, int seed,
        IReadOnlyList<PublicSlotView> slots, Func<int, CardDef> resolve, out OmegaRosterWorld selected)
    {
        var rng = new Random(Seeds.Combine(seed, 9497));
        var worlds = posterior.Filter.Worlds;
        double point = rng.NextDouble();
        int index = 0;
        while (index + 1 < worlds.Count && (point -= worlds[index].Weight) >= 0) index++;
        selected = worlds[index].World;
        var world = selected;
        var deck = world.Deck.ToArray();
        rng.Shuffle(deck);
        var ordered = selected.KnownTop.Concat(deck).Concat(selected.KnownBottom).Select(c => resolve(c.Card)).ToArray();
        return new(slots.Where(s => !s.IsCurrentlyRevealed).Select(s => new OmegaHiddenHand(s.SlotIndex,
            resolve(world.Hand[SlotKey(s.EntityId, s.EntrySerial)].Card), s.SpellboostCountReceived, s.FuseCountOnSlot,
            world.Hand[SlotKey(s.EntityId, s.EntrySerial)].DrawEpoch)).ToArray(), ordered);
    }

    internal static string SlotKey(int entity, int entry) => $"{entity}:{entry}";

    internal static OmegaHiddenWorld Sample(IReadOnlyList<Hypothesis> hypotheses, int handCount, int seed,
        IReadOnlyList<PublicSlotView> slots, Func<int, CardDef> resolve)
    {
        var rng = new Random(Seeds.Combine(seed, 9427));
        double max = hypotheses.Max(h => h.LogWeight);
        var weights = hypotheses.Select(h => Math.Exp(h.LogWeight - max)).ToArray();
        double cursor = rng.NextDouble() * weights.Sum();
        int selected = 0;
        while (selected < weights.Length - 1 && (cursor -= weights[selected]) >= 0) selected++;
        var remaining = (int[])hypotheses[selected].RemainingCards.Clone();
        rng.Shuffle(remaining);
        var hand = new OmegaHiddenHand[handCount];
        for (int i = 0; i < hand.Length; i++)
        {
            var slot = slots[i];
            hand[i] = new(i, resolve(remaining[i]), slot.SpellboostCountReceived, slot.FuseCountOnSlot);
        }
        return new(hand, remaining.Skip(handCount).Select(resolve).ToArray());
    }
}
