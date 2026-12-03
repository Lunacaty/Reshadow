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
    private static void HeroesMechanics(Action<string, bool, string> check)
    {
        EvolutionPointPayments(check);
        DiscardedCardClan(check);
        HealingSubjectAndOriginalDefense(check);
    }

    private static void EvolutionPointPayments(Action<string, bool, string> check)
    {
        const int watching = 993201, unit = 993202, payer = 993203;
        string data = CardPackLoader.ResolveDataRoot();
        var config = PoolConfigLoader.LoadPool(Path.Combine(data, "一代", "一代.pool.json"));
        var catalog = ShadowverseFan.KernelV3.Packs.GlobalCatalog.LoadAll(CardPackLoader.ResolveDataRoot());
        var built = CardPoolBuilder.Build(config, catalog.Packs);
        if (!built.Ok)
        {
            check("HOS 进化点实际支付", false, string.Join(" | ", built.Errors));
            return;
        }

        var state = built.Pool.CreateBattleState(seed: 3201);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(parser.ParseCard("""
            card 993201 "End turn fixture" (Follower, cost=2, atk=1, life=2):
                turn_end zone=Deck turn=Self if ctr:ep >= 1 and ctr:spent_ep_this_turn >= 1:
                    invoke_self
            """));
        bool syntax = parser.Errors.Count == 0 && parser.Warnings.Count == 0;
        var payment = parser.ParseCard("""
            card 993203 "Spend fixture" (Spell, cost=1):
                on_play:
                    pay ep(1):
                        counter x on $self = ctr:spent_ep_this_turn
            """);
        string printed = AstCanonicalPrinter.PrintCard(payment);
        var blocks = new DiyBlockCompiler(state.Schema).Compile(new DiyBlockDecompiler(state.Schema).Decompile(payment));
        syntax &= parser.Errors.Count == 0 && parser.Warnings.Count == 0 && blocks.Ok
            && AstCanonicalPrinter.PrintCard(blocks.Def) == printed && printed.Contains("pay ep(1)");
        state.RegisterCard(payment);
        state.RegisterCard(CoreCard(unit, "Deck fixture", CardKind.Follower, 1, 2));
        var match = new MatchRunner(state);
        var deck = Enumerable.Repeat(unit, 20).ToArray();
        match.Start(0, deck, deck);
        match.ConfirmMulligan();
        state.TurnNumber = 5;
        state.Players[0].EpUnlocked = state.Players[1].EpUnlocked = true;
        var ep = state.Schema.Counter("ep");
        var spent = state.Schema.Counter("spent_ep_this_turn");
        var first = state.CreateEntity(watching, ZoneRef.Deck, 0);
        var other = state.CreateEntity(watching, ZoneRef.Deck, 1);
        state.WriteCounter(0, ep, 2);
        var free = state.CreateEntity(unit, ZoneRef.Board, 0);
        var automatic = state.CreateEntity(unit, ZoneRef.Board, 0);
        free.Keywords.Add(state.Schema.Keyword("free_evolve"));
        bool freeEvolved = match.Turns.Evolve(0, free, false, match.Vm);
        match.Vm.PushBody(new[] { new EvolveNode { Target = TargetSpec.Self } },
            new VmScope { Controller = 0, Source = EntityRef.From(automatic) });
        match.Vm.StepUntilBlocked();
        bool noCost = freeEvolved && automatic.IsEvolved && state.ReadCounter(0, ep) == 2
            && state.ReadCounter(0, spent) == 0;
        match.EndTurn();
        bool noInvoke = first.Zone == ZoneRef.Deck;

        state.WriteCounter(1, ep, 1);
        var manual = state.CreateEntity(unit, ZoneRef.Board, 1);
        bool paidLast = match.Turns.Evolve(1, manual, false, match.Vm)
            && state.ReadCounter(1, ep) == 0 && state.ReadCounter(1, spent) == 1
            && state.ReadCounter(0, spent) == 0;
        match.EndTurn();
        bool reset = other.Zone == ZoneRef.Deck && state.ReadCounter(1, spent) == 0
            && state.ReadCounter(0, spent) == 0;

        var spell = state.CreateEntity(payer, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 1);
        bool paidAbility = match.Turns.PlayCard(0, spell, match.Vm) && state.ReadCounter(0, ep) == 1
            && state.ReadCounter(0, spent) == 1 && state.ReadEntityCounter(spell, state.Schema.Counter("x")) == 1
            && !CostExecutor.TrySpendEp(state, 0, 2) && state.ReadCounter(0, spent) == 1;
        state.GrantExtraTurns(0, 1);
        match.EndTurn();
        bool invoked = first.Zone == ZoneRef.Board && other.Zone == ZoneRef.Deck && state.ActivePlayer == 0
            && state.ReadCounter(0, spent) == 0 && state.ReadCounter(1, spent) == 0;
        var events = state.EventLog.Where(e => e.Kind == CoreEvent.OnSpendEp).Select(e => (e.PlayerId, e.Amount));
        bool exact = events.SequenceEqual(new[] { (1, 1), (0, 1) });
        check("HOS 实付进化点、双方换回合清零与两个瞬念条件",
            syntax && noCost && noInvoke && paidLast && reset && paidAbility && invoked && exact,
            $"syntax={syntax} free={noCost} noInvoke={noInvoke} lastEp={paidLast} reset={reset} paid={paidAbility} invoked={invoked} exact={exact}");
    }

    private static void DiscardedCardClan(Action<string, bool, string> check)
    {
        const int caster = 993204, selected = 993205, other = 993206, reward = 993207;
        var state = CoreState(3202, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var card = parser.ParseCard("""
            card 993204 "Discard fixture" (Follower, cost=1, atk=1, life=1):
                fanfare:
                    add_to_hand 1 #993206
                    select self:hand<Follower> Choose(1) -> $pick
                    discard $pick -> $discarded
                    if has clan 巫师($discarded):
                        add_to_hand 1 #993207
                    elif has clan 精灵($discarded):
                        counter x on $self = 1
            """);
        bool syntax = parser.Errors.Count == 0;
        string canonical = AstCanonicalPrinter.PrintCard(card);
        var reparsed = parser.ParseCard(canonical);
        var blocks = new DiyBlockCompiler(state.Schema).Compile(new DiyBlockDecompiler(state.Schema).Decompile(reparsed));
        syntax &= parser.Errors.Count == 0 && blocks.Ok && AstCanonicalPrinter.PrintCard(blocks.Def) == canonical
            && AstCanonicalPrinter.PrintCard(reparsed) == canonical && canonical.Contains("has clan 巫师($discarded)");
        state.RegisterCard(card);
        state.RegisterCard(parser.ParseCard("card 993205 \"Target fixture\" (Follower, clan=巫师, atk=1, life=2):"));
        state.RegisterCard(parser.ParseCard("card 993206 \"Other fixture\" (Follower, clan=精灵, atk=1, life=2):"));
        state.RegisterCard(CoreCard(reward, "Reward fixture", CardKind.Follower, 1, 2));
        var chosen = state.CreateEntity(selected, ZoneRef.Hand, 0);
        var source = state.CreateEntity(caster, ZoneRef.Hand, 0);
        while (state.Players[0].Hand.Count < state.Rules.MaxHandSize)
            state.CreateEntity(other, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 1);
        bool played = turns.PlayCard(0, source, vm);
        bool fullAtChoice = state.Players[0].Hand.Count == state.Rules.MaxHandSize;
        if (vm.Pending is { } selection) vm.SubmitChoice(selection.ChoiceId, new[] { chosen.EntityId });
        vm.StepUntilBlocked();
        bool dispatched = played && fullAtChoice && chosen.Zone == ZoneRef.Cemetery
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnDiscard) == 1
            && state.Players[0].Hand.Count == state.Rules.MaxHandSize
            && state.Players[0].Hand.Count(e => e.Def.CardId == reward) == 1
            && state.ReadEntityCounter(source, state.Schema.Counter("x")) == 0;

        var attempt = parser.ParseAbilities("""
            on_play:
                discard $pick -> $discarded
                if has clan 巫师($discarded):
                    add_to_hand 1 #993207
            """).Single();
        var scope = new VmScope { Controller = 0, Source = EntityRef.From(source) };
        scope.Bind("$pick", new[] { chosen });
        scope.Bind("$discarded", new[] { chosen });
        vm.PushBody(attempt.Body, scope);
        vm.StepUntilBlocked();
        bool failedCleared = scope.Read("$discarded").Count == 0
            && state.ReadCounter(0, state.Schema.Counter("cards_discarded_by_ability")) == 0
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnDiscard) == 1
            && state.Players[0].Hand.Count(e => e.Def.CardId == reward) == 1;
        check("HOS 先舍弃再按职业分支，空结果清槽，PyAST 与 DIY 保留槽位",
            syntax && dispatched && failedCleared,
            $"syntax={syntax} dispatched={dispatched} failedCleared={failedCleared}");
    }

    private static void HealingSubjectAndOriginalDefense(Action<string, bool, string> check)
    {
        const int watcher = 993208, printedOne = 993209, printedThree = 993210;
        var state = CoreState(3203, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(parser.ParseCard("""
            card 993208 "Trigger fixture" (Follower, atk=1, life=3):
                on_healed turn=Self on(self:leader):
                    evolve $self
                on_enter on(self:board<Follower> All where prop:BaseLife == 1):
                    grant_keyword rush to $trigger
            """));
        state.RegisterCard(CoreCard(printedOne, "One printed defense", CardKind.Follower, 1, 1));
        state.RegisterCard(CoreCard(printedThree, "Three printed defense", CardKind.Follower, 1, 3));
        var listener = state.CreateEntity(watcher, ZoneRef.Board, 0);
        var one = state.SpawnCard(printedOne, ZoneRef.Board, 0);
        var three = state.SpawnCard(printedThree, ZoneRef.Board, 0);
        one.Life = one.MaxLife = 3;
        three.Life = 1;
        vm.StepUntilBlocked();
        var rush = state.Schema.Keyword("rush");
        bool original = one.Keywords.Contains(rush) && !three.Keywords.Contains(rush);
        var heal = parser.ParseAbilities("on_play: restore 2 life to $sample").Single();
        var scope = new VmScope { Controller = 0 };
        scope.Bind("$sample", new[] { three });
        vm.PushBody(heal.Body, scope);
        vm.StepUntilBlocked();
        bool notFollower = !listener.IsEvolved && three.Life == 3;
        state.Players[0].Leader.Life = 10;
        scope.Bind("$sample", new[] { state.Players[0].Leader });
        vm.PushBody(heal.Body, scope);
        vm.StepUntilBlocked();
        check("HOS 主战者回复触发与原始生命值筛选", parser.Errors.Count == 0
            && original && notFollower && listener.IsEvolved && state.Players[0].Leader.Life == 12,
            $"original={original} excludesFollower={notFollower} evolved={listener.IsEvolved}");
    }
}
