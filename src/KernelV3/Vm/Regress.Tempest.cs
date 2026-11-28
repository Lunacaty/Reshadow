using System;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void TempestMechanics(Action<string, bool, string> check)
    {
        AlliedPlayWatcher(check);
        NecromancyEvents(check);
        TemporaryFanfareSuppression(check);
        ResetAttackAction(check);
        ShadowResourceIsSeparate(check);
        LeaderStrikeDamage(check);
    }

    private static void AlliedPlayWatcher(Action<string, bool, string> check)
    {
        var state = CoreState(2171, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var watcher = parser.ParseAbilities("""
            on_play on(self:board other All) if count(self:hand<Follower> other All where prop:BaseCardId = 761) = 0:
                add_to_hand 1 #761
            """);
        bool parsed = parser.Errors.Count == 0 && watcher.Count == 1;
        state.RegisterCard(CoreCard(760, "Play observer fixture", CardKind.Amulet, 0, 0, watcher));
        state.RegisterCard(CoreCard(761, "Refill fixture", CardKind.Follower, 1, 1));
        state.RegisterCard(CoreCard(762, "Play event spell fixture", CardKind.Spell, 0, 0));
        state.WriteCounter(0, state.Schema.Counter("pp"), 8);
        bool played = turns.PlayCard(0, state.CreateEntity(760, ZoneRef.Hand, 0), vm);
        bool ignoresSelf = state.Players[0].Hand.Count == 0;
        played &= turns.PlayCard(0, state.CreateEntity(762, ZoneRef.Hand, 0), vm);
        var firstRefill = state.Players[0].Hand.SingleOrDefault();
        played &= turns.PlayCard(0, state.CreateEntity(762, ZoneRef.Hand, 0), vm);
        bool noExtra = state.Players[0].Hand.Count == 1 && state.Players[0].Hand[0] == firstRefill;
        played &= firstRefill != null && turns.PlayCard(0, firstRefill, vm);
        var next = state.Players[0].Hand.SingleOrDefault();
        if (next != null) state.BanishEntity(next);
        state.ActivePlayer = vm.CurrentTurnOwner = 1;
        state.WriteCounter(1, state.Schema.Counter("pp"), 1);
        played &= turns.PlayCard(1, state.CreateEntity(762, ZoneRef.Hand, 1), vm);
        check("出牌旁观监听按己方其他牌触发，覆盖法术和同回合重复补牌", parsed && played && ignoresSelf && noExtra
            && next?.Def.CardId == 761 && next != firstRefill && state.Players[0].Hand.Count == 0,
            $"played={played} ignoresSelf={ignoresSelf} noExtra={noExtra} refill={next?.Def.CardId}");
    }

    private static void NecromancyEvents(Action<string, bool, string> check)
    {
        var state = CoreState(2172, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var refund = parser.ParseAbilities("on_necromancy: gain_shadows event_amount");
        var listener = CoreCard(763, "Necromancy observer fixture", CardKind.Follower, 1, 2, refund);
        var branches = parser.ParseAbilities("""
            on_play:
                pay shadow(3):
                    counter audit_a by 1
                pay shadow(4):
                    counter audit_b by 1
                pay shadow(99):
                    counter audit_c by 1
                counter shadow by -1
            """);
        var header = parser.ParseAbilities("""
            on_play [necromancy(5)]:
                if ctr:shadow >= 0:
                    counter audit_head by 1
            """);
        var branchCard = CoreCard(764, "Branch payment fixture", CardKind.Spell, 0, 0, branches);
        state.RegisterCard(listener);
        state.RegisterCard(branchCard);
        state.RegisterCard(CoreCard(765, "Header payment fixture", CardKind.Spell, 0, 0, header));
        state.CreateEntity(763, ZoneRef.Board, 0);
        var shadow = state.Schema.Counter("shadow");
        state.WriteCounter(0, shadow, 12);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        bool played = turns.PlayCard(0, state.CreateEntity(764, ZoneRef.Hand, 0), vm);
        played &= turns.PlayCard(0, state.CreateEntity(765, ZoneRef.Hand, 0), vm);
        var burial = new VmEvent { Kind = CoreEvent.OnBurialRite, PlayerId = 0, Amount = 9 };
        vm.EnqueueEvent(burial);
        vm.StepUntilBlocked();
        bool spent = CostExecutor.TrySpendNecromancy(state, 0, null, 99);
        state.WriteCounter(1, shadow, 7);
        CostExecutor.TrySpendNecromancy(state, 1, null, 2);
        vm.StepUntilBlocked();
        var amounts = state.EventLog.Where(e => e.Kind == CoreEvent.OnNecromancy).Select(e => e.Amount).ToArray();
        check("唤灵按实际消耗发独立事件，普通扣墓场、失败与葬送各走自己的路径", played && !spent
            && amounts.SequenceEqual(new[] { 3, 4, 5, 2 }) && state.ReadCounter(0, shadow) == 13
            && state.ReadCounter(1, shadow) == 5 && state.ReadCounter(0, state.Schema.Counter("audit_c")) == 0,
            $"amounts={string.Join(',', amounts)} shadow={state.ReadCounter(0, shadow)}/{state.ReadCounter(1, shadow)}");

        bool RoundTrips(CardDef card)
        {
            var text = AstCanonicalPrinter.PrintCard(card);
            var parsed = parser.ParseCard(text);
            var blocks = new Diy.DiyBlockDecompiler(state.Schema).Decompile(card);
            var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(blocks);
            return parsed != null && parser.Errors.Count == 0 && AstCanonicalPrinter.PrintCard(parsed) == text
                && rebuilt.Ok && AstCanonicalPrinter.PrintCard(rebuilt.Def) == text;
        }
        check("唤灵事件数值和付款块跨 PyAST 与 DIY 积木保真", RoundTrips(listener) && RoundTrips(branchCard)
            && new ChineseCardPrinter().PrintCard(listener).Contains("发动唤灵"), "含付款和事件数值");
    }

    private static void TemporaryFanfareSuppression(Action<string, bool, string> check)
    {
        var state = CoreState(2173, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var lockAbilities = parser.ParseAbilities("""
            fanfare:
                set_cost self:hand<Follower> All to 0 [dur=ThisTurn]
                grant_keyword no_fanfare to self:leader [dur=ThisTurn]
                grant_ability to $self [dur=ThisTurn]:
                    on_enter on(self:board<Follower> other All):
                        grant_keyword cannot_attack_leaders to $trigger [dur=ThisTurn]
            """);
        bool parsed = parser.Errors.Count == 0;
        parser.ParseAbilities("on_enter [dur=ThisTurn]: gain_shadows 1");
        bool invalidHeader = parser.Errors.Any(e => e.Contains("能力头不能声明 dur"));
        var followerAbilities = parser.ParseAbilities("fanfare: select opponent:board<Follower> Choose(1)");
        var amuletAbilities = parser.ParseAbilities("fanfare: deal 2 damage to opponent:leader");
        var spellAbilities = parser.ParseAbilities("on_play: deal 3 damage to opponent:leader");
        state.RegisterCard(CoreCard(766, "Temporary seal fixture", CardKind.Follower, 1, 2, lockAbilities));
        state.RegisterCard(CoreCard(767, "Follower fanfare fixture", CardKind.Follower, 1, 2, followerAbilities));
        state.RegisterCard(CoreCard(768, "Amulet fanfare fixture", CardKind.Amulet, 0, 0, amuletAbilities));
        state.RegisterCard(CoreCard(769, "Unaffected spell fixture", CardKind.Spell, 0, 0, spellAbilities));
        state.CreateEntity(767, ZoneRef.Board, 1);
        state.CreateEntity(767, ZoneRef.Board, 1);
        state.WriteCounter(0, state.Schema.Counter("pp"), 8);
        var priorHand = state.CreateEntity(767, ZoneRef.Hand, 0);
        bool played = turns.PlayCard(0, state.CreateEntity(766, ZoneRef.Hand, 0), vm);
        var follower = state.CreateEntity(767, ZoneRef.Hand, 0);
        var prompt = PreChoiceInspector.Inspect(state, follower, PlayerActionKind.PlayCard, Array.Empty<int[]>()).Prompt;
        played &= turns.PlayCard(0, follower, vm);
        played &= turns.PlayCard(0, state.CreateEntity(768, ZoneRef.Hand, 0), vm);
        played &= turns.PlayCard(0, state.CreateEntity(769, ZoneRef.Hand, 0), vm);
        var cannotAttack = state.Schema.Keyword("cannot_attack_leaders");
        var suppress = state.Schema.Keyword("suppress_fanfare");
        bool active = prompt == null && vm.Pending == null && follower.Keywords.Contains(cannotAttack)
            && state.Players[0].Leader.Keywords.Contains(suppress) && state.Players[1].Leader.Life == 18
            && state.EffectiveCost(priorHand) == 0;
        turns.EndTurn(0, vm);
        var after = state.SpawnCard(767, ZoneRef.Board, 0);
        vm.StepUntilBlocked();
        played &= turns.PlayCard(0, state.CreateEntity(768, ZoneRef.Hand, 0), vm);
        check("主战者暂时封印本方随从与护符入场曲，阻止错误预选，法术与限时监听正常结算",
            parsed && invalidHeader && played && active && after != null && !after.Keywords.Contains(cannotAttack)
            && !follower.Keywords.Contains(cannotAttack) && !state.Players[0].Leader.Keywords.Contains(suppress)
            && state.Players[1].Leader.Life == 16 && state.EffectiveCost(priorHand) == 1,
            $"blocked={active} invalidDuration={invalidHeader} life={state.Players[1].Leader.Life}");
    }

    private static void ResetAttackAction(Action<string, bool, string> check)
    {
        var state = CoreState(2174, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var ability = parser.ParseAbilities("on_play: reset_attack $selected").Single();
        state.RegisterCard(CoreCard(770, "Attacker fixture", CardKind.Follower, 2, 4));
        var attacker = state.CreateEntity(770, ZoneRef.Board, 0);
        attacker.EnteredTurn = -1;
        var leader = state.Players[1].Leader;
        var combat = new CombatResolver(state, state.Schema);
        combat.ExecuteCombat(attacker, leader, vm);
        bool spent = attacker.AttackedThisTurn && !combat.CanAttack(attacker, leader, out _);
        var scope = new VmScope { Controller = 0 };
        scope.Bind(TargetSpec.SlotSelected, new[] { attacker });
        vm.PushAbility(ability, scope);
        vm.StepUntilBlocked();
        bool reset = !attacker.AttackedThisTurn && attacker.AttacksThisTurn == 0;
        combat.ExecuteCombat(attacker, leader, vm);
        var fresh = state.SpawnCard(770, ZoneRef.Board, 0);
        scope.Bind(TargetSpec.SlotSelected, new[] { fresh });
        vm.PushAbility(ability, scope);
        vm.StepUntilBlocked();
        var fixture = CoreCard(771, "Attack reset fixture", CardKind.Spell, 0, 0, new[] { ability });
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(fixture));
        check("重置攻击允许再攻击，仍遵守召唤失调并保留积木往返", spent && reset && leader.Life == 17
            && !combat.CanAttack(fresh, leader, out _) && rebuilt.Ok && AstCanonicalPrinter.PrintCard(rebuilt.Def) == AstCanonicalPrinter.PrintCard(fixture),
            $"spent={spent} reset={reset} life={leader.Life}");
    }

    private static void ShadowResourceIsSeparate(Action<string, bool, string> check)
    {
        var state = CoreState(2175, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var ability = parser.ParseAbilities("""
            on_play:
                restore ctr:shadow life to self:leader
                counter shadow = 0
            """).Single();
        state.RegisterCard(CoreCard(772, "Graveyard entity fixture", CardKind.Follower, 1, 1));
        var corpse = state.CreateEntity(772, ZoneRef.Cemetery, 0);
        state.Players[0].Leader.Life = 8;
        var shadow = state.Schema.Counter("shadow");
        state.WriteCounter(0, shadow, 5);
        vm.PushAbility(ability, new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        check("按墓场点数回复并清零墓场资源，原实体仍可供区域检索", state.Players[0].Leader.Life == 13
            && state.ReadCounter(0, shadow) == 0 && corpse.Zone == ZoneRef.Cemetery, $"life={state.Players[0].Leader.Life}");
    }

    private static void LeaderStrikeDamage(Action<string, bool, string> check)
    {
        (int life, int maxLife, bool lost) Run(bool barrier)
        {
            var state = CoreState(2176, out _, out var vm);
            var parser = new AstCanonicalParser(state.Schema);
            var abilities = parser.ParseAbilities("""
                strike if is CurrentAttackHitLeader($trigger):
                    adjust_life opponent:leader to 0
                """);
            state.RegisterCard(CoreCard(773, "Leader strike fixture", CardKind.Follower, 2, 2, abilities));
            var attacker = state.CreateEntity(773, ZoneRef.Board, 0);
            attacker.EnteredTurn = -1;
            var defender = state.Players[1].Leader;
            if (barrier) defender.Keywords.Add(state.Schema.Keyword("barrier"));
            new CombatResolver(state, state.Schema).ExecuteCombat(attacker, defender, vm);
            return (defender.Life, defender.MaxLife, state.Players[1].LostByLifeOut);
        }

        var unprotected = Run(false);
        var protectedLeader = Run(true);
        check("攻击主战者时将生命降到零走伤害管线，屏障仍可抵消能力伤害",
            unprotected == (0, 21, true) && protectedLeader == (19, 21, false),
            $"unprotected={unprotected} protected={protectedLeader}");
    }
}
