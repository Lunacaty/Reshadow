using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ShadowverseFan.DeckSearch.Omega;

internal enum OmegaObservationKind { InitialHand, Draw, Reveal, LeaveHand, Generated, Return,
    InsertDeck, ReplaceDeck, ShuffleDeck, Action, Unsupported }

// Only this DTO may cross from the live engine into the posterior update code.
internal sealed record OmegaPublicObservation(long Sequence, int Actor, int Turn,
    OmegaObservationKind Kind, string Slot = null, int? Card = null,
    ImmutableArray<int> Cards = default, ImmutableArray<string> Slots = default,
    string Detail = null);

internal sealed class OmegaPublicHistory
{
    private readonly List<OmegaPublicObservation> _events = [];
    internal IReadOnlyList<OmegaPublicObservation> Events => _events.AsReadOnly();
    internal string Digest { get; private set; } = "public-history-v1";
    internal long LastSequence => _events.Count;

    internal void Append(OmegaPublicObservation observation)
    {
        if (observation.Sequence <= LastSequence)
        {
            if (observation.Sequence < 1 || Serialize(_events[(int)observation.Sequence - 1]) != Serialize(observation))
                throw new InvalidDataException("Conflicting public observation replay.");
            return;
        }
        if (observation.Sequence != LastSequence + 1)
            throw new InvalidDataException("Missing public observation sequence.");
        _events.Add(observation);
        Digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Digest + Serialize(observation))));
    }

    internal void Add(int actor, int turn, OmegaObservationKind kind, string slot = null,
        int? card = null, IEnumerable<int> cards = null, IEnumerable<string> slots = null, string detail = null)
        => Append(new(LastSequence + 1, actor, turn, kind, slot, card,
            cards?.ToImmutableArray() ?? ImmutableArray<int>.Empty,
            slots?.ToImmutableArray() ?? ImmutableArray<string>.Empty, detail));

    internal OmegaPublicHistory Clone()
    {
        var copy = new OmegaPublicHistory();
        copy._events.AddRange(_events);
        copy.Digest = Digest;
        return copy;
    }

    private static string Serialize(OmegaPublicObservation value)
        => JsonSerializer.Serialize(value with {
            Cards = value.Cards.IsDefault ? ImmutableArray<int>.Empty : value.Cards,
            Slots = value.Slots.IsDefault ? ImmutableArray<string>.Empty : value.Slots });
}
