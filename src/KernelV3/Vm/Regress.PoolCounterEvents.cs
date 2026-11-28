using System;
using System.Collections.Generic;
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
    private static void PlayModeEventsAndPoolCounters(Action<string, bool, string> check)
    {
        var schema = GameSchema.CreateDefault();
        schema.CounterLimits["fixture_total"] = (0, 500);
        var parser = new AstCanonicalParser(schema);
        var invalid = parser.ParseAbilities("on_not_an_event: draw 1\non_play or=NotAnEvent: draw 1");
        bool rejected = invalid.Count == 0 && parser.Errors.Count == 2 && parser.Errors.All(e => e.Contains("未知"));
        var card = parser.ParseCard("""
            card 880 "Event grammar fixture" (Follower, atk=1, life=2):
                on_accelerate if ctr:fixture_total@opp > 0:
                    counter another_local by event_amount
                on_crystallize: counter another_local by 2
                on_enhance: counter another_local by 3
                on_deck_to_hand: counter another_local by 4
            """);
        var canonical = AstCanonicalPrinter.PrintCard(card);
        var rebuilt = parser.ParseCard(canonical);
        var blocks = new DiyBlockCompiler(schema).Compile(new DiyBlockDecompiler(schema).Decompile(card));
        bool grammar = parser.Errors.Count == 0 && parser.Warnings.Count == 0
            && AstCanonicalPrinter.PrintCard(rebuilt) == canonical && blocks.Ok
            && AstCanonicalPrinter.PrintCard(blocks.Def) == canonical;
        string unknown = "on_play: counter another_local = ctr:undeclared_fixture";
        parser.ParseAbilities(unknown);
        bool warned = parser.Warnings.SingleOrDefault()?.Contains("undeclared_fixture") == true;
        parser.ParseAbilities(unknown);
        warned &= parser.Warnings.Count == 1;
        parser.ParseAbilities("on_play: counter y = ctr:x\non_play: counter x by 1");
        bool local = parser.Errors.Count == 0 && parser.Warnings.Count == 0;
        check("出牌模式、新事件和计数器归属往返，陌生触发头报错，未声明读取提示",
            rejected && grammar && warned && local, $"rejected={rejected} grammar={grammar} warned={warned} local={local}");

        CardRawEntry Entry(int id, string name, string text) => new()
        { CardId = id, NameEng = name, NameChs = name, SourceFormat = "py_ast", Text = text };
        var pack = new CardPackDef
        {
            PackId = "counter-fixture", Cards = new()
            {
                Entry(880, "Mixed forms", """
                    card 880 "Mixed forms" (Follower, cost=9, atk=1, life=2):
                        accelerate #880 (cost=2):
                            on_play:
                                select opponent:board<Follower> Choose(1)
                                counter fixture_effect by 1
                    """),
                Entry(881, "Alternate amulet", """
                    card 881 "Alternate amulet" (Follower, cost=8, atk=1, life=2):
                        crystallize #881 (cost=2):
                            fanfare: counter fixture_effect by 10
                    """),
                Entry(882, "Enhanced spell", """
                    card 882 "Enhanced spell" (Spell, cost=1):
                        on_play [enhance(3)]: counter fixture_effect by 100
                    """),
                Entry(883, "Fixture observer", """
                    card 883 "Fixture observer" (Follower, atk=1, life=2):
                        on_accelerate: counter fixture_seen = ctr:fixture_effect + ctr:fixture_total@self
                        turn_start turn=Opponent: counter fixture_opponent = ctr:fixture_total@opp
                    """),
                Entry(884, "Deck fixture", "card 884 \"Deck fixture\" (Follower, atk=1, life=2):"),
                Entry(885, "Immediate draw", """
                    card 885 "Immediate draw" (Follower, cost=1, atk=1, life=2):
                        fanfare:
                            draw 1
                            counter fixture_seen = ctr:fixture_from_deck
                    """),
                Entry(886, "Immediate destruction", """
                    card 886 "Immediate destruction" (Follower, cost=1, atk=1, life=2):
                        fanfare:
                            destroy opponent:board<Follower> First(1) where base_card_id == 884
                            counter fixture_seen = ctr:fixture_destroyed
                    """),
            },
        };
        var config = new CardPoolConfig
        {
            PoolId = "counter-fixture", EnabledPackIds = new() { pack.PackId },
            LeaderCounters = new()
            {
                new() { Name = "fixture_effect", Max = 500 },
                new() { Name = "fixture_seen", Max = 500 },
                new() { Name = "fixture_opponent", Max = 500 },
                new() { Name = "fixture_from_deck", RulesScript = "on_deck_to_hand: counter fixture_from_deck by 1" },
                new() { Name = "fixture_destroyed", RulesScript = "on_destroy on(opponent:board<Follower> All) vs(self:board<Card> All where base_card_id == 886) if event_secondary_amount == 1: counter fixture_destroyed by 1" },
                new() { Name = "fixture_hurt", RulesScript = "on_damaged on(self:leader): counter fixture_hurt by 1" },
                new() { Name = "fixture_total", Max = 500, RulesScript = """
                    on_accelerate on(self:hand<Spell> All where base_card_id == 880): counter fixture_total by 1
                    on_crystallize: counter fixture_total by 10
                    on_enhance: counter fixture_total by 100
                    """ },
            },
        };
        var built = CardPoolBuilder.Build(config, new Dictionary<string, CardPackDef> { [pack.PackId] = pack });
        if (built.Pool == null || built.Errors.Count > 0)
        {
            check("卡池自定义计数器与出牌事件实战", false, string.Join(" | ", built.Errors));
            return;
        }
        var state = built.Pool.CreateBattleState(2245);
        var match = new MatchRunner(state);
        var turns = new TurnRunner(state, state.Schema);
        var deck = Enumerable.Repeat(884, 20).ToArray();
        int Read(string name, int pid = 0) => state.ReadCounter(pid, state.Schema.Counter(name));
        void Pp(int amount) => state.WriteCounter(0, state.Schema.Counter("pp"), amount);
        bool Play(int id, int pp)
        {
            Pp(pp);
            return turns.PlayCard(0, state.CreateEntity(id, ZoneRef.Hand, 0), match.Vm);
        }

        match.Start(0, deck, deck);
        bool opening = Read("fixture_from_deck") == 0 && Read("fixture_from_deck", 1) == 0;
        match.Mulligan(0, state.Players[0].Hand.Take(1).ToArray());
        opening &= Read("fixture_from_deck") == 0;
        match.ConfirmMulligan();
        state.CreateEntity(883, ZoneRef.Board, 0);
        state.CreateEntity(883, ZoneRef.Board, 1);
        var defender = state.CreateEntity(884, ZoneRef.Board, 1);
        state.CreateEntity(884, ZoneRef.Board, 1);
        bool accelerate = Play(880, 2) && match.Vm.Pending != null && Read("fixture_total") == 0;
        if (match.Vm.Pending is { } prompt) match.Vm.SubmitChoice(prompt.ChoiceId, new[] { defender.EntityId });
        match.Vm.StepUntilBlocked();
        accelerate &= Read("fixture_total") == 1 && Read("fixture_effect") == 1 && Read("fixture_seen") == 2
            && Read("fixture_seen", 1) == 0;
        bool modes = Play(881, 2) && Play(882, 3) && Play(882, 1)
            && Read("fixture_total") == 111 && Read("fixture_effect") == 111
            && new[] { CoreEvent.OnAccelerate, CoreEvent.OnCrystallize, CoreEvent.OnEnhance }.All(kind => state.EventLog.Count(e => e.Kind == kind) == 1);
        int added = Read("fixture_from_deck");
        bool inlineDraw = Play(885, 1) && Read("fixture_seen") == added + 1 && Read("fixture_from_deck") == added + 1;
        var privateEvents = Net.FogOfWarSanitizer.BuildForViewer(state, match, 1, 0).NewEvents
            .Where(e => e.Kind == nameof(CoreEvent.OnDeckToHand) && e.PlayerId == 0).ToArray();
        inlineDraw &= privateEvents.Length > 0 && privateEvents.All(e => e.SubjectCardId == -1);
        bool inlineDestroy = Play(886, 1) && Read("fixture_seen") == 1 && Read("fixture_destroyed") == 1;
        state.EmitEvent(new VmEvent { Kind = CoreEvent.OnDamaged, Subject = EntityRef.From(state.Players[0].Board[0]), Amount = 1 });
        state.EmitEvent(new VmEvent { Kind = CoreEvent.OnDamaged, Subject = EntityRef.From(state.Players[0].Leader), Amount = 1 });
        bool leaderFilter = Read("fixture_hurt") == 1;
        turns.StartTurn(1, match.Vm);
        bool opponent = Read("fixture_opponent", 1) == 0 && Read("fixture_opponent") == 0;
        // 对方监听的是其敌方计数器。在我方回合开始时应读取到上面的 111。
        turns.StartTurn(0, match.Vm);
        opponent &= Read("fixture_opponent", 1) == 111;

        check("卡池自定义计数器与出牌事件实战", opening && accelerate && modes && inlineDraw && inlineDestroy && leaderFilter && opponent,
            $"opening={opening} accelerate={accelerate} modes={modes} draw={inlineDraw} destroy={inlineDestroy} leader={leaderFilter} opponent={opponent}");
    }
}
