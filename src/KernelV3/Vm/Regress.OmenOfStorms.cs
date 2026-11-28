using System;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Diy;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void OmenOfStormsMechanics(Action<string, bool, string> check)
    {
        DamageInBoardEntryOrder(check);
        TemporaryEnemyHandCost(check);
        InvokeLastWordsOnBoard(check);
        OpponentResourceCounter(check);
    }

    private static void DamageInBoardEntryOrder(Action<string, bool, string> check)
    {
        const int spellId = 991920, unitId = 991921, amuletId = 991922;
        var state = CoreState(12301, out var turns, out var vm, new MatchRules { MaxBoardSize = 6 });
        var parser = new AstCanonicalParser(state.Schema);
        var spell = parser.ParseCard("""
            card 991920 "Ranked damage fixture" (Spell, cost=1):
                on_play:
                    deal [5, 3, 2] damage to opponent:board<Follower> sort=EnterOrder All
            """);
        bool parsed = parser.Errors.Count == 0;
        string text = AstCanonicalPrinter.PrintCard(spell);
        var reparsed = parser.ParseCard(text);
        var blocks = new DiyBlockCompiler(state.Schema).Compile(new DiyBlockDecompiler(state.Schema).Decompile(reparsed));
        parsed &= parser.Errors.Count == 0 && blocks.Ok && AstCanonicalPrinter.PrintCard(blocks.Def) == text
            && new ChineseCardPrinter().PrintCard(spell).Contains("按入场顺序");
        parser.ParseAbilities("on_play: deal [1, 2] damage to opponent:leader split");
        parsed &= parser.Errors.Count > 0;

        state.RegisterCard(spell);
        state.RegisterCard(CoreCard(unitId, "Order fixture", CardKind.Follower, 1, 9));
        state.RegisterCard(CoreCard(amuletId, "Non-follower fixture", CardKind.Amulet, 0, 0));
        var earliestId = state.CreateEntity(unitId, ZoneRef.Hand, 1);
        var bounced = state.SpawnCard(unitId, ZoneRef.Board, 1);
        state.CreateEntity(amuletId, ZoneRef.Board, 1);
        var first = state.SpawnCard(unitId, ZoneRef.Board, 1);
        var second = state.SpawnCard(unitId, ZoneRef.Board, 1);
        state.RegisterCard(CoreCard(991928, "Transformed fixture", CardKind.Follower, 3, 9));
        state.TransformEntity(second, 991928);
        state.MoveEntity(earliestId, ZoneRef.Board, 1);
        state.MoveEntity(bounced, ZoneRef.Hand, 1);
        state.MoveEntity(bounced, ZoneRef.Board, 1);
        first.Life = 4;
        state.Players[1].Board.Reverse();
        var descending = parser.ParseAbilities("on_play: select opponent:board<Follower> sort=EnterOrder-desc First(2)")
            .Single().Body.OfType<SelectTargetNode>().Single().Target;
        bool reverse = vm.Eval.Resolve(descending, new VmScope { Controller = 0 })
            .SequenceEqual(new[] { bounced, earliestId });

        state.WriteCounter(0, state.Schema.Counter("pp"), 1);
        int before = state.EventLog.Count;
        bool played = turns.PlayCard(0, state.CreateEntity(spellId, ZoneRef.Hand, 0), vm);
        var events = state.EventLog.Skip(before).ToArray();
        var hits = events.Where(e => e.Kind == CoreEvent.OnDamaged).Select(e => (e.Subject?.EntityId, e.Amount));
        bool exact = hits.SequenceEqual(new (int?, int)[] { (first.EntityId, 5), (second.EntityId, 3), (earliestId.EntityId, 2) })
            && first.Zone == ZoneRef.Cemetery && second.Life == 6 && earliestId.Life == 7 && bounced.Life == 9
            && Array.FindIndex(events, e => e.Kind == CoreEvent.OnDestroy) > Array.FindLastIndex(events, e => e.Kind == CoreEvent.OnDamaged);
        check("OOS 入场顺序、批量伤害与 PyAST/DIY 往返", parsed && reverse && played && exact,
            $"parsed={parsed} reverse={reverse} played={played} exact={exact}");
    }

    private static void TemporaryEnemyHandCost(Action<string, bool, string> check)
    {
        const int effectId = 991923, unitId = 991924;
        var state = CoreState(12302, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var effect = parser.ParseCard("""
            card 991923 "Cost fixture" (Follower, cost=1, atk=1, life=2):
                fanfare:
                    if overflow:
                        increase_cost opponent:hand<Card> All by 1 [dur=UntilStartOfOwnTurn]
            """);
        bool parsed = parser.Errors.Count == 0;
        string canonical = AstCanonicalPrinter.PrintCard(effect);
        var blocks = new DiyBlockCompiler(state.Schema).Compile(new DiyBlockDecompiler(state.Schema).Decompile(effect));
        parsed &= blocks.Ok && AstCanonicalPrinter.PrintCard(blocks.Def) == canonical;
        state.RegisterCard(effect);
        state.RegisterCard(CoreCard(unitId, "Hand fixture", CardKind.Follower, 1, 2));
        foreach (int player in new[] { 0, 1 })
            for (int i = 0; i < 4; i++) state.CreateEntity(unitId, ZoneRef.Deck, player);
        var own = state.CreateEntity(unitId, ZoneRef.Hand, 0);
        var enemy = state.CreateEntity(unitId, ZoneRef.Hand, 1);
        var pp = state.Schema.Counter("pp");
        var maxPp = state.Schema.Counter("max_pp");
        state.WriteCounter(0, maxPp, 2);
        state.WriteCounter(0, pp, 2);
        bool inactive = turns.PlayCard(0, state.CreateEntity(effectId, ZoneRef.Hand, 0), vm) && state.EffectiveCost(enemy) == 1;
        state.WriteCounter(0, maxPp, 7);
        state.WriteCounter(0, pp, 2);
        bool applied = turns.PlayCard(0, state.CreateEntity(effectId, ZoneRef.Hand, 0), vm)
            && state.EffectiveCost(enemy) == 2 && state.EffectiveCost(own) == 1;
        turns.EndTurn(0, vm);
        turns.StartTurn(1, vm);
        var newCard = state.Players[1].Hand.Single(card => card != enemy);
        state.WriteCounter(1, pp, 1);
        bool ownTurnOnly = state.EffectiveCost(enemy) == 2 && state.EffectiveCost(newCard) == 1
            && !turns.PlayCard(1, enemy, vm);
        turns.EndTurn(1, vm);
        bool stillActive = state.EffectiveCost(enemy) == 2;
        turns.StartTurn(0, vm);
        bool expired = state.EffectiveCost(enemy) == 1;
        check("OOS 敌方手牌费用只作用于现有手牌，到施术者下回合开始到期",
            parsed && inactive && applied && ownTurnOnly && stillActive && expired,
            $"parsed={parsed} inactive={inactive} applied={applied} opponent={ownTurnOnly} still={stillActive} expired={expired}");
    }

    private static void InvokeLastWordsOnBoard(Action<string, bool, string> check)
    {
        const int effectId = 991925, targetId = 991926, watcherId = 991927;
        var state = CoreState(12303, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var effect = parser.ParseCard("""
            card 991925 "Invocation fixture" (Spell, cost=1):
                on_play:
                    select any:board<Follower> Choose(1)
                    if exists(self:board<Follower> All where same as $selected):
                        trigger_last_words $selected
                    else:
                        silence $selected
            """);
        bool parsed = parser.Errors.Count == 0;
        string text = AstCanonicalPrinter.PrintCard(effect);
        var reparsed = parser.ParseCard(text);
        var projection = new DiyBlockDecompiler(state.Schema).Decompile(reparsed);
        var blocks = new DiyBlockCompiler(state.Schema).Compile(projection);
        bool canonical = parser.Errors.Count == 0 && AstCanonicalPrinter.PrintCard(reparsed) == text
            && text.Contains("trigger_last_words $selected", StringComparison.Ordinal);
        bool diy = blocks.Ok && AstCanonicalPrinter.PrintCard(blocks.Def) == text;
        bool rendered = new ChineseCardPrinter().PrintCard(effect).Contains("与选中的目标为同一张");
        var legacy = parser.ParseAbilities("on_play: invoke_ability OnDestroy on $selected");
        bool compatible = parser.Errors.Count == 0 && legacy.Single().Body.Single()
            is InvokeAbilityNode { Event: CoreEvent.OnDestroy, Target.Slot: TargetSpec.SlotSelected };
        state.RegisterCard(effect);
        state.RegisterCard(parser.ParseCard("""
            card 991926 "Last words fixture" (Follower, atk=1, life=3):
                on_destroy on($self) [necromancy(2)] if prop:Life >= 2:
                    buff $self +3/+0
                last_words if not has state Damaged:
                    deal 1 damage to opponent:leader
            """));
        parsed &= parser.Errors.Count == 0;
        state.RegisterCard(parser.ParseCard("""
            card 991927 "Watcher fixture" (Follower, atk=1, life=3):
                on_destroy on(any:board<Follower> All):
                    deal 6 damage to opponent:leader
            """));
        var ally = state.CreateEntity(targetId, ZoneRef.Board, 0);
        var enemy = state.CreateEntity(targetId, ZoneRef.Board, 1);
        var watcher = state.CreateEntity(watcherId, ZoneRef.Board, 0);
        var granted = parser.ParseAbilities("last_words: buff $self +1/+0").Single();
        state.GrantAbility(ally, granted);
        var leader0 = state.Players[0].Leader;
        var leader1 = state.Players[1].Leader;
        var repeatKey = state.Schema.Keyword("double_last_words_once");
        leader0.Keywords.Add(repeatKey);
        var shadow = state.Schema.Counter("shadow");
        bool PlayOn(RuntimeEntity chosen)
        {
            state.WriteCounter(0, state.Schema.Counter("pp"), 1);
            bool played = turns.PlayCard(0, state.CreateEntity(effectId, ZoneRef.Hand, 0), vm);
            if (vm.Pending is not { } pick || !pick.Candidates.Contains(chosen.EntityId)) return false;
            vm.SubmitChoice(pick.ChoiceId, new[] { chosen.EntityId });
            return played && vm.StepUntilBlocked() == VmStatus.Completed;
        }

        state.WriteCounter(0, shadow, 0);
        ally.Life = 2;
        bool cannotPay = PlayOn(ally) && ally.Attack == 2 && state.ReadCounter(0, shadow) == 1
            && leader1.Life == 21 && !ally.IsSilenced;
        state.WriteCounter(0, shadow, 3);
        ally.Life = 3;
        bool invoked = PlayOn(ally) && ally.Attack == 6 && state.ReadCounter(0, shadow) == 2
            && ally.Zone == ZoneRef.Board && leader1.Life == 20 && leader0.Keywords.Contains(repeatKey)
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnNecromancy) == 1
            && !state.EventLog.Any(e => e.Kind == CoreEvent.OnDestroy);
        enemy.Attack = 4;
        enemy.Life = 2;
        bool silenced = PlayOn(enemy) && enemy.IsSilenced && enemy.Attack == 4 && enemy.Life == 2 && leader0.Life == 21;
        bool noLastWords = PlayOn(watcher) && !watcher.IsSilenced && leader1.Life == 20
            && !state.EventLog.Any(e => e.Kind == CoreEvent.OnDestroy);
        check("OOS 主动发动谢幕曲走条件和代价、保留持有者、不广播破坏",
            parsed && canonical && diy && rendered && compatible && cannotPay && invoked && silenced && noLastWords,
            $"parsed={parsed} canonical={canonical} diy={diy} rendered={rendered} legacy={compatible} cannotPay={cannotPay} invoked={invoked} silenced={silenced} noLastWords={noLastWords}");
    }

    private static void OpponentResourceCounter(Action<string, bool, string> check)
    {
        var state = CoreState(12304, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var ability = parser.ParseAbilities("on_play: counter ep on opponent:leader by -2").Single();
        var ep = state.Schema.Counter("ep");
        state.Players[0].EpUnlocked = state.Players[1].EpUnlocked = true;
        state.WriteCounter(0, ep, 2);
        state.WriteCounter(1, ep, 1);
        var scope = new VmScope { Controller = 0, Source = EntityRef.From(state.Players[0].Leader) };
        vm.PushBody(ability.Body, scope);
        vm.StepUntilBlocked();
        vm.PushBody(ability.Body, scope);
        vm.StepUntilBlocked();
        var changes = state.EventLog.Where(e => e.Kind == CoreEvent.OnCounterChange && e.CounterName == "ep").ToArray();
        check("OOS 显式敌方主战者目标扣除其玩家进化点", state.ReadCounter(0, ep) == 2 && state.ReadCounter(1, ep) == 0
            && changes.Length == 1 && changes[0].PlayerId == 1 && changes[0].Amount == -1,
            $"self={state.ReadCounter(0, ep)} enemy={state.ReadCounter(1, ep)} events={changes.Length}");
    }
}
