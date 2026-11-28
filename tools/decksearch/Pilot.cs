using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch;

internal enum PilotKind { FirstLegal, Random, Tactical }

internal sealed record CardView(int Id, int Owner, ZoneRef Zone, int Cost, int Attack, int Life, int MaxLife,
    int CombatDamage, bool Follower, bool Ward, bool Barrier, bool Bane, bool Storm, bool Rush,
    double Ability, double Harm, double Aid)
{
    internal double BoardValue => Attack * .8 + Life * .45 + Ability * .22
        + (Ward ? .6 : 0) + (Bane ? .7 : 0) + (Barrier ? .55 : 0);
    internal double HandValue => Ability * .65 + (Follower ? .8 + BoardValue * .4 : .5) + (Storm ? 1 : 0)
        - Cost * .19;
}

internal sealed record ActionView(PlayerActionKind Kind, CardView Source, CardView Target, CardView[] Materials,
    bool CanHitFaceAfterWard = false, bool CanEstimateWardDamage = false);
internal sealed record PositionView(int Player, int Turn, int OwnLife, int EnemyLife,
    int PlayPoints, int OpenSlots, bool EnemyBarrier, bool EnemyDamageReduction, int[] EnemyWards,
    double OwnBoard, double EnemyBoard, int OwnHand);

internal sealed record PolicyWeights(double Tempo = 1, double Face = 1, double Trade = 1, double Evolve = 1, double Resource = 1)
{
    internal static PolicyWeights Baseline { get; } = new();

    internal PolicyWeights Mutate(Random random)
    {
        double Change(double value) => Math.Clamp(value * Math.Exp((random.NextDouble() - .5) * .9), .25, 4);
        return new(Change(Tempo), Change(Face), Change(Trade), Change(Evolve), Change(Resource));
    }
}

internal sealed class Pilot(AiSettings settings, int rngSeed, PolicyWeights policy = null)
{
    private readonly Random _rng = new(rngSeed);
    private readonly PolicyWeights _weights = policy ?? PolicyWeights.Baseline;

    internal IEnumerable<int> Mulligan(IReadOnlyList<CardView> hand)
    {
        if (settings.Pilot == PilotKind.FirstLegal) return Array.Empty<int>();
        if (settings.Pilot == PilotKind.Random) return hand.Where(_ => _rng.NextDouble() < .30).Select(x => x.Id).ToArray();
        var cheapestFollower = hand.Where(c => c.Follower && c.Cost <= 3)
            .OrderBy(c => c.Cost).ThenByDescending(c => c.HandValue).FirstOrDefault();
        return hand.Where(c => c.Cost >= 4
            || c.Cost == 3 && c != cheapestFollower && hand.Count(x => x.Cost <= 2) == 0
            || !c.Follower && c.Cost >= 2 && c.Harm == 0 && c != cheapestFollower)
            .Select(c => c.Id).ToArray();
    }

    internal int ChooseAction(PositionView position, IReadOnlyList<ActionView> options)
    {
        if (settings.Pilot == PilotKind.FirstLegal)
            return Enumerable.Range(0, options.Count).FirstOrDefault(i => options[i].Kind != PlayerActionKind.EndTurn,
                options.Count - 1);
        if (settings.Pilot == PilotKind.Random) return _rng.Next(options.Count);

        int lethal = VisibleLethal(position, options);
        if (lethal >= 0) return lethal;
        return Enumerable.Range(0, options.Count).MaxBy(i => Score(position, options[i], options));
    }

    private static int VisibleLethal(PositionView position, IReadOnlyList<ActionView> options)
    {
        if (position.EnemyDamageReduction) return -1;
        var face = Enumerable.Range(0, options.Count)
            .Where(i => options[i].Kind == PlayerActionKind.Attack && options[i].Target?.Zone == ZoneRef.Leader)
            .OrderByDescending(i => options[i].Source.CombatDamage).ToArray();
        if (face.Length != 0)
        {
            int damage = face.Sum(i => options[i].Source.CombatDamage);
            if (position.EnemyBarrier) damage -= options[face[^1]].Source.CombatDamage;
            if (damage >= position.EnemyLife) return position.EnemyBarrier ? face[^1] : face[0];
        }
        return FindWardClear(position, options);
    }

    private static int FindWardClear(PositionView position, IReadOnlyList<ActionView> options)
    {
        if (position.EnemyWards.Length == 0) return -1;
        var guardIds = position.EnemyWards.ToHashSet();
        var attacks = Enumerable.Range(0, options.Count).Where(i => options[i].Kind == PlayerActionKind.Attack).ToArray();
        var wardHits = attacks.Where(i => options[i].CanEstimateWardDamage && guardIds.Contains(options[i].Target.Id))
            .OrderBy(i => options[i].CanHitFaceAfterWard).ThenBy(i => options[i].Source.CombatDamage).ToArray();
        var guards = wardHits.Select(i => options[i].Target).DistinctBy(t => t.Id).ToArray();
        if (guards.Length != guardIds.Count) return -1;
        var attackers = attacks.Where(i => options[i].CanHitFaceAfterWard).Select(i => options[i].Source)
            .DistinctBy(c => c.Id).Where(c => c.CombatDamage > 0).ToArray();
        if (attackers.Sum(c => c.CombatDamage) < position.EnemyLife) return -1;

        var life = guards.ToDictionary(c => c.Id, c => c.Life);
        var shield = guards.Where(c => c.Barrier).Select(c => c.Id).ToHashSet();
        var spent = new HashSet<int>();
        int remainingNodes = 768;
        return Explore(-1);

        int Explore(int first)
        {
            if (--remainingNodes < 0) return -1;
            var face = attackers.Where(c => !spent.Contains(c.Id)).ToArray();
            int damage = face.Sum(c => c.CombatDamage);
            if (position.EnemyBarrier && face.Length > 0) damage -= face.Min(c => c.CombatDamage);
            if (damage < position.EnemyLife) return -1;
            if (life.Values.All(hp => hp <= 0)) return first;

            foreach (int index in wardHits)
            {
                var hit = options[index];
                int guard = hit.Target.Id;
                int before = life[guard];
                if (before <= 0 || hit.Source.CombatDamage <= 0 && !hit.Source.Bane || !spent.Add(hit.Source.Id)) continue;
                bool blocked = shield.Contains(guard);
                if (blocked && hit.Source.CombatDamage > 0) shield.Remove(guard);
                if (!blocked) life[guard] = hit.Source.Bane ? 0 : before - hit.Source.CombatDamage;
                int result = Explore(first < 0 ? index : first);
                if (result >= 0) return result;
                life[guard] = before;
                if (blocked) shield.Add(guard);
                spent.Remove(hit.Source.Id);
            }
            return -1;
        }
    }

    private double Score(PositionView p, ActionView action, IReadOnlyList<ActionView> options)
    {
        var card = action.Source;
        switch (action.Kind)
        {
            case PlayerActionKind.PlayCard:
                double pressure = p.EnemyBoard > p.OwnBoard + 3 ? 1.1 : .25;
                return _weights.Tempo * (2.65 + card.Cost * .40 + card.HandValue * .33)
                    + card.Harm * pressure
                    + (card.Storm ? 1.3 : 0) + (card.Rush && p.EnemyBoard > 0 ? .7 : 0)
                    - (!card.Follower && card.Harm > 0 && p.EnemyBoard == 0 ? .8 : 0);
            case PlayerActionKind.Attack:
                var target = action.Target;
                if (target.Zone == ZoneRef.Leader)
                    return .5 + card.CombatDamage * .48 * settings.FaceBias * _weights.Face
                        + (p.EnemyLife <= 8 ? 1.1 : 0) - (p.EnemyBarrier ? card.CombatDamage * .32 : 0);
                bool kills = !target.Barrier && (card.Bane || card.CombatDamage >= target.Life);
                bool dies = !card.Barrier && (target.Bane || target.CombatDamage >= card.Life);
                return .65 + _weights.Trade * (kills ? 1.95 + target.BoardValue * .58 : Math.Min(card.CombatDamage, target.Life) * .24)
                    - (dies ? 1.15 + card.BoardValue * .52 : target.CombatDamage * .16)
                    + (target.Ward && kills ? 1.2 : 0) + (p.OwnLife <= 8 ? .8 : 0);
            case PlayerActionKind.Evolve:
            case PlayerActionKind.SuperEvolve:
                double impact = card.Ability * .35 + (p.EnemyBoard > 0 ? .9 : 0)
                    + (p.EnemyBoard > p.OwnBoard + 2 || p.OwnLife <= 8 ? 1.15 : 0)
                    + (card.Zone == ZoneRef.Board && !options.Any(a => a.Kind == PlayerActionKind.Attack
                        && a.Source.Id == card.Id) && p.EnemyBoard > 0 ? .55 : 0);
                return impact * _weights.Evolve - (action.Kind == PlayerActionKind.SuperEvolve ? .25 : 0) - .30;
            case PlayerActionKind.EngageAmulet:
                return 1.7 + card.Ability * .52;
            case PlayerActionKind.FuseCards:
                // 保留本回合可打出的牌。若已经没有场面行动，偏向用闲置手牌推进融合。
                double bestMaterial = action.Materials.Max(c => c.HandValue);
                double wasted = action.Materials.Count(c => c.Cost <= p.PlayPoints && c.Follower) * .95;
                return _weights.Resource * (1.05 + Math.Min(3, action.Materials.Length) * .25 + card.Ability * .18)
                    - bestMaterial * .23 - wasted - (p.OwnHand <= 3 ? 1.25 : 0);
            case PlayerActionKind.UseExtraPp:
                return options.Any(x => x.Kind == PlayerActionKind.PlayCard) ? -.4 : _weights.Resource * (.50 + p.Turn * .015);
            default:
                return .05;
        }
    }

    internal int[] ChooseTargets(int player, int ownLife, int enemyLife, PendingChoice prompt, CardView source,
        IReadOnlyList<(int id, CardView card, double mode)> choices)
    {
        var distinct = choices.DistinctBy(c => c.id).ToArray();
        if (settings.Pilot == PilotKind.Random)
            return distinct.OrderBy(_ => _rng.Next()).Take(prompt.MinSelect).Select(c => c.id).ToArray();
        if (settings.Pilot == PilotKind.FirstLegal)
            return distinct.Take(prompt.MinSelect).Select(c => c.id).ToArray();
        double Rank((int id, CardView card, double mode) c)
        {
            if (prompt.Kind == ChoiceKind.SelectMode) return c.mode;
            var card = c.card;
            if (card == null) return 0;
            if (prompt.Kind is ChoiceKind.DiscoverCard or ChoiceKind.PlayVariant) return card.HandValue;
            if (card.Zone == ZoneRef.Hand && card.Owner == player)
                return source?.Harm >= source?.Aid ? -card.HandValue : card.HandValue;
            if (card.Zone == ZoneRef.Leader)
                return card.Owner == player ? (ownLife <= 8 ? 5 : -2) : (enemyLife <= 4 ? 12 : 1);
            if (card.Owner != player) return card.BoardValue;
            return (source?.Aid ?? 0) < (source?.Harm ?? 0) ? -card.BoardValue
                : card.BoardValue + (card.MaxLife - card.Life) * .6;
        }
        var ranked = distinct.Select(c => (c.id, score: Rank(c))).OrderByDescending(c => c.score).ToArray();
        int count = prompt.Kind == ChoiceKind.SelectTarget
            ? Math.Clamp(ranked.Count(c => c.score > 0), prompt.MinSelect, prompt.MaxSelect) : prompt.MinSelect;
        return ranked.Take(count).Select(c => c.id).ToArray();
    }
}

internal static class PilotObservations
{
    internal static CardView VisibleCard(BattleState state, RuntimeEntity entity, int viewer, int? quotedCost = null)
    {
        if (entity == null || entity.Def == null) return null;
        if (entity.Zone == ZoneRef.Deck || entity.Zone == ZoneRef.Hand && entity.PlayerId != viewer && !entity.IsRevealed)
            return null;
        bool Has(string keyword) => state.HasEffectiveKeyword(entity, state.Schema.Keyword(keyword));
        var effects = Evaluate(entity.Def.Abilities.SelectMany(a => a.Body));
        int damage = Has("combat_damage_by_life") ? entity.Life : entity.Attack;
        return new CardView(entity.EntityId, entity.PlayerId, entity.Zone, quotedCost ?? state.EffectiveCost(entity),
            entity.Attack, entity.Life, entity.MaxLife, Math.Max(0, damage), entity.Def.Kind == CardKind.Follower,
            Has("ward"), Has("barrier"), Has("bane"), Has("storm"), Has("rush"),
            effects.aid + effects.harm, effects.harm, effects.aid);
    }

    internal static CardView PublicDefinition(CardDef card, int owner)
    {
        if (card == null) return null;
        var effects = Evaluate(card.Abilities.SelectMany(a => a.Body));
        return new CardView(card.CardId, owner, ZoneRef.None, card.BaseCost, card.BaseAttack, card.BaseLife,
            card.BaseLife, card.BaseAttack, card.Kind == CardKind.Follower, false, false, false,
            card.InnateKeywords.Any(k => k.Name == "storm"), card.InnateKeywords.Any(k => k.Name == "rush"),
            effects.aid + effects.harm, effects.harm, effects.aid);
    }

    internal static (double aid, double harm) Evaluate(IEnumerable<EffectNode> steps)
    {
        double aid = 0, harm = 0;
        foreach (var step in steps ?? Enumerable.Empty<EffectNode>())
        {
            switch (step)
            {
                case DealDamageNode damage:
                    harm += damage.Amount is { Op: NumOp.Const } amount ? Math.Min(6, amount.Value) * .62 : 1.8;
                    break;
                case MoveZoneNode move when move.IsDestroy || move.ToZone == ZoneRef.Banished:
                    harm += 2.9;
                    break;
                case MoveZoneNode move when move.ToZone == ZoneRef.Hand:
                    aid += 1.15;
                    break;
                case RestoreLifeNode: aid += 1.55; break;
                case SpawnCardNode: aid += 1.75; break;
                case ModifyStatsNode: aid += 1.65; break;
                case WinMatchNode: aid += 7; break;
                case ConditionalNode conditional:
                    var a = Evaluate(conditional.Then);
                    var b = Evaluate(conditional.Else);
                    aid += (a.aid + b.aid) * .52;
                    harm += (a.harm + b.harm) * .52;
                    break;
            }
        }
        return (Math.Min(aid, 15), Math.Min(harm, 15));
    }
}
