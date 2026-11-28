using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Diy;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void FeedbackKeywordRules(Action<string, bool, string> check)
    {
        ForcedPlayerStates(check);
        PlayFormRestrictions(check);
        MaxPpProtectionAndEvolutionRestriction(check);
    }

    private static void ForcedPlayerStates(Action<string, bool, string> check)
    {
        var state = CoreState(2246, out _, out _);
        var parser = new AstCanonicalParser(state.Schema);
        var aura = parser.ParseCard("""
            card 888 "State fixture" (Amulet):
                aura:
                    grant_keyword enable_avarice to self:leader
                    grant_keyword enable_wrath to self:leader
                on_play if avarice and wrath:
                    draw 1
            """);
        var canonical = AstCanonicalPrinter.PrintCard(aura);
        var rebuilt = new DiyBlockCompiler(state.Schema).Compile(new DiyBlockDecompiler(state.Schema).Decompile(aura));
        bool roundTrip = parser.Errors.Count == 0 && parser.Warnings.Count == 0 && rebuilt.Ok
            && AstCanonicalPrinter.PrintCard(rebuilt.Def) == canonical;
        var rawCounter = parser.ParseAbilities("on_play if ctr:wrath >= 7 or ctr:deck_cards_added_to_hand_this_turn >= 2: draw 1").Single();
        var otherSide = parser.ParseAbilities("on_play if is Wrath(opponent:leader) and is Avarice(opponent:leader): draw 1").Single();
        var eval = new VmEval(state);
        var ally = new VmScope { Controller = 0 };
        var opponent = new VmScope { Controller = 1 };
        var condition = aura.Abilities.Last().Condition;
        bool before = !eval.EvalBool(condition, ally);
        state.RegisterCard(aura);
        var source = state.CreateEntity(888, ZoneRef.Board, 0);
        bool active = eval.EvalBool(condition, ally) && !eval.EvalBool(condition, opponent)
            && eval.EvalBool(otherSide.Condition, opponent) && !eval.EvalBool(rawCounter.Condition, ally);
        state.BanishEntity(source);
        bool left = !eval.EvalBool(condition, ally);
        state.WriteCounter(0, state.Schema.Counter("wrath"), 7);
        state.WriteCounter(0, state.Schema.Counter("deck_cards_added_to_hand_this_turn"), 2);
        bool natural = eval.EvalBool(condition, ally) && eval.EvalBool(rawCounter.Condition, ally);
        check("渴望与狂乱强制状态在光环存在时生效，独立于实际计数", roundTrip && before && active && left && natural,
            $"roundTrip={roundTrip} before={before} aura={active} left={left} natural={natural}");
    }

    private static void PlayFormRestrictions(Action<string, bool, string> check)
    {
        var state = CoreState(2247, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        void Register(string text) => state.RegisterCard(parser.ParseCard(text));
        Register("""
            card 889 "Spell fixture" (Spell, cost=1):
                on_play: select opponent:board<Follower> Choose(1)
            """);
        Register("card 890 \"Amulet fixture\" (Amulet, cost=1):");
        Register("""
            card 891 "Accelerate fixture" (Follower, cost=7, atk=1, life=2):
                accelerate #891 (cost=1):
                    on_play: select opponent:board<Follower> Choose(1)
            """);
        Register("""
            card 892 "Crystallize fixture" (Follower, cost=7, atk=1, life=2):
                crystallize #892 (cost=1):
                    countdown(2)
            """);
        Register("card 893 \"Follower fixture\" (Follower, cost=1, atk=1, life=2):");
        Register("""
            card 894 "Variant fixture" (Follower, cost=1, atk=1, life=2):
                choice: #889
                choice: #893
            """);
        var lockSpells = parser.ParseAbilities("on_play: grant_keyword suppress_spell to opponent:leader [dur=UntilEndOfOpponentTurn]").Single();
        var lockAmulets = parser.ParseAbilities("on_play: grant_keyword suppress_amulet to opponent:leader [dur=UntilEndOfOpponentTurn]").Single();
        void Grant(AbilityDef ability)
        {
            vm.PushAbility(ability, new VmScope { Controller = 1, Source = EntityRef.From(state.Players[1].Leader) });
            vm.StepUntilBlocked();
        }

        state.CreateEntity(893, ZoneRef.Board, 1);
        state.CreateEntity(893, ZoneRef.Board, 1);
        var pp = state.Schema.Counter("pp");
        state.WriteCounter(0, pp, 3);
        Grant(lockSpells);
        var spell = state.CreateEntity(889, ZoneRef.Hand, 0);
        var amulet = state.CreateEntity(890, ZoneRef.Hand, 0);
        var accelerate = state.CreateEntity(891, ZoneRef.Hand, 0);
        var crystallize = state.CreateEntity(892, ZoneRef.Hand, 0);
        var variant = state.CreateEntity(894, ZoneRef.Hand, 0);
        bool spellsOnly = Blocked(spell) && Blocked(accelerate)
            && turns.CanPlayCard(0, amulet, out _) && turns.CanPlayCard(0, crystallize, out _);
        Grant(lockAmulets);
        bool both = Blocked(amulet) && Blocked(crystallize) && state.ReadCounter(0, pp) == 3;
        bool choice = turns.LegalPlayVariants(0, variant)?.Select(c => c.CardId).SequenceEqual(new[] { 893 }) == true
            && !turns.PlayCard(0, variant, vm, variantId: 889) && variant.Def.CardId == 894;
        state.WriteCounter(0, pp, 7);
        bool body = turns.CanPlayCard(0, accelerate, out _) && turns.CanPlayCard(0, crystallize, out _)
            && turns.EvaluateHandCardPresentation(0, accelerate, true).Mode == TurnRunner.HandPlayMode.Normal;

        turns.EndTurn(0, vm);
        state.WriteCounter(0, pp, 3);
        bool expired = new[] { spell, amulet, accelerate, crystallize }.All(c => turns.CanPlayCard(0, c, out _));
        check("法术和护符封锁按实际打出形态判定，并支持抉择及回合到期",
            parser.Errors.Count == 0 && parser.Warnings.Count == 0 && spellsOnly && both && choice && body && expired,
            $"spells={spellsOnly} both={both} choice={choice} body={body} expired={expired}");

        bool Blocked(RuntimeEntity card) => !turns.CanPlayCard(0, card, out _) && !turns.PlayCard(0, card, vm)
            && card.Zone == ZoneRef.Hand && vm.Pending == null
            && turns.EvaluateHandCardPresentation(0, card, true).Mode == TurnRunner.HandPlayMode.Unplayable
            && PreChoiceInspector.Inspect(state, card, PlayerActionKind.PlayCard, Array.Empty<IReadOnlyList<int>>()).Prompt == null;
    }

    private static void MaxPpProtectionAndEvolutionRestriction(Action<string, bool, string> check)
    {
        var state = CoreState(2248, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var max = state.Schema.Counter("max_pp");
        var pp = state.Schema.Counter("pp");
        var ep = state.Schema.Counter("ep");
        state.WriteCounter(0, max, 7);
        state.WriteCounter(1, max, 7);
        state.WriteCounter(0, pp, 7);
        var leader = state.Players[0].Leader;
        Run("on_play: grant_keyword cannot_reduce_pp to self:leader", leader);
        Run("on_play: counter max_pp by -2", leader);
        Run("on_play: counter max_pp on self:leader = 2", leader);
        bool prevented = state.ReadCounter(0, max) == 7
            && state.EventLog.All(e => e.Kind != CoreEvent.OnCounterChange || e.CounterName != "max_pp");
        Run("on_play: counter max_pp on opponent:leader by -2", leader);
        Run("on_play: counter max_pp by 1", leader);
        bool unrelated = turns.SpendPp(0, 3) && state.ReadCounter(0, pp) == 4
            && state.ReadCounter(0, max) == 8 && state.ReadCounter(1, max) == 5;
        check("PP上限保护拦截减少，允许增加和正常支付PP", prevented && unrelated,
            $"prevented={prevented} limit={state.ReadCounter(0, max)} pp={state.ReadCounter(0, pp)}");

        var restrictedDef = parser.ParseCard("card 895 \"Evolution fixture\" (Follower, atk=1, life=2):\n    keywords: [cannot_evolve_with_ep]");
        state.RegisterCard(restrictedDef);
        var restricted = state.CreateEntity(895, ZoneRef.Board, 0);
        state.RegisterCard(CoreCard(896, "Control fixture", CardKind.Follower, 1, 2));
        var control = state.CreateEntity(896, ZoneRef.Board, 0);
        state.WriteCounter(0, ep, 1);
        int beforeEp = state.ReadCounter(0, ep);
        bool manualRejected = beforeEp == 1 && turns.CanEvolve(0, control)
            && !turns.CanEvolve(0, restricted) && !turns.Evolve(0, restricted, false, vm);
        Run("on_play: evolve $self", restricted);
        check("禁止手动EP进化仍允许能力进化", manualRejected && restricted.IsEvolved && state.ReadCounter(0, ep) == beforeEp,
            $"manual={manualRejected} effect={restricted.IsEvolved}");

        void Run(string text, RuntimeEntity source)
        {
            vm.PushAbility(parser.ParseAbilities(text).Single(), new VmScope { Controller = source.PlayerId, Source = EntityRef.From(source) });
            vm.StepUntilBlocked();
        }
    }
}
