using System.Collections.Immutable;
using System.Text.Json;
using System.Runtime.CompilerServices;

namespace ShadowverseFan.DeckSearch.Omega;

internal enum OmegaCardOrigin { Original, Generated, Unknown }
internal sealed record OmegaParticleCard(int Card, OmegaCardOrigin Origin, int Epoch, int DrawEpoch = 0);

internal sealed record OmegaRosterWorld(string Roster, ImmutableDictionary<int, int> OriginalCounts,
    ImmutableArray<OmegaParticleCard> Deck, ImmutableDictionary<string, OmegaParticleCard> Hand,
    ImmutableDictionary<string, OmegaParticleCard> Departed, int Epoch = 0,
    ImmutableArray<OmegaParticleCard> Top = default, ImmutableArray<OmegaParticleCard> Bottom = default, string Style = "frozen-policy")
{
    private static readonly ConditionalWeakTable<OmegaRosterWorld, string> Keys = new();
    internal string Key => Keys.GetValue(this, static world => JsonSerializer.Serialize(new { world.Roster, world.Epoch, world.Style,
        Deck = world.Deck.OrderBy(x => x.Card).ThenBy(x => x.Origin).ThenBy(x => x.Epoch).ToArray(), Top = world.KnownTop, Bottom = world.KnownBottom,
        Hand = world.Hand.OrderBy(x => x.Key).ToArray(), Departed = world.Departed.OrderBy(x => x.Key).ToArray() }));
    internal ImmutableArray<OmegaParticleCard> KnownTop => Top.IsDefault ? [] : Top;
    internal ImmutableArray<OmegaParticleCard> KnownBottom => Bottom.IsDefault ? [] : Bottom;
    internal int DeckCount => Deck.Length + KnownTop.Length + KnownBottom.Length;

    internal IEnumerable<OmegaWorldTransition<OmegaRosterWorld>> Transition(OmegaPublicObservation observation,
        IReadOnlyList<int> generatedDomain, Func<OmegaRosterWorld, OmegaPublicObservation, double> actionLikelihood = null,
        int? requiredDraw = null)
    {
        var slot = observation.Slot;
        static string Entity(string value) => value.Split(':')[0];
        switch (observation.Kind)
        {
            case OmegaObservationKind.Draw:
                if (Hand.ContainsKey(slot)) throw new InvalidDataException("Public slot drawn twice.");
                if (!KnownTop.IsEmpty && (requiredDraw == null || KnownTop[0].Card == requiredDraw))
                    yield return Draw(KnownTop[0], 1, this with { Top = KnownTop.RemoveAt(0) });
                else if (KnownTop.IsEmpty && !Deck.IsEmpty)
                    foreach (var card in Deck.GroupBy(x => x).Where(g => requiredDraw == null || g.Key.Card == requiredDraw)
                        .OrderBy(x => x.Key.Card).ThenBy(x => x.Key.Origin).ThenBy(x => x.Key.Epoch))
                        yield return Draw(card.Key, (double)card.Count() / Deck.Length,
                            this with { Deck = Deck.Remove(card.Key) });
                else if (KnownTop.IsEmpty && Deck.IsEmpty && !KnownBottom.IsEmpty && (requiredDraw == null || KnownBottom[0].Card == requiredDraw))
                    yield return Draw(KnownBottom[0], 1, this with { Bottom = KnownBottom.RemoveAt(0) });
                break;
            case OmegaObservationKind.Generated:
            case OmegaObservationKind.Return:
                if (Hand.ContainsKey(slot)) throw new InvalidDataException("Public slot added twice.");
                if (Departed.TryGetValue(Entity(slot), out var previous) && observation.Kind == OmegaObservationKind.Return)
                {
                    if (observation.Card is null || previous.Card == observation.Card)
                        yield return new(this with { Hand = Hand.Add(slot, previous with { DrawEpoch = 0 }) }, 1);
                    break;
                }
                var domain = observation.Card is { } known ? [known] :
                    !observation.Cards.IsDefaultOrEmpty ? observation.Cards.ToArray() : generatedDomain.ToArray();
                if (domain.Length == 0) break;
                foreach (int card in domain.Distinct().Order())
                    yield return new(this with { Hand = Hand.Add(slot, new(card, OmegaCardOrigin.Generated, Epoch)) },
                        1.0 / domain.Distinct().Count());
                break;
            case OmegaObservationKind.Reveal:
                if (Hand.TryGetValue(slot, out var revealed) && revealed.Card == observation.Card)
                    yield return new(this, 1);
                break;
            case OmegaObservationKind.LeaveHand:
                if (Hand.TryGetValue(slot, out var removed) && (observation.Card is null || removed.Card == observation.Card))
                    yield return new(this with { Hand = Hand.Remove(slot), Departed = Departed.SetItem(Entity(slot), removed) }, 1);
                break;
            case OmegaObservationKind.InsertDeck:
                if (Hand.TryGetValue(slot, out var inserted))
                {
                    if (observation.Card is null || inserted.Card == observation.Card)
                        yield return new(Shuffled(this with { Hand = Hand.Remove(slot), Deck = Deck.Add(inserted with { DrawEpoch = 0 }) }), 1);
                }
                else if (observation.Card is { } added)
                    yield return new(Shuffled(this with { Deck = Deck.Add(Departed.TryGetValue(Entity(slot), out var departed)
                        ? departed with { DrawEpoch = 0 } : new(added, OmegaCardOrigin.Unknown, Epoch)) }), 1);
                break;
            case OmegaObservationKind.ReplaceDeck:
                if (!observation.Cards.IsDefaultOrEmpty)
                    yield return new(this with { Epoch = Epoch + 1,
                        Deck = observation.Cards.Select(card => new OmegaParticleCard(card, OmegaCardOrigin.Generated, Epoch + 1)).ToImmutableArray(),
                        Top = [], Bottom = [] }, 1);
                break;
            case OmegaObservationKind.ShuffleDeck:
                yield return new(Shuffled(this), 1);
                break;
            case OmegaObservationKind.Action:
                yield return new(this, actionLikelihood?.Invoke(this, observation) ?? 1);
                break;
            default:
                break;
        }

        OmegaWorldTransition<OmegaRosterWorld> Draw(OmegaParticleCard card, double probability, OmegaRosterWorld after)
            => new(after with { Hand = after.Hand.Add(slot, card with { DrawEpoch = Epoch }) }, probability);
    }

    private static OmegaRosterWorld Shuffled(OmegaRosterWorld world)
        => world with { Deck = world.Deck.AddRange(world.KnownTop).AddRange(world.KnownBottom)
            .OrderBy(x => x.Card).ThenBy(x => x.Origin).ThenBy(x => x.Epoch).ToImmutableArray(), Top = [], Bottom = [] };
}
