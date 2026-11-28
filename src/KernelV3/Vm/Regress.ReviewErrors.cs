using System;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void ReviewErrorsMechanics(Action<string, bool, string> check)
    {
        AttackCompletionAndBanishOrigin(check);
        KeywordAcquisitionEvent(check);
        NextOwnTurnGrantWindow(check);
        SplitAcrossTargetEvaluations(check);
        EntryOrderAndCrystallizeFilter(check);
        ActivatingNonTargetedFanfare(check);
        HistoricalCopiesOrderedByBaseCost(check);
        EarthRiteReportsActualConsumption(check);
    }

    private static void AttackCompletionAndBanishOrigin(Action<string, bool, string> check)
    {
        var state = CoreState(7001, out _, out var vm);
        const string script = """
            on_after_attack:
                banish $self
            on_banish:
                if event_secondary_amount == 1:
                    deal 2 damage to opponent:leader
            """;
        var fixture = ReviewFixture(state, 45001, CardKind.Follower, script);
        state.RegisterCard(new CardDef { CardId = 45002, Kind = CardKind.Follower, BaseLife = 3,
            InnateKeywords = new[] { state.Schema.Keyword("barrier") } });
        state.TurnNumber = 2;
        var attack = state.CreateEntity(fixture.CardId, ZoneRef.Board, 0);
        attack.EnteredTurn = 1;
        var blocked = state.CreateEntity(45002, ZoneRef.Board, 1);
        var combat = new CombatResolver(state, state.Schema);
        int life = state.Players[1].Leader.Life;
        combat.ExecuteCombat(attack, blocked, vm);
        vm.StepUntilBlocked();
        bool completed = attack.Zone == ZoneRef.Banished && blocked.Life == 3 && state.Players[1].Leader.Life == life - 2;

        var fromHand = state.CreateEntity(fixture.CardId, ZoneRef.Hand, 0);
        state.BanishEntity(fromHand);
        vm.StepUntilBlocked();
        var killed = state.CreateEntity(fixture.CardId, ZoneRef.Board, 0);
        killed.EnteredTurn = 1;
        blocked.Attack = 5;
        combat.ExecuteCombat(killed, blocked, vm);
        vm.StepUntilBlocked();
        check("攻击结束和战场放逐可独立触发，零伤照样结算，战死或手牌放逐不误发",
            completed && killed.Zone == ZoneRef.Cemetery && state.Players[1].Leader.Life == life - 2 && ReviewRoundTrip(state, fixture),
            $"survivor={attack.Zone} casualty={killed.Zone} life={state.Players[1].Leader.Life}");
    }

    private static void KeywordAcquisitionEvent(Action<string, bool, string> check)
    {
        var state = CoreState(7002, out _, out var vm);
        var fixture = ReviewFixture(state, 45011, CardKind.Follower, """
            on_keyword_modified turn=Self max=1 if keyword_gained("rush") or keyword_gained("ward"):
                buff $self +2/+2
            """);
        var target = state.CreateEntity(fixture.CardId, ZoneRef.Board, 0);
        Execute("grant_keyword drain to $self");
        Execute("grant_keyword rush to $self");
        Execute("grant_keyword ward to $self");
        bool once = target.Attack == 3 && target.Life == 5;
        vm.ResetTriggerCounts();
        Execute("grant_keyword ward to $self");
        bool redundant = target.Attack == 3;
        target.Keywords.Remove(state.Schema.Keyword("ward"));
        state.ActivePlayer = vm.CurrentTurnOwner = 1;
        Execute("grant_keyword ward to $self");
        bool otherTurn = target.Attack == 3;
        state.ActivePlayer = vm.CurrentTurnOwner = 0;
        target.Keywords.Remove(state.Schema.Keyword("ward"));
        Execute("grant_keyword ward to $self");
        check("关键词事件检查本次获得、关键词种类、回合归属与每回合上限",
            once && redundant && otherTurn && target.Attack == 5 && ReviewRoundTrip(state, fixture), $"atk={target.Attack}");

        void Execute(string action)
        {
            var parser = new AstCanonicalParser(state.Schema);
            var ab = parser.ParseAbilities("on_play: " + action).Single();
            vm.PushAbility(ab, new VmScope { Controller = 0, Source = EntityRef.From(target) });
            vm.StepUntilBlocked();
        }
    }

    private static void NextOwnTurnGrantWindow(Action<string, bool, string> check)
    {
        var state = CoreState(7003, out var turns, out var vm);
        var fixture = ReviewFixture(state, 45021, CardKind.Spell, """
            on_play:
                grant_ability to self:leader [dur=NextOwnTurnOnly] unique="next-window":
                    turn_end turn=Self:
                        deal 2 damage to opponent:leader
            """);
        for (int side = 0; side < 2; side++)
            for (int i = 0; i < 4; i++) state.CreateEntity(fixture.CardId, ZoneRef.Deck, side);
        int life = state.Players[1].Leader.Life;
        turns.StartTurn(0, vm);
        vm.PushAbility(fixture.Abilities.Single(), new VmScope { Controller = 0 });
        vm.PushAbility(fixture.Abilities.Single(), new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        turns.EndTurn(0, vm);
        bool dormant = state.Players[1].Leader.Life == life && state.GrantedAbilities.Count == 0;
        turns.StartTurn(1, vm);
        turns.EndTurn(1, vm);
        bool skipsEnemy = state.Players[1].Leader.Life == life;
        turns.StartTurn(0, vm);
        bool available = state.GrantedAbilities.Count == 1;
        turns.EndTurn(0, vm);
        bool expired = state.GrantedAbilities.Count == 0;
        turns.StartTurn(0, vm);
        turns.EndTurn(0, vm);
        check("下个己方回合能力在授予当回合及敌方回合沉睡，同键去重，目标回合结束后失效",
            dormant && skipsEnemy && available && expired && state.Players[1].Leader.Life == life - 2 && ReviewRoundTrip(state, fixture),
            $"grants={state.GrantedAbilities.Count} life={state.Players[1].Leader.Life}");
    }

    private static void SplitAcrossTargetEvaluations(Action<string, bool, string> check)
    {
        var state = CoreState(7004, out _, out var vm);
        var fixture = ReviewFixture(state, 45031, CardKind.Spell, """
            on_play:
                counter partition_total = 4
                counter partition_a = split:partition_total(2)#0
                if count(self:board<Follower> All where prop:Attack == split:partition_total(2)#0) == 1:
                    counter partition_b = split:partition_total(2)#1
            """);
        for (int i = 0; i <= 4; i++)
        {
            int id = 45032 + i;
            state.RegisterCard(CoreCard(id, $"Split candidate {i}", CardKind.Follower, i, 3));
            state.CreateEntity(id, ZoneRef.Board, 0);
        }
        var first = state.Schema.Counter("partition_a");
        var second = state.Schema.Counter("partition_b");
        var seen = new System.Collections.Generic.HashSet<int>();
        bool conserved = true;
        for (int count = 0; count < 32; count++)
        {
            state.WriteCounter(0, second, 20);
            vm.PushAbility(fixture.Abilities.Single(), new VmScope { Controller = 0 });
            vm.StepUntilBlocked();
            int a = state.ReadCounter(0, first), b = state.ReadCounter(0, second);
            seen.Add(a);
            conserved &= a + b == 4 && a >= 0 && b >= 0;
        }
        check("拆分的分项在候选过滤和子分支里共享，同一总值分布允许零且每次能力可重抽",
            conserved && seen.Count > 1 && seen.Contains(0) && ReviewRoundTrip(state, fixture), $"values={string.Join(',', seen)}");
    }

    private static void EntryOrderAndCrystallizeFilter(Action<string, bool, string> check)
    {
        var state = CoreState(7005, out _, out var vm);
        var fixture = ReviewFixture(state, 45041, CardKind.Follower, """
            on_play:
                if count(self:board<Follower> All where has ward and prop:EntryOrder > prop:EntryOrder($self)) > 0:
                    buff $self +2/+0
                tutor self:deck<Card> Random(1) where has crystallize -> $tutored
            """);
        state.RegisterCard(new CardDef { CardId = 45042, Kind = CardKind.Follower, BaseLife = 2,
            InnateKeywords = new[] { state.Schema.Keyword("ward") } });
        state.RegisterCard(new CardDef { CardId = 45043, Kind = CardKind.Follower, BaseLife = 2,
            CrystallizeDef = new CardDef { CardId = 45044, Kind = CardKind.Amulet, BaseCost = 1 } });
        state.CreateEntity(45042, ZoneRef.Board, 0);
        var source = state.CreateEntity(fixture.CardId, ZoneRef.Board, 0);
        var plain = state.CreateEntity(45042, ZoneRef.Deck, 0);
        var crystal = state.CreateEntity(45043, ZoneRef.Deck, 0);
        Run();
        bool earlier = source.Attack == 1 && plain.Zone == ZoneRef.Deck && crystal.Zone == ZoneRef.Hand;
        state.CreateEntity(45042, ZoneRef.Board, 0);
        Run();
        check("进场顺序比较排除较早的守护，检索只取有结晶的候选",
            earlier && source.Attack == 3 && plain.Zone == ZoneRef.Deck && ReviewRoundTrip(state, fixture),
            $"atk={source.Attack} regular={plain.Zone} crystal={crystal.Zone}");

        void Run()
        {
            vm.PushAbility(fixture.Abilities.Single(), new VmScope { Controller = 0, Source = EntityRef.From(source) });
            vm.StepUntilBlocked();
        }
    }

    private static void ActivatingNonTargetedFanfare(Action<string, bool, string> check)
    {
        var state = CoreState(7006, out _, out var vm);
        ReviewFixture(state, 45051, CardKind.Amulet, """
            fanfare:
                deal 2 damage to opponent:leader
            fanfare:
                if true:
                    set_cost self:hand<Card> Choose(1) to 0
            fanfare [necromancy(1)]:
                deal 1 damage to opponent:leader
            """);
        var caster = ReviewFixture(state, 45052, CardKind.Follower, """
            fanfare:
                move self:deck<Amulet> First(1) to Board -> $placed
                invoke_ability on_play on $placed
            """);
        var card = state.CreateEntity(45051, ZoneRef.Deck, 0);
        var source = state.CreateEntity(caster.CardId, ZoneRef.Board, 0);
        state.CreateEntity(caster.CardId, ZoneRef.Hand, 0);
        state.CreateEntity(caster.CardId, ZoneRef.Hand, 0);
        int life = state.Players[1].Leader.Life;
        Run();
        bool plain = card.Zone == ZoneRef.Board && state.Players[1].Leader.Life == life - 2 && vm.Pending == null;
        state.CreateEntity(45051, ZoneRef.Deck, 0);
        var shadow = state.Schema.Counter("shadow");
        state.WriteCounter(0, shadow, 1);
        Run();
        check("牌库原卡的无指定入场曲可主动发动，需手选的能力被排除，非手选代价照常支付",
            plain && state.Players[1].Leader.Life == life - 5 && vm.Pending == null && state.ReadCounter(0, shadow) == 0,
            $"zone={card.Zone} life={state.Players[1].Leader.Life} pending={vm.Pending?.Kind}");

        void Run()
        {
            vm.PushAbility(caster.Abilities.Single(), new VmScope { Controller = 0, Source = EntityRef.From(source) });
            vm.StepUntilBlocked();
        }
    }

    private static void HistoricalCopiesOrderedByBaseCost(Action<string, bool, string> check)
    {
        var state = CoreState(7007, out _, out var vm);
        var fixture = ReviewFixture(state, 45061, CardKind.Spell, """
            on_play:
                spawn_copy 1 of self:cemetery<Follower> history=DestroyedThisMatch sort=BaseCost-desc RandomDistinctCost(3) to Board
            """);
        Destroy(45062, 7, 1);
        Destroy(45063, 7, 3);
        Destroy(45064, 4, 8);
        Destroy(45065, 1, 4);
        vm.PushAbility(fixture.Abilities.Single(), new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        var costs = state.Players[0].Board.Select(card => card.Def.BaseCost).ToArray();
        check("从破坏历史复制时仅取每档一张，按所选的原始费用从高到低结算",
            costs.SequenceEqual(new[] { 7, 4, 1 }) && ReviewRoundTrip(state, fixture), $"costs={string.Join(',', costs)}");

        void Destroy(int id, int printed, int current)
        {
            state.RegisterCard(new CardDef { CardId = id, Kind = CardKind.Follower, BaseCost = printed, BaseLife = 2 });
            var victim = state.CreateEntity(id, ZoneRef.Board, 0);
            victim.Cost = current;
            state.DestroyEntity(victim);
            vm.StepUntilBlocked();
        }
    }

    private static void EarthRiteReportsActualConsumption(Action<string, bool, string> check)
    {
        var state = CoreState(7008, out _, out var vm);
        CoreRegisterSigil(state);
        var watcher = ReviewFixture(state, 45071, CardKind.Amulet, """
            on_earth_rite:
                counter total_rite_test by event_amount
            """);
        var change = ReviewFixture(state, 45072, CardKind.Spell, "on_play: counter earth_sigil by -5");
        state.CreateEntity(watcher.CardId, ZoneRef.Board, 0);
        state.WriteCounter(0, state.Schema.Counter("earth_sigil"), 2);
        var tracked = state.Schema.Counter("total_rite_test");
        bool before = state.ReadCounter(0, tracked) == 0;
        for (int i = 0; i < 2; i++)
        {
            vm.PushAbility(change.Abilities.Single(), new VmScope { Controller = 0 });
            vm.StepUntilBlocked();
        }
        check("土之秘术累计仅记录实际移除的蓄积，无蓄积时再次尝试不触发",
            before && state.ReadCounter(0, tracked) == 2 && state.ReadCounter(0, state.Schema.Counter("earth_sigil")) == 0,
            $"tracked={state.ReadCounter(0, tracked)}");
    }

    private static CardDef ReviewFixture(BattleState state, int id, CardKind kind, string script)
    {
        var parser = new AstCanonicalParser(state.Schema);
        var abilities = parser.ParseAbilities(script);
        if (parser.Errors.Count != 0) throw new InvalidOperationException(string.Join(" / ", parser.Errors));
        var fixture = CoreCard(id, $"Review fixture {id}", kind, 1, 3, abilities);
        state.RegisterCard(fixture);
        return fixture;
    }

    private static bool ReviewRoundTrip(BattleState state, CardDef def)
    {
        string printed = AstCanonicalPrinter.PrintCard(def);
        var parser = new AstCanonicalParser(state.Schema);
        var parsed = parser.ParseCard(printed);
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(def));
        return parser.Errors.Count == 0 && parsed != null && AstCanonicalPrinter.PrintCard(parsed) == printed
            && rebuilt.Ok && AstCanonicalPrinter.PrintCard(rebuilt.Def) == printed;
    }
}
