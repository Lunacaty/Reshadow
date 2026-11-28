using System;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Diy;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void FanfareFilterAndTurnLimitedBuff(Action<string, bool, string> check)
    {
        var state = CoreState(2240, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var tutor = parser.ParseCard("""
            card 860 "Fanfare filter fixture" (Follower, cost=1, atk=1, life=1):
                fanfare:
                    tutor self:deck<Follower> Random(1) where not has fanfare
            """);
        string canonical = AstCanonicalPrinter.PrintCard(tutor);
        var rebuilt = parser.ParseCard(canonical);
        var blocks = new DiyBlockDecompiler(state.Schema).Decompile(tutor);
        var compiled = new DiyBlockCompiler(state.Schema).Compile(blocks);
        bool roundTrip = parser.Errors.Count == 0 && AstCanonicalPrinter.PrintCard(rebuilt) == canonical
            && compiled.Ok && AstCanonicalPrinter.PrintCard(compiled.Def) == canonical
            && new ChineseCardPrinter().PrintCard(tutor).Contains("没有【入场曲】效果的随从");

        state.RegisterCard(tutor);
        state.RegisterCard(parser.ParseCard("""
            card 861 "Conditional fanfare fixture" (Follower, cost=1, atk=1, life=1):
                keywords: [no_fanfare]
                fanfare if false:
                    counter filter_fixture by 1
            """));
        state.RegisterCard(parser.ParseCard("""
            card 862 "Enhance fanfare fixture" (Follower, cost=8, atk=1, life=1):
                fanfare [enhance(9)]:
                    counter filter_fixture by 1
            """));
        state.RegisterCard(parser.ParseCard("""
            card 863 "Alternate amulet fixture" (Follower, cost=8, atk=1, life=1):
                on_play on(self:board<Follower> All):
                    counter filter_fixture by 1
                crystallize #863 (cost=1):
                    fanfare:
                        counter filter_fixture by 1
            """));
        state.RegisterCard(CoreCard(864, "Non-follower fixture", CardKind.Spell, 0, 0));
        var suppressed = state.CreateEntity(861, ZoneRef.Deck, 0);
        suppressed.IsSilenced = true;
        state.CreateEntity(862, ZoneRef.Deck, 0);
        var alternate = state.CreateEntity(863, ZoneRef.Deck, 0);
        state.CreateEntity(864, ZoneRef.Deck, 0);
        state.CreateEntity(863, ZoneRef.Deck, 1);
        var positive = parser.ParseAbilities("on_play if has fanfare($trigger): counter filter_fixture by 1").Single().Condition;
        var eval = new VmEval(state);
        bool explicitSubject = eval.EvalBool(positive, new VmScope { Trigger = EntityRef.From(suppressed) })
            && !eval.EvalBool(positive, new VmScope { Trigger = EntityRef.From(alternate) });

        var pp = state.Schema.Counter("pp");
        state.WriteCounter(0, pp, 2);
        bool found = turns.PlayCard(0, state.CreateEntity(860, ZoneRef.Hand, 0), vm)
            && state.Players[0].Hand.SequenceEqual(new[] { alternate });
        bool noMatch = turns.PlayCard(0, state.CreateEntity(860, ZoneRef.Hand, 0), vm)
            && state.Players[0].Hand.SequenceEqual(new[] { alternate })
            && state.Players[0].Deck.Count == 3 && state.Players[1].Deck.Count == 1 && turns.Winner() == -1;
        check("无入场曲检索检查本体印刷能力，封印和不可发动的入场曲仍排除",
            roundTrip && parser.Errors.Count == 0 && explicitSubject && found && noMatch,
            $"roundTrip={roundTrip} subject={explicitSubject} found={found} noMatch={noMatch} errors={string.Join(", ", parser.Errors)}");

        var receiver = parser.ParseCard("""
            card 865 "Turn-limited buff fixture" (Follower, atk=1, life=3):
                on_buff turn=Self max=1:
                    counter filter_fixture by 1
            """);
        state.RegisterCard(receiver);
        var target = state.CreateEntity(865, ZoneRef.Board, 0);
        var positiveBuff = parser.ParseAbilities("on_play: buff $self +1/+0").Single();
        var fixtureCounter = state.Schema.Counter("filter_fixture");
        state.WriteCounter(0, fixtureCounter, 0);
        void Buff()
        {
            vm.PushAbility(positiveBuff, new VmScope { Controller = 0, Source = EntityRef.From(target) });
            vm.StepUntilBlocked();
        }

        vm.CurrentTurnOwner = 1;
        Buff();
        bool opponentTurn = state.ReadCounter(0, fixtureCounter) == 0;
        turns.StartTurn(0, vm);
        Buff();
        Buff();
        bool firstOwnTurn = state.ReadCounter(0, fixtureCounter) == 1;
        turns.StartTurn(0, vm);
        Buff();
        bool nextOwnTurn = state.ReadCounter(0, fixtureCounter) == 2;
        check("攻防增益监听可只在己方回合发动，并按回合恢复次数",
            parser.Errors.Count == 0 && opponentTurn && firstOwnTurn && nextOwnTurn,
            $"opponent={opponentTurn} first={firstOwnTurn} next={nextOwnTurn}");

        SelectionAndEntryTriggerSupport(check);
    }

    private static void SelectionAndEntryTriggerSupport(Action<string, bool, string> check)
    {
        var state = CoreState(2241, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(parser.ParseCard("""
            card 866 "Entry watcher fixture" (Amulet, cost=4):
                on_enter turn=Self on(self:board<Follower> All):
                    buff $trigger +2/+0
                    banish $self
            """));
        state.RegisterCard(parser.ParseCard("""
            card 867 "Hand option fixture" (Follower, cost=1, atk=1, life=1):
                fanfare:
                    modes Choose(pick=1):
                        option 1:
                            add_to_hand 1 #868
                        option 2:
                            add_to_hand 1 #866
                    modify_cost $created by -1
            """));
        state.RegisterCard(CoreCard(868, "Entry subject fixture", CardKind.Follower, 1, 2));

        state.WriteCounter(0, state.Schema.Counter("pp"), 1);
        var source = state.CreateEntity(867, ZoneRef.Hand, 0);
        bool played = turns.PlayCard(0, source, vm);
        var prompt = vm.Pending;
        bool choice = prompt is { Kind: ChoiceKind.SelectMode } && prompt.Candidates.SequenceEqual(new[] { 0, 1 });
        if (choice) vm.SubmitChoice(prompt.ChoiceId, new[] { 1 });
        vm.StepUntilBlocked();
        var watcher = state.Players[0].Hand.SingleOrDefault();
        check("入场曲模式选择能生成并减费，也能用战场进场事件实现一次性监听",
            parser.Errors.Count == 0 && played && choice && source.Zone == ZoneRef.Board
            && source.Def.CardId == 867 && watcher?.Def?.CardId == 866 && watcher.Cost == 3 && TestEntry(watcher),
            $"played={played} choice={choice} card={watcher?.Def?.CardId} cost={watcher?.Cost}");

        bool TestEntry(RuntimeEntity amulet)
        {
            state.MoveEntity(amulet, ZoneRef.Board, 0);
            vm.CurrentTurnOwner = 1;
            var otherTurn = state.CreateEntity(868, ZoneRef.Hand, 0);
            state.MoveEntity(otherTurn, ZoneRef.Board, 0);
            vm.StepUntilBlocked();
            bool noActivation = amulet.Zone == ZoneRef.Board && otherTurn.Attack == 1;

            vm.CurrentTurnOwner = 0;
            var ownerTurn = state.CreateEntity(868, ZoneRef.Hand, 0);
            state.MoveEntity(ownerTurn, ZoneRef.Board, 0);
            vm.StepUntilBlocked();
            return noActivation && amulet.Zone == ZoneRef.Banished && ownerTurn.Attack == 3 && otherTurn.Attack == 1;
        }

        var win = parser.ParseAbilities("on_play: win_match").Single();
        vm.PushAbility(win, new VmScope { Controller = 0 });
        check("胜利动作直接结束对局", parser.Errors.Count == 0
            && vm.StepUntilBlocked() == VmStatus.GameOver && turns.Winner() == 0, "win_match");
    }
}
