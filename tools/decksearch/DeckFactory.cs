using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch;

internal sealed record Candidate(AiSettings Ai, ConstructedDeck Deck, EffectiveDeckProfile Profile, string Key);

internal sealed class DeckFactory
{
    private readonly CardPool _pool;
    private readonly AiSettings _ai;
    private readonly Dictionary<int, int> _required;
    private readonly CardDef[] _eligible;
    private readonly Dictionary<int, int> _copyLimits;

    internal DeckFactory(CardPoolRuntime runtime, CardPool pool, AiSettings ai)
    {
        _pool = pool;
        _ai = ai;
        if (!double.IsFinite(ai.FaceBias) || ai.FaceBias < 0 || ai.DeckSize is <= 0)
            throw new ArgumentException($"{ai.Id} 的 faceBias 必须非负且有限，deckSize 必须为正数。");

        var leader = ResolveClan(runtime, ai.LeaderClan);
        LeaderClan = leader;
        if (runtime.PoolClans.Count != 0 && !runtime.PoolClans.Any(x =>
                Same(runtime.Schema.Clans.TryGet(x).Name ?? x, leader)))
            throw new ArgumentException($"{ai.Id} 的主战者职业 {leader} 未在卡池开放。");

        ChosenExtraClans = (ai.ChosenExtraClans ?? Array.Empty<string>())
            .Select(x => ResolveClan(runtime, x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var clans = (ai.AdditionalClans ?? Array.Empty<string>()).Concat(ChosenExtraClans)
            .Select(x => ResolveClan(runtime, x)).Append(leader).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ai.IncludeNeutral) clans.Add("中立");
        else clans.Remove("中立");

        var allow = ai.AllowedCardIds?.ToHashSet();
        var deny = (ai.ExcludedCardIds ?? Array.Empty<int>()).ToHashSet();
        var packs = ai.AllowedPacks?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (packs != null && packs.Except(runtime.EnabledPackIds, StringComparer.OrdinalIgnoreCase).Any())
            throw new ArgumentException($"{ai.Id} 的 allowedPacks 包含未启用的卡包。");
        if (allow != null && allow.Any(id => !runtime.AllCards.ContainsKey(id)))
            throw new ArgumentException($"{ai.Id} 的 allowedCardIds 包含未注册的卡号。");
        _eligible = runtime.AllCards.Values.Where(card =>
            pool.ContainsCard(card.CardId)
            && (pool.BaseRules.AllowTokensInConstructedDeck || !card.IsToken)
            && card.Kind is CardKind.Follower or CardKind.Spell or CardKind.Amulet
            && (allow == null || allow.Contains(card.CardId))
            && !deny.Contains(card.CardId)
            && (packs == null || packs.Contains(card.PackId))
            && clans.Contains(card.Clan.IsValid ? card.Clan.Name : "中立"))
            .OrderBy(card => card.CardId).ToArray();
        _copyLimits = _eligible.ToDictionary(card => card.CardId, card =>
            card.DeckModifiers.FirstOrDefault(m => m.Kind == DeckModKind.OverrideSelfCopyLimit)?.Value
                ?? pool.BaseRules.MaxCopiesPerCard);
        _required = new Dictionary<int, int>(ai.RequiredCopies ?? new());
        foreach (var (id, count) in _required)
            if (!_copyLimits.TryGetValue(id, out int limit) || count < 1 || count > limit)
                throw new ArgumentException($"{ai.Id} 的必带牌 {id} 在选卡范围外，或其要求张数超上限。");
        if (_eligible.Length == 0)
            throw new ArgumentException($"{ai.Id} 的范围内没有合法候选卡。");
        if (_copyLimits.Values.Sum() < (ai.DeckSize ?? 1))
            throw new ArgumentException($"{ai.Id} 的范围无法填满指定牌组张数。");
        SeedDecks = (ai.SeedDecks ?? Array.Empty<Dictionary<int, int>>()).Select((counts, i) =>
        {
            var seed = counts != null && counts.All(x => _copyLimits.TryGetValue(x.Key, out int limit) && x.Value > 0 && x.Value <= limit)
                && _required.All(x => counts.GetValueOrDefault(x.Key) >= x.Value)
                && (ai.DeckSize == null || counts.Values.Sum() == ai.DeckSize) ? Validate(counts) : null;
            return seed ?? throw new ArgumentException($"{ai.Id} 的第 {i + 1} 副 seedDecks 不满足选卡或构筑规则。");
        }).DistinctBy(x => x.Key).ToArray();
    }

    internal string LeaderClan { get; }
    internal List<string> ChosenExtraClans { get; }
    internal int EligibleCount => _eligible.Length;
    internal Candidate[] SeedDecks { get; }

    internal Candidate Propose(Random rng, Candidate parent)
    {
        var counts = parent?.Deck.Cards.ToDictionary(x => x.cardId, x => x.count)
            ?? new Dictionary<int, int>(_required);
        int size = ResolveSize(counts);
        if (parent != null)
        {
            // 大部分变动改一两张，偶尔替换一整组配合牌。
            int replacements = rng.NextDouble() < .75 ? rng.Next(1, 3) : rng.Next(3, 9);
            for (int i = 0; i < replacements && RemoveOne(counts, rng); i++) { }
            size = ResolveSize(counts);
        }

        int current = counts.Values.Sum();
        while (current > size && RemoveOne(counts, rng)) current--;
        int curve = rng.Next(4);
        for (int i = 0; current < size && i < size; i++)
        {
            var card = SampleCard(counts, curve, rng);
            if (card == null) return null;
            counts[card.CardId] = counts.GetValueOrDefault(card.CardId) + 1;
            current++;
            if (card.DeckModifiers.Any(m => m.Kind == DeckModKind.ModifyDeckSize)) size = ResolveSize(counts);
        }
        if (current != size) return null;

        return Validate(counts);
    }

    internal Candidate ProposeSingleSwap(Random rng, Candidate parent)
    {
        var counts = parent.Deck.Cards.ToDictionary(x => x.cardId, x => x.count);
        var previous = new Dictionary<int, int>(counts);
        if (!RemoveOne(counts, rng)) return null;
        var choices = _eligible.Where(card =>
        {
            int copies = counts.GetValueOrDefault(card.CardId);
            return copies == previous.GetValueOrDefault(card.CardId) && copies < _copyLimits[card.CardId];
        }).ToArray();
        if (choices.Length == 0) return null;
        int id = choices[rng.Next(choices.Length)].CardId;
        counts[id] = counts.GetValueOrDefault(id) + 1;
        return Validate(counts);
    }

    private Candidate Validate(Dictionary<int, int> counts)
    {
        var deck = MakeDeck(counts);
        var profile = DeckRuleResolver.ResolveAndValidate(deck, _pool);
        if (!profile.IsValid) return null;
        string key = string.Join(",", deck.Cards.Select(c => $"{c.cardId}x{c.count}"));
        return new Candidate(_ai, deck, profile, key);
    }

    private int ResolveSize(Dictionary<int, int> counts)
        => _ai.DeckSize ?? DeckRuleResolver.ResolveAndValidate(MakeDeck(counts), _pool).MinDeckSize;

    private ConstructedDeck MakeDeck(Dictionary<int, int> counts)
        => new()
        {
            PoolId = _pool.PoolId, LeaderClan = LeaderClan, ChosenExtraClans = ChosenExtraClans,
            Cards = counts.OrderBy(k => k.Key).Select(k => (k.Key, k.Value)).ToList(),
        };

    private bool RemoveOne(Dictionary<int, int> counts, Random rng)
    {
        var removable = counts.Where(k => k.Value > _required.GetValueOrDefault(k.Key)).Select(k => k.Key).ToArray();
        if (removable.Length == 0) return false;
        int id = removable[rng.Next(removable.Length)];
        if (--counts[id] == 0) counts.Remove(id);
        return true;
    }

    private CardDef SampleCard(Dictionary<int, int> counts, int curve, Random rng)
    {
        CardDef selected = null;
        double weightSum = 0;
        foreach (var card in _eligible)
        {
            int copies = counts.GetValueOrDefault(card.CardId);
            if (copies >= _copyLimits[card.CardId]) continue;
            int preferredCost = curve + 1;
            double weight = curve == 3 ? 1 : 1.0 / (1 + .28 * Math.Abs(card.BaseCost - preferredCost));
            // 允许探索第二、第三张，单张与满编的候选都可自然出现。
            weight *= copies == 0 ? 1 : 1.35;
            weightSum += weight;
            if (rng.NextDouble() * weightSum < weight) selected = card;
        }
        return selected;
    }

    private static bool Same(string x, string y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);

    private static string ResolveClan(CardPoolRuntime pool, string name)
    {
        var key = pool.Schema.Clans.TryGet(name);
        if (!key.IsValid) throw new ArgumentException($"未知职业 {name}，请使用卡池内的职业名。");
        return key.Name;
    }
}
