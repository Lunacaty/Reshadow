using System;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Diy;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void CombatDamageByLifeUntilTurnEnd(Action<string, bool, string> check)
    {
        var state = CoreState(2242, out var turns, out var vm, new MatchRules { AllowZeroDamageAttacks = true });
        var parser = new AstCanonicalParser(state.Schema);
        var provider = parser.ParseCard("""
            card 870 "Combat grant fixture" (Amulet, cost=2):
                on_attack on(self:board<Follower> All where has clan 主教):
                    grant_keyword attack_by_life to $trigger [dur=ThisTurn]
            """);
        string canonical = AstCanonicalPrinter.PrintCard(provider);
        var blockCard = new DiyBlockCompiler(state.Schema).Compile(new DiyBlockDecompiler(state.Schema).Decompile(provider));
        bool roundTrip = parser.Errors.Count == 0 && blockCard.Ok && AstCanonicalPrinter.PrintCard(blockCard.Def) == canonical
            && new ChineseCardPrinter().PrintCard(provider).Contains("直到本回合结束");
        state.RegisterCard(provider);
        state.RegisterCard(parser.ParseCard("""
            card 871 "Attacker fixture" (Follower, clan=主教, atk=0, life=7):
                clash:
                    select opponent:board<Follower> Choose(1)
                    buff $self +0/+2
            """));
        state.RegisterCard(CoreCard(872, "Defender fixture", CardKind.Follower, 2, 10));
        state.RegisterCard(parser.ParseCard("card 873 \"Neutral follower fixture\" (Follower, clan=中立, atk=1, life=7):"));
        var amulet = state.CreateEntity(870, ZoneRef.Board, 0);
        var attacker = state.CreateEntity(871, ZoneRef.Board, 0);
        var neutral = state.CreateEntity(873, ZoneRef.Board, 0);
        var defender = state.CreateEntity(872, ZoneRef.Board, 1);
        state.CreateEntity(872, ZoneRef.Board, 1);
        var enemy = state.Players[1].Leader;
        var combat = new CombatResolver(state, state.Schema);
        var lifeDamage = state.Schema.Keyword("combat_damage_by_life");
        attacker.EnteredTurn = neutral.EnteredTurn = defender.EnteredTurn = 0;
        attacker.KeywordValues[state.Schema.Keyword("max_attacks_per_turn")] = 2;
        attacker.Life = 5;

        bool startsUnmodified = !state.HasEffectiveKeyword(attacker, lifeDamage) && combat.CanAttack(attacker, defender, out _);
        combat.ExecuteCombat(neutral, enemy, vm);
        bool clanScoped = enemy.Life == 20 && !state.HasEffectiveKeyword(neutral, lifeDamage);
        combat.ExecuteCombat(attacker, defender, vm);
        var pending = vm.Pending;
        bool beforeDamage = pending?.Kind == ChoiceKind.SelectTarget && state.HasEffectiveKeyword(attacker, lifeDamage)
            && defender.Life == 10 && attacker.Life == 5 && attacker.Attack == 0;
        if (pending != null) vm.SubmitChoice(pending.ChoiceId, new[] { defender.EntityId });
        vm.StepUntilBlocked();
        bool firstCombat = defender.Life == 3 && attacker.Life == 5 && attacker.Attack == 0;

        state.BanishEntity(amulet);
        combat.ExecuteCombat(attacker, enemy, vm);
        bool continuesThisTurn = enemy.Life == 15 && state.HasEffectiveKeyword(attacker, lifeDamage);
        turns.EndTurn(0, vm);
        bool expired = !state.HasEffectiveKeyword(attacker, lifeDamage);
        state.CreateEntity(872, ZoneRef.Deck, 1);
        turns.StartTurn(1, vm);
        combat.ExecuteCombat(defender, attacker, vm);
        if (vm.Pending is { } retaliationChoice) vm.SubmitChoice(retaliationChoice.ChoiceId, new[] { defender.EntityId });
        vm.StepUntilBlocked();
        bool normalRetaliation = defender.Life == 3 && attacker.Attack == 0 && !state.HasEffectiveKeyword(attacker, lifeDamage);

        check("限时生命伤害从当前攻击生效，读取交战效果之后的当前生命，回合结束后反击恢复按攻击力",
            roundTrip && parser.Errors.Count == 0 && startsUnmodified && clanScoped && beforeDamage && firstCombat
            && continuesThisTurn && expired && normalRetaliation,
            $"roundTrip={roundTrip} starts={startsUnmodified} clan={clanScoped} pending={beforeDamage} first={firstCombat} sameTurn={continuesThisTurn} expired={expired} retaliation={normalRetaliation}");

        CombatKeywordGrantOverlap(check);
        SameNameAcrossCardIds(check);
    }

    private static void CombatKeywordGrantOverlap(Action<string, bool, string> check)
    {
        var state = CoreState(2243, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var temporary = parser.ParseAbilities("on_play: grant_keyword attack_by_life to $self [dur=ThisTurn]").Single();
        var permanent = parser.ParseAbilities("on_play: grant_keyword attack_by_life to $self").Single();
        var remove = parser.ParseAbilities("on_play: remove_keyword attack_by_life from $self").Single();
        state.RegisterCard(CoreCard(874, "Keyword overlap fixture", CardKind.Follower, 1, 3));
        var permanentThenTemporary = state.CreateEntity(874, ZoneRef.Board, 0);
        var temporaryThenPermanent = state.CreateEntity(874, ZoneRef.Board, 0);
        var onlyTemporary = state.CreateEntity(874, ZoneRef.Board, 0);
        var temporaryRemoved = state.CreateEntity(874, ZoneRef.Board, 0);

        void Grant(RuntimeEntity entity, AbilityDef ability)
        {
            vm.PushAbility(ability, new VmScope { Controller = 0, Source = EntityRef.From(entity) });
            vm.StepUntilBlocked();
        }

        Grant(permanentThenTemporary, permanent);
        Grant(permanentThenTemporary, temporary);
        Grant(temporaryThenPermanent, temporary);
        Grant(temporaryThenPermanent, permanent);
        Grant(onlyTemporary, temporary);
        Grant(onlyTemporary, temporary);
        Grant(temporaryRemoved, temporary);
        Grant(temporaryRemoved, remove);
        bool cleared = temporaryRemoved.TempModifiers.All(m => !m.IsKeywordGrant);
        turns.EndTurn(0, vm);
        var keyword = state.Schema.Keyword("combat_damage_by_life");
        check("永久关键词与限时授予重叠时，到期只撤销限时效果",
            parser.Errors.Count == 0 && cleared
            && state.HasEffectiveKeyword(permanentThenTemporary, keyword)
            && state.HasEffectiveKeyword(temporaryThenPermanent, keyword)
            && !state.HasEffectiveKeyword(onlyTemporary, keyword)
            && !state.HasEffectiveKeyword(temporaryRemoved, keyword), "覆盖永久授予前后顺序、重复限时授予与显式移除");
    }

    private static void SameNameAcrossCardIds(Action<string, bool, string> check)
    {
        var state = CoreState(2244, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(parser.ParseCard("""
            card 875 "Named fixture" (Amulet, cost=1):
                fanfare:
                    counter matching_names by count(self:board<Amulet> other All where named "Named fixture")
            """));
        state.RegisterCard(CoreCard(876, "Named fixture", CardKind.Amulet, 0, 0));
        state.RegisterCard(CoreCard(877, "Different fixture", CardKind.Amulet, 0, 0));
        state.CreateEntity(876, ZoneRef.Board, 1);
        state.CreateEntity(877, ZoneRef.Board, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 2);
        var counter = state.Schema.Counter("matching_names");

        var first = state.CreateEntity(875, ZoneRef.Hand, 0);
        bool noMatch = turns.PlayCard(0, first, vm) && state.ReadCounter(0, counter) == 0;
        state.BanishEntity(first);
        state.CreateEntity(876, ZoneRef.Board, 0);
        var second = state.CreateEntity(875, ZoneRef.Hand, 0);
        bool reprintMatches = turns.PlayCard(0, second, vm) && state.ReadCounter(0, counter) == 1;
        check("同名护符检查排除自己和敌方，跨卡号识别同名版本", parser.Errors.Count == 0 && noMatch && reprintMatches,
            $"noMatch={noMatch} reprint={reprintMatches}");
    }
}
