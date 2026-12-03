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
    private static void DawnOfCalamityMechanics(Action<string, bool, string> check)
    {
        NecromancyPoolTotal(check);
        CrystallizePropertiesAndGroupedFilter(check);
        HandAdditionAuraOrigins(check);
    }

    private static void NecromancyPoolTotal(Action<string, bool, string> check)
    {
        const int invocation = 991901, spender = 991902, filler = 991903;
        var root = CardPackLoader.ResolveDataRoot();
        var config = PoolConfigLoader.LoadPool(Path.Combine(root, "一代", "一代.pool.json"));
        var catalog = ShadowverseFan.KernelV3.Packs.GlobalCatalog.LoadAll(CardPackLoader.ResolveDataRoot());
        var built = CardPoolBuilder.Build(config, catalog.Packs);
        if (!built.Ok)
        {
            check("DOC 卡池死灵术累加", false, string.Join(" | ", built.Errors));
            return;
        }
        var state = built.Pool.CreateBattleState(seed: 807);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(parser.ParseCard("""
            card 991901 "Invocation fixture" (Follower, cost=1, atk=1, life=2):
                turn_start zone=Deck turn=Self if ctr:necromancy_total >= 7:
                    invoke_self
                on_summon if event_secondary_amount == 1:
                    buff $self +1/+0
            """));
        bool grammar = parser.Errors.Count == 0 && parser.Warnings.Count == 0;
        state.RegisterCard(parser.ParseCard("""
            card 991902 "Payment fixture" (Spell, cost=1):
                on_play:
                    pay shadow(4):
                        counter x on $self = ctr:necromancy_total
            """));
        grammar &= parser.Errors.Count == 0 && parser.Warnings.Count == 0;
        state.RegisterCard(CoreCard(filler, "Deck fixture", CardKind.Follower, 1, 2));
        var match = new MatchRunner(state);
        var turns = new TurnRunner(state);
        var deck = Enumerable.Repeat(filler, 24).ToArray();
        match.Start(0, deck, deck);
        match.ConfirmMulligan();
        var first = state.CreateEntity(invocation, ZoneRef.Deck, 0);
        var second = state.CreateEntity(invocation, ZoneRef.Deck, 0);
        var other = state.CreateEntity(invocation, ZoneRef.Deck, 1);
        var shadow = state.Schema.Counter("shadow");
        var total = state.Schema.Counter("necromancy_total");
        var pp = state.Schema.Counter("pp");
        state.WriteCounter(0, shadow, 6);
        state.WriteCounter(1, shadow, 7);
        var spell = state.CreateEntity(spender, ZoneRef.Hand, 0);
        bool paid = turns.PlayCard(0, spell, match.Vm);
        paid &= state.ReadCounter(0, shadow) == 3 && state.ReadCounter(0, total) == 4
            && state.ReadEntityCounter(spell, state.Schema.Counter("x")) == 4;
        bool failed = !CostExecutor.TrySpendNecromancy(state, 0, null, 4) && state.ReadCounter(0, total) == 4;
        state.WriteCounter(0, shadow, 2);
        bool isolated = state.ReadCounter(0, total) == 4 && state.ReadCounter(1, total) == 0
            && CostExecutor.TrySpendNecromancy(state, 1, null, 7);
        match.EndTurn();
        match.EndTurn();
        bool belowThreshold = first.Zone == ZoneRef.Deck && second.Zone == ZoneRef.Deck
            && other.Zone == ZoneRef.Board && state.ReadCounter(1, total) == 7;
        state.WriteCounter(0, pp, 1);
        var played = state.CreateEntity(invocation, ZoneRef.Hand, 0);
        bool regularPlay = turns.PlayCard(0, played, match.Vm) && played.Attack == 1;
        state.WriteCounter(0, shadow, 3);
        bool reached = CostExecutor.TrySpendNecromancy(state, 0, null, 3) && state.ReadCounter(0, total) == 7;
        match.EndTurn();
        match.EndTurn();
        bool invoked = new[] { first, second }.Count(e => e.Zone == ZoneRef.Board && e.Attack == 2) == 1
            && new[] { first, second }.Count(e => e.Zone == ZoneRef.Deck) == 1;
        check("DOC 卡池死灵术累计、独立归属、阈值与能力入场", grammar && paid && failed && isolated
            && belowThreshold && regularPlay && reached && invoked,
            $"grammar={grammar} paid={paid} failed={failed} isolated={isolated} under={belowThreshold} played={regularPlay} reached={reached} invoked={invoked}");
    }

    private static void CrystallizePropertiesAndGroupedFilter(Action<string, bool, string> check)
    {
        const int alternate = 991904, original = 991905, spell = 991906;
        var state = CoreState(808, out var turns, out var vm, new MatchRules { EarthSigilStackBanishes = true });
        var parser = new AstCanonicalParser(state.Schema);
        var card = parser.ParseCard("""
            card 991905 "Crystal fixture" (Follower, cost=5, atk=1, life=2):
                traits: [Fixture]
                keywords: [ward]
                crystallize #991904 (cost=1):
                    traits: [土之印]
                    keywords: [cannot_destroy, untouchable]
                    innate_counter: earth_sigil 2
                    on_leave: restore 1 life to self:leader
            """);
        bool grammar = parser.Errors.Count == 0;
        var canonical = AstCanonicalPrinter.PrintCard(card);
        var parsed = parser.ParseCard(canonical);
        var blocks = new DiyBlockCompiler(state.Schema).Compile(new DiyBlockDecompiler(state.Schema).Decompile(parsed));
        grammar &= parser.Errors.Count == 0 && blocks.Ok && AstCanonicalPrinter.PrintCard(blocks.Def) == canonical;
        state.RegisterCard(card);
        var earthSigil = state.Schema.Counter("earth_sigil");
        var crystal = state.CreateEntity(original, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 1);
        bool alternatePlayed = turns.PlayCard(0, crystal, vm) && crystal.Def.CardId == alternate
            && crystal.Traits.SequenceEqual(new[] { state.Schema.Trait("土之印") })
            && state.HasEffectiveKeyword(crystal, state.Schema.Keyword("untouchable"))
            && !state.HasEffectiveKeyword(crystal, state.Schema.Keyword("ward"))
            && state.ReadCounter(0, earthSigil) == 2;
        var lead = state.Players[0].Leader;
        lead.Life -= 2;
        state.DestroyEntity(crystal);
        bool protectedFromEffect = crystal.Zone == ZoneRef.Board;
        var nextCrystal = state.CreateEntity(original, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 1);
        bool merged = turns.PlayCard(0, nextCrystal, vm)
            && crystal.Zone == ZoneRef.Banished && nextCrystal.Zone == ZoneRef.Board
            && state.ReadCounter(0, earthSigil) == 4 && lead.Life == lead.MaxLife - 1;
        state.WriteCounter(0, earthSigil, 0);
        vm.StepUntilBlocked();
        bool depleted = nextCrystal.Zone == ZoneRef.Cemetery && lead.Life == lead.MaxLife && state.ReadCounter(0, earthSigil) == 0;
        check("DOC 一代土之印合并及归零离场", protectedFromEffect && merged && depleted,
            $"protected={protectedFromEffect} merged={merged} depleted={depleted}");

        var buff = parser.ParseCard("""
            card 991906 "Grouped effect fixture" (Spell, cost=1):
                on_play:
                    buff self:hand<Follower> All where (base_card_id == 991905 or base_card_id == 991907) +1/+1
            """);
        bool filterParses = parser.Errors.Count == 0;
        state.RegisterCard(buff);
        state.RegisterCard(CoreCard(991907, "Second target", CardKind.Follower, 1, 2));
        state.RegisterCard(CoreCard(991908, "Unmatched target", CardKind.Follower, 1, 2));
        var first = state.CreateEntity(original, ZoneRef.Hand, 0);
        var second = state.CreateEntity(991907, ZoneRef.Hand, 0);
        var unrelated = state.CreateEntity(991908, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 1);
        bool targets = turns.PlayCard(0, state.CreateEntity(spell, ZoneRef.Hand, 0), vm)
            && first.Attack == 2 && second.Attack == 2 && unrelated.Attack == 1;
        check("DOC 结晶独立兵种、初始层数、关键词和积木往返", grammar && alternatePlayed,
            $"grammar={grammar} played={alternatePlayed}");
        check("DOC 带括号的 where 可紧接攻防数值", filterParses && targets,
            $"parse={filterParses} targets={targets}");
    }

    private static void HandAdditionAuraOrigins(Action<string, bool, string> check)
    {
        const int listener = 991909, target = 991910;
        var state = CoreState(809, out _, out _);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(parser.ParseCard("""
            card 991909 "Hand aura fixture" (Follower, atk=1, life=2):
                aura turn=Self:
                    duplicate_hand_additions #991910
            """));
        state.RegisterCard(CoreCard(target, "Card fixture", CardKind.Follower, 1, 2));
        state.SpawnCard(listener, ZoneRef.Board, 0);
        state.SpawnCard(listener, ZoneRef.Board, 0);
        state.SpawnCard(target, ZoneRef.Hand, 0);
        bool notStacked = state.Players[0].Hand.Count == 2;
        var board = state.SpawnCard(target, ZoneRef.Board, 0);
        state.MoveEntity(board, ZoneRef.Hand, 0);
        bool returned = state.Players[0].Hand.Count == 4;
        var deck = state.CreateEntity(target, ZoneRef.Deck, 0);
        state.MoveEntity(deck, ZoneRef.Hand, 0);
        bool fromDeck = state.Players[0].Hand.Count == 5;
        state.ActivePlayer = 1;
        state.SpawnCard(target, ZoneRef.Hand, 0);
        bool otherTurn = state.Players[0].Hand.Count == 6;
        check("DOC 加手牌复制的来源、回合和不叠加限制",
            parser.Errors.Count == 0 && notStacked && returned && fromDeck && otherTurn,
            $"nonstack={notStacked} return={returned} deck={fromDeck} other={otherTurn}");
    }
}
