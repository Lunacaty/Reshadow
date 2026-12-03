using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Diy;
using ShadowverseFan.KernelV3.Lang;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void GodwyrmMechanics(Action<string, bool, string> check)
    {
        PlayPointPaymentsAndDeckBanish(check);
        TemporaryHealingLimit(check);
        EntryTraitHistory(check);
        SpellTraitsAndDamageAmount(check);
    }

    private static void PlayPointPaymentsAndDeckBanish(Action<string, bool, string> check)
    {
        string data = CardPackLoader.ResolveDataRoot();
        var config = PoolConfigLoader.LoadPool(Path.Combine(data, "一代", "一代.pool.json"));
        var catalog = ShadowverseFan.KernelV3.Packs.GlobalCatalog.LoadAll(CardPackLoader.ResolveDataRoot());
        var built = CardPoolBuilder.Build(config, catalog.Packs);
        if (!built.Ok)
        {
            check("RGW 实付能量点与牌库放逐", false, string.Join(" | ", built.Errors));
            return;
        }
        var state = built.Pool.CreateBattleState(seed: 2501);
        var parser = new AstCanonicalParser(state.Schema);
        var payer = parser.ParseCard("""
            card 992501 "Payment fixture" (Spell, cost=2):
                on_play:
                    pay pp(1):
                        counter x on $self = ctr:spent_pp_this_match
            """);
        bool grammar = parser.Errors.Count == 0 && parser.Warnings.Count == 0;
        var printed = AstCanonicalPrinter.PrintCard(payer);
        var blocks = new DiyBlockCompiler(state.Schema).Compile(new DiyBlockDecompiler(state.Schema).Decompile(payer));
        grammar &= blocks.Ok && AstCanonicalPrinter.PrintCard(blocks.Def) == printed && printed.Contains("pay pp(1)");
        state.RegisterCard(payer);
        state.RegisterCard(parser.ParseCard("""
            card 992502 "Invocation fixture" (Follower, cost=8, atk=2, life=3):
                turn_end zone=Deck turn=Self if ctr:spent_pp_this_match >= 8:
                    invoke_self -> $summoned
                    if count($summoned) > 0:
                        banish opponent:deck<Card> Random(max(0, count(opponent:deck<Card> All) - 4))
            """));
        grammar &= parser.Errors.Count == 0 && parser.Warnings.Count == 0;
        state.RegisterCard(parser.ParseCard("""
            card 992503 "Alternate payment fixture" (Follower, cost=8, atk=1, life=2):
                accelerate #992503 (cost=3):
                    on_play:
                        counter pp by 1
            """));
        grammar &= parser.Errors.Count == 0;
        state.RegisterCard(CoreCard(992504, "Order fixture", CardKind.Follower, 1, 2));
        var match = new MatchRunner(state);
        int[] deck = Enumerable.Repeat(992504, 17).ToArray();
        match.Start(0, deck, deck);
        match.ConfirmMulligan();
        var turns = match.Turns;
        var counter = state.Schema.Counter("spent_pp_this_match");
        var pp = state.Schema.Counter("pp");
        int Total(int player = 0) => state.ReadCounter(player, counter);
        var invoker = state.CreateEntity(992502, ZoneRef.Deck, 0);
        var spell = state.CreateEntity(992501, ZoneRef.Hand, 0);
        state.WriteCounter(0, pp, 3);
        bool paid = turns.PlayCard(0, spell, match.Vm) && Total() == 3
            && state.ReadEntityCounter(spell, state.Schema.Counter("x")) == 3
            && !turns.SpendPp(0, 1) && turns.SpendPp(0, 0) && Total() == 3;
        match.EndTurn();
        bool belowThreshold = invoker.Zone == ZoneRef.Deck && state.Players[1].Banished.Count == 0;
        state.WriteCounter(1, pp, 2);
        bool isolated = turns.SpendPp(1, 2) && Total(1) == 2 && Total() == 3;
        match.EndTurn();
        state.WriteCounter(0, pp, 3);
        bool accelerate = turns.PlayCard(0, state.CreateEntity(992503, ZoneRef.Hand, 0), match.Vm)
            && Total() == 6 && state.ReadCounter(0, pp) == 1;
        state.Players[0].BonusPp = 1;
        bool extra = turns.SpendPp(0, 2) && Total() == 8 && state.Players[0].BonusPp == 0;
        var previousOrder = state.Players[1].Deck.ToArray();
        match.EndTurn();
        bool invoked = invoker.Zone == ZoneRef.Board && state.Players[1].Deck.Count == 3
            && state.Players[1].Banished.Count == previousOrder.Length - 4
            && state.Players[1].Deck.SequenceEqual(previousOrder.Where(e => e.Zone == ZoneRef.Deck));
        var trim = parser.ParseAbilities("on_play: banish opponent:deck<Card> Random(max(0, count(opponent:deck<Card> All) - 4))").Single();
        var survivors = state.Players[1].Deck.ToArray();
        match.Vm.PushBody(trim.Body, new VmScope { Controller = 0 });
        match.Vm.StepUntilBlocked();
        bool shortDeck = state.Players[1].Deck.SequenceEqual(survivors);
        check("RGW 实付能量点、双方独立、瞬念召唤后随机放逐超出数量",
            grammar && paid && belowThreshold && isolated && accelerate && extra && invoked && shortDeck,
            $"grammar={grammar} paid={paid} below={belowThreshold} isolated={isolated} accelerate={accelerate} extra={extra} invoked={invoked} short={shortDeck}");
    }

    private static void TemporaryHealingLimit(Action<string, bool, string> check)
    {
        var state = CoreState(2502, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var limiter = parser.ParseAbilities("on_play: grant_keyword heal_cap_one to opponent:leader [dur=UntilEndOfOpponentTurn]").Single();
        var restores = parser.ParseAbilities("""
            on_play:
                fully_restore opponent:leader
                restore 3 life to self:leader
            """).Single();
        var scope = new VmScope { Controller = 0 };
        var ownLeader = state.Players[0].Leader;
        var enemyLeader = state.Players[1].Leader;
        ownLeader.Life = enemyLeader.Life = 10;
        vm.PushBody(limiter.Body, scope);
        vm.StepUntilBlocked();
        bool setup = parser.Errors.Count == 0;
        vm.PushBody(restores.Body, scope);
        vm.StepUntilBlocked();
        bool ability = ownLeader.Life == 13 && enemyLeader.Life == 11;
        turns.EndTurn(0, vm);
        state.ActivePlayer = vm.CurrentTurnOwner = 1;
        state.RegisterCard(CoreCard(992505, "Drain fixture", CardKind.Follower, 3, 7));
        var attacker = state.CreateEntity(992505, ZoneRef.Board, 1);
        attacker.EnteredTurn = 0;
        attacker.Keywords.Add(state.Schema.Keyword("drain"));
        new CombatResolver(state, state.Schema).ExecuteCombat(attacker, ownLeader, vm);
        bool drain = enemyLeader.Life == 12;
        turns.EndTurn(1, vm);
        vm.PushBody(restores.Body, scope);
        vm.StepUntilBlocked();
        check("RGW 治疗上限覆盖完全回复和虹吸，并按施术者对手回合到期",
            setup && ability && drain && enemyLeader.Life == enemyLeader.MaxLife,
            $"ability={ability} drain={drain} expired={enemyLeader.Life == enemyLeader.MaxLife}");
    }

    private static void EntryTraitHistory(Action<string, bool, string> check)
    {
        var state = CoreState(2503, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(parser.ParseCard("card 992506 \"Typed unit fixture\" (Follower, atk=1, life=2):\n    traits: [Fixture]"));
        state.RegisterCard(parser.ParseCard("card 992507 \"Typed amulet fixture\" (Amulet):\n    traits: [Fixture]"));
        state.RegisterCard(CoreCard(992508, "Unmarked fixture", CardKind.Follower, 1, 2));
        var reentered = state.CreateEntity(992506, ZoneRef.Board, 0);
        state.MoveEntity(reentered, ZoneRef.Hand, 0);
        state.MoveEntity(reentered, ZoneRef.Board, 0);
        var amulet = state.CreateEntity(992507, ZoneRef.Board, 0);
        amulet.Traits.Clear();
        state.CreateEntity(992508, ZoneRef.Board, 0).Traits.Add(state.Schema.Trait("Fixture"));
        state.CreateEntity(992506, ZoneRef.Board, 1);
        var counter = parser.ParseAbilities("""
            on_play:
                counter x on $self = count(self:board<Card> history=EnteredThisMatch All where has trait Fixture and other than $self)
            """).Single();
        vm.PushBody(counter.Body, new VmScope { Controller = 0, Source = EntityRef.From(reentered) });
        vm.StepUntilBlocked();
        int count = state.ReadEntityCounter(reentered, state.Schema.Counter("x"));
        check("RGW 入场历史读取当时的兵种，并只排除当前这次入场", parser.Errors.Count == 0 && count == 2, $"count={count}");
    }

    private static void SpellTraitsAndDamageAmount(Action<string, bool, string> check)
    {
        var state = CoreState(2504, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var effects = parser.ParseAbilities("""
            on_play:
                grant_trait Fixture to self:hand<Spell> All
                grant_trait Fixture to self:deck<Spell> All
            """).Single();
        state.RegisterCard(CoreCard(992509, "Spell fixture", CardKind.Spell, 0, 0));
        state.RegisterCard(CoreCard(992510, "Unit fixture", CardKind.Follower, 1, 2));
        var hand = state.CreateEntity(992509, ZoneRef.Hand, 0);
        var deck = state.CreateEntity(992509, ZoneRef.Deck, 0);
        var unit = state.CreateEntity(992510, ZoneRef.Hand, 0);
        var enemy = state.CreateEntity(992509, ZoneRef.Hand, 1);
        vm.PushBody(effects.Body, new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        state.DrawCards(0, 1);
        var trait = state.Schema.Trait("Fixture");
        bool traits = deck.Zone == ZoneRef.Hand && deck.Traits.Contains(trait) && hand.Traits.Contains(trait)
            && !unit.Traits.Contains(trait) && !enemy.Traits.Contains(trait);
        var watcher = parser.ParseCard("""
            card 992511 "Damage event fixture" (Follower, atk=1, life=9):
                on_damaged on(self:leader) if event_amount >= 4:
                    restore 2 life to self:leader
                    deal 1 damage to $self
            """);
        state.RegisterCard(watcher);
        var host = state.CreateEntity(992511, ZoneRef.Board, 0);
        var leader = state.Players[0].Leader;
        var cap = state.Schema.Keyword("damage_cap");
        leader.KeywordValues[cap] = 3;
        state.ApplyDamage(leader, 6, 1);
        leader.KeywordValues.Remove(cap);
        state.ApplyDamage(leader, 4, 1);
        state.ApplyDamage(leader, 2, 1);
        vm.StepUntilBlocked();
        bool amount = leader.Life == 14 && host.Life == 8;
        check("RGW 手牌和牌库授予兵种，伤害阈值读取各次实际伤害",
            parser.Errors.Count == 0 && traits && amount, $"traits={traits} life={leader.Life} host={host.Life}");
    }
}
