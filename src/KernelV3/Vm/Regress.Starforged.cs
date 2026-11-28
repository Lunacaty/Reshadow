using System;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void StatTriggersAndRepeatedAbilities(Action<string, bool, string> check)
    {
        PositiveStatEffects(check);
        RepeatingFanfare(check);
        RepeatedFanfareChoices(check);
        RepeatingLastWords(check);
        OrderedPoolDamage(check);
        SelectedBoardMerge(check);
        BoardLifetimeAndTargetFilters(check);
        ZoneMoveAndPrintedCopy(check);
    }

    private static void PositiveStatEffects(Action<string, bool, string> check)
    {
        var state = CoreState(2200, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var receiver = parser.ParseCard("""
            card 812 "Stat event fixture" (Follower, atk=2, life=4):
                on_buff:
                    counter sample by 1
            """);
        var fixture = parser.ParseAbilities("""
            on_play:
                buff $self by +0/+2
                buff $self by +2/+2
                buff $self by +1/-1
                buff $self by +0/+0
                buff $self by -1/-1
                set_stats $self to 5/8
                multiply_stats $self by 2/2
                swap_stats $self
                deal 1 damage to $self
                restore 1 life to $self
                evolve $self
            """).Single();
        state.RegisterCard(receiver);
        var target = state.CreateEntity(812, ZoneRef.Board, 0);
        vm.PushAbility(fixture, new VmScope { Controller = 0, Source = EntityRef.From(target) });
        vm.StepUntilBlocked();
        var events = state.EventLog.Where(e => e.Kind == CoreEvent.OnBuff).ToArray();
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(receiver));
        check("只有能力给予正攻防增量才触发，两个分量同加只触发一次", parser.Errors.Count == 0
            && events.Select(e => (e.Amount, e.SecondaryAmount)).SequenceEqual(new[] { (0, 2), (2, 2), (1, -1) })
            && state.ReadCounter(0, state.Schema.Counter("sample")) == 3 && events[0].Subject?.Snapshot?.Life == 6
            && rebuilt.Ok && AstCanonicalPrinter.PrintCard(rebuilt.Def) == AstCanonicalPrinter.PrintCard(receiver)
            && new ChineseCardPrinter().PrintCard(receiver).Contains("因能力获得攻防增益"),
            $"events={events.Length} triggers={state.ReadCounter(0, state.Schema.Counter("sample"))}");
    }

    private static void RepeatingFanfare(Action<string, bool, string> check)
    {
        var state = CoreState(2201, out var turns, out var vm, new MatchRules { MaxBoardSize = 12 });
        var parser = new AstCanonicalParser(state.Schema);
        void Register(int id, CardKind kind, string text)
            => state.RegisterCard(CoreCard(id, "Replay fixture " + id, kind, 1, 3, parser.ParseAbilities(text)));
        Register(813, CardKind.Follower, """
            fanfare:
                grant_keyword double_fanfare_once to self:leader [dur=ThisMatch]
                grant_keyword double_fanfare_once to self:leader [dur=ThisMatch]
            """);
        Register(814, CardKind.Amulet, "fanfare: counter sample by 1");
        Register(815, CardKind.Follower, "on_play: counter other_play by 1");
        Register(816, CardKind.Follower, """
            fanfare: deal 1 damage to opponent:leader
            fanfare: deal 2 damage to opponent:leader
            """);
        Register(817, CardKind.Follower, "fanfare [enhance(3)]: deal 1 damage to opponent:leader");
        var keyword = state.Schema.Keyword("double_fanfare_once");
        var leader = state.Players[0].Leader;
        var enemy = state.Players[1].Leader;
        int initialLife = enemy.Life;
        RuntimeEntity Play(int id, int pp = 1)
        {
            state.WriteCounter(0, state.Schema.Counter("pp"), pp);
            var card = state.CreateEntity(id, ZoneRef.Hand, 0);
            return turns.PlayCard(0, card, vm) ? card : null;
        }
        bool ignoresNonqualifying = Play(813) != null && Play(814) != null && Play(815) != null
            && leader.Keywords.Contains(keyword) && vm.Pending == null;
        state.SpawnCard(816, ZoneRef.Board, 0);
        vm.StepUntilBlocked();
        bool ignoresSummon = leader.Keywords.Contains(keyword) && enemy.Life == initialLife;
        var first = Play(816);
        bool replayed = first != null && enemy.Life == initialLife - 6 && !leader.Keywords.Contains(keyword)
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnAbilityActivated && e.Subject?.EntityId == first.EntityId) == 4;
        bool singleCharge = Play(816) != null && enemy.Life == initialLife - 9;
        bool enhancedOnce = Play(813) != null && Play(817, 3) is { PlayedWithEnhance: true }
            && enemy.Life == initialLife - 10 && !leader.Keywords.Contains(keyword);
        check("入场曲重发保留非合格用牌，合格多个效果各重发一次，爆能只结算一次",
            parser.Errors.Count == 0 && ignoresNonqualifying && ignoresSummon && replayed && singleCharge && enhancedOnce,
            $"retained={ignoresNonqualifying}/{ignoresSummon} repeated={replayed} once={singleCharge} enhance={enhancedOnce}");
    }

    private static void RepeatedFanfareChoices(Action<string, bool, string> check)
    {
        var state = new BattleState(seed: 2207);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(CoreCard(831, "Repeated target fixture", CardKind.Follower, 1, 3,
            parser.ParseAbilities("fanfare: deal 5 damage to opponent:board<Follower> Choose(1)")));
        state.RegisterCard(CoreCard(832, "Target fixture", CardKind.Follower, 1, 3));
        state.RegisterCard(CoreCard(833, "Repeated mode fixture", CardKind.Follower, 1, 3,
            parser.ParseAbilities("""
                fanfare:
                    modes Choose(pick=1):
                        option 1:
                            counter chosen_mode by 1
                        option 2:
                            counter chosen_mode by 10
                """)));
        state.RegisterCard(CoreCard(834, "Other form fixture", CardKind.Follower, 1, 3));
        state.RegisterCard(new CardDef
        {
            CardId = 835, Name = "Play variant fixture", Kind = CardKind.Follower,
            BaseAttack = 1, BaseLife = 3, BaseCost = 1,
            PlayVariants = new[] { new PlayVariant(833), new PlayVariant(834) },
        });
        var runner = new MatchRunner(state);
        var deck = Enumerable.Repeat(832, 12).ToArray();
        runner.Start(0, deck, deck);
        runner.ConfirmMulligan();
        var pp = state.Schema.Counter("pp");
        var repeat = state.Schema.Keyword("double_fanfare_once");
        void Arm()
        {
            state.WriteCounter(0, pp, 1);
            state.Players[0].Leader.Keywords.Add(repeat);
        }

        var firstEnemy = state.CreateEntity(832, ZoneRef.Board, 1);
        var secondEnemy = state.CreateEntity(832, ZoneRef.Board, 1);
        var targetingCard = state.CreateEntity(831, ZoneRef.Hand, 0);
        Arm();
        bool openedTarget = runner.PlayCard(targetingCard)
            && runner.PendingChoice is { Kind: ChoiceKind.SelectTarget, CanCancel: true } firstTarget
            && firstTarget.Candidates.ToHashSet().SetEquals(new[] { firstEnemy.EntityId, secondEnemy.EntityId });
        bool repeatedTarget = openedTarget
            && runner.SubmitChoice(runner.PendingChoice.ChoiceId, new[] { firstEnemy.EntityId })
            && firstEnemy.Zone == ZoneRef.Cemetery && secondEnemy.Zone == ZoneRef.Board
            && runner.PendingChoice is { Kind: ChoiceKind.SelectTarget, CanCancel: false } secondTarget
            && secondTarget.Candidates.SequenceEqual(new[] { secondEnemy.EntityId })
            && runner.SubmitChoice(secondTarget.ChoiceId, new[] { secondEnemy.EntityId })
            && runner.PendingChoice == null && secondEnemy.Zone == ZoneRef.Cemetery
            && state.ReadCounter(0, pp) == 0 && !state.Players[0].Leader.Keywords.Contains(repeat);

        var variantCard = state.CreateEntity(835, ZoneRef.Hand, 0);
        Arm();
        var modeCounter = state.Schema.Counter("chosen_mode");
        bool repeatedMode = runner.PlayCard(variantCard)
            && runner.PendingChoice is { Kind: ChoiceKind.PlayVariant } variant
            && runner.SubmitChoice(variant.ChoiceId, new[] { 833 })
            && runner.PendingChoice is { Kind: ChoiceKind.SelectMode, CanCancel: true } firstMode
            && runner.SubmitChoice(firstMode.ChoiceId, new[] { 0 })
            && state.ReadCounter(0, modeCounter) == 1
            && runner.PendingChoice is { Kind: ChoiceKind.SelectMode, CanCancel: false } secondMode
            && runner.SubmitChoice(secondMode.ChoiceId, new[] { 1 })
            && runner.PendingChoice == null && state.ReadCounter(0, modeCounter) == 11
            && state.ReadCounter(0, pp) == 0 && variantCard.Def.CardId == 833;
        check("重发入场曲再次提示目标与模式，按第一次结算后的局面刷新候选",
            parser.Errors.Count == 0 && repeatedTarget && repeatedMode,
            $"target={openedTarget}/{repeatedTarget} mode={repeatedMode} value={state.ReadCounter(0, modeCounter)}");
    }

    private static void RepeatingLastWords(Action<string, bool, string> check)
    {
        var state = CoreState(2202, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var setup = parser.ParseAbilities("""
            on_play:
                grant_keyword double_last_words_once to self:leader
                grant_keyword double_last_words_once to self:leader
            """).Single();
        var wishes = parser.ParseAbilities("""
            last_words if ctr:blocked > 0: counter amount by 99
            last_words: counter amount by 1
            last_words: counter amount by 3
            """);
        var ordinary = parser.ParseAbilities("last_words: counter amount by 1");
        state.RegisterCard(CoreCard(818, "Destroy replay fixture", CardKind.Follower, 1, 2, wishes));
        state.RegisterCard(CoreCard(819, "Other destroy fixture", CardKind.Amulet, 0, 0, ordinary));
        vm.PushAbility(setup, new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        var keyword = state.Schema.Keyword("double_last_words_once");
        var counter = state.Schema.Counter("amount");
        var leader = state.Players[0].Leader;
        state.DestroyEntity(state.CreateEntity(819, ZoneRef.Board, 0));
        state.DestroyEntity(state.CreateEntity(818, ZoneRef.Board, 1));
        state.BanishEntity(state.CreateEntity(818, ZoneRef.Board, 0));
        vm.StepUntilBlocked();
        bool retained = leader.Keywords.Contains(keyword) && state.ReadCounter(0, counter) == 1;
        var first = state.CreateEntity(818, ZoneRef.Board, 0);
        var second = state.CreateEntity(818, ZoneRef.Board, 0);
        state.DestroyEntity(first);
        state.DestroyEntity(second);
        vm.StepUntilBlocked();
        check("谢幕曲重发仅消耗一次，跳过不满足条件的能力，破坏事件不会重播",
            parser.Errors.Count == 0 && retained && !leader.Keywords.Contains(keyword) && state.ReadCounter(0, counter) == 10
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnDestroy && e.Subject?.EntityId == first.EntityId) == 1
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnAbilityActivated && e.Subject?.EntityId == first.EntityId) == 3,
            $"retained={retained} counter={state.ReadCounter(0, counter)}");
    }

    private static void OrderedPoolDamage(Action<string, bool, string> check)
    {
        var state = CoreState(2203, out _, out var vm, new MatchRules { MaxBoardSize = 12 });
        var parser = new AstCanonicalParser(state.Schema);
        var ability = parser.ParseAbilities("on_play: deal ctr:test_budget damage to opponent:board<Follower> +leader All split").Single();
        state.RegisterCard(CoreCard(820, "Split target fixture", CardKind.Follower, 1, 1));
        state.RegisterCard(CoreCard(821, "Excluded amulet fixture", CardKind.Amulet, 0, 0));
        var amulet = state.CreateEntity(821, ZoneRef.Board, 1);
        int initialLife = state.Players[1].Leader.Life;
        var targets = Enumerable.Range(0, 9).Select(_ => state.CreateEntity(820, ZoneRef.Board, 1)).ToArray();
        targets[0].Keywords.Add(state.Schema.Keyword("barrier"));
        state.WriteCounter(0, state.Schema.Counter("test_budget"), 12);
        vm.PushAbility(ability, new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        var leader = state.Players[1].Leader;
        var hits = state.EventLog.Where(e => e.Kind == CoreEvent.OnDamaged).ToArray();
        bool ordered = hits.Select(e => e.Subject?.EntityId ?? 0)
            .SequenceEqual(targets.Skip(1).Select(t => t.EntityId).Append(leader.EntityId));
        check("顺序分伤超过八个随从时仍按进场顺序，屏障消耗已分配的额度，主战者承接余量",
            parser.Errors.Count == 0 && ordered && amulet.Zone == ZoneRef.Board && targets[0].Zone == ZoneRef.Board
            && targets.Skip(1).All(t => t.Zone == ZoneRef.Cemetery) && leader.Life == initialLife - 3,
            $"order={ordered} hits={hits.Length} leader={leader.Life}");
    }

    private static void SelectedBoardMerge(Action<string, bool, string> check)
    {
        var state = CoreState(2204, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var source = parser.ParseCard("""
            card 822 "Pair selection fixture" (Follower, atk=1, life=4):
                turn_start turn=Self:
                    merge_board materials self:board<Follower> First(2) where prop:BaseCardId = 823 into #824 consume=Remove
            """);
        state.RegisterCard(source);
        state.RegisterCard(CoreCard(823, "Merge material fixture", CardKind.Follower, 1, 2,
            parser.ParseAbilities("last_words: deal 1 damage to opponent:leader")));
        state.RegisterCard(CoreCard(824, "Merge result fixture", CardKind.Follower, 3, 4));
        var carrier = state.CreateEntity(822, ZoneRef.Board, 0);
        int initialLife = state.Players[1].Leader.Life;
        var first = state.CreateEntity(823, ZoneRef.Board, 0);
        void Merge()
        {
            vm.PushAbility(source.Abilities.Single(), new VmScope { Controller = 0, Source = EntityRef.From(carrier) });
            vm.StepUntilBlocked();
        }
        Merge();
        bool needsTwo = first.Zone == ZoneRef.Board;
        var second = state.CreateEntity(823, ZoneRef.Board, 0);
        var third = state.CreateEntity(823, ZoneRef.Board, 0);
        Merge();
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(source));
        check("指定两件战场素材时保留施术者，材料不足不动，合成不触发破坏或谢幕曲",
            parser.Errors.Count == 0 && needsTwo && first.Zone == ZoneRef.None && second.Zone == ZoneRef.None
            && carrier.Zone == ZoneRef.Board && third.Zone == ZoneRef.Board
            && state.Players[0].Board.Count(e => e.Def.CardId == 824) == 1 && state.Players[1].Leader.Life == initialLife
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnBoardMerge) == 1
            && state.EventLog.All(e => e.Kind != CoreEvent.OnDestroy)
            && rebuilt.Ok && AstCanonicalPrinter.PrintCard(rebuilt.Def) == AstCanonicalPrinter.PrintCard(source),
            $"needsTwo={needsTwo} board={state.Players[0].Board.Count}");
    }

    private static void BoardLifetimeAndTargetFilters(Action<string, bool, string> check)
    {
        var state = CoreState(2205, out _, out var vm, new MatchRules { OverflowThreshold = 6 });
        var parser = new AstCanonicalParser(state.Schema);
        var aura = parser.ParseCard("""
            card 825 "Live aura fixture" (Follower, atk=1, life=4):
                aura if overflow:
                    grant_keyword intimidate to $self
                aura:
                    grant_ability to self:leader:
                        on_damaged turn=Self on(self:leader):
                            restore 2 life to self:leader
            """);
        var countdown = parser.ParseCard("""
            card 826 "Countdown fixture" (Amulet):
                countdown(3)
            """);
        state.RegisterCard(aura);
        state.RegisterCard(countdown);
        state.RegisterCard(CoreCard(827, "Plain amulet fixture", CardKind.Amulet, 0, 0));
        var source = state.CreateEntity(825, ZoneRef.Board, 0);
        var timed = state.CreateEntity(826, ZoneRef.Board, 0);
        state.CreateEntity(827, ZoneRef.Board, 0);
        var choice = parser.ParseAbilities("""
            on_play:
                select self:board Choose(1) where (has kind Follower or (has kind Amulet and has state HasCountdown))
            """).Single();
        var explicitThreshold = parser.ParseAbilities("on_play if ctr:max_pp >= 7: draw 1").Single();
        var roundTrip = CoreCard(828, "Fixed threshold fixture", CardKind.Spell, 0, 0, new[] { explicitThreshold });
        var fixedGuard = parser.ParseCard(AstCanonicalPrinter.PrintCard(roundTrip)).Abilities.Single().Condition;
        vm.PushAbility(choice, new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        bool filtered = vm.Pending?.Candidates.ToHashSet().SetEquals(new[] { source.EntityId, timed.EntityId }) == true;
        if (vm.Pending != null) vm.SubmitChoice(vm.Pending.ChoiceId, new[] { timed.EntityId });
        vm.StepUntilBlocked();
        var protect = state.Schema.Keyword("intimidate");
        bool immediate = !state.HasEffectiveKeyword(source, protect);
        state.WriteCounter(0, state.Schema.Counter("max_pp"), 6);
        immediate &= state.HasEffectiveKeyword(source, protect)
            && !new VmEval(state).EvalBool(fixedGuard, new VmScope { Controller = 0 });
        state.WriteCounter(0, state.Schema.Counter("max_pp"), 5);
        immediate &= !state.HasEffectiveKeyword(source, protect);
        var leader = state.Players[0].Leader;
        int initialLife = leader.Life;
        state.ApplyDamage(leader, 3, 1);
        vm.StepUntilBlocked();
        state.ApplyDamage(leader, 3, 1);
        vm.StepUntilBlocked();
        bool repeated = leader.Life == initialLife - 2;
        state.BanishEntity(source);
        state.ApplyDamage(leader, 3, 1);
        vm.StepUntilBlocked();
        check("觉醒光环即时随上限切换，主战者受伤能力逐次结算，吟唱筛选和离场撤销有效",
            parser.Errors.Count == 0 && filtered && immediate && repeated && leader.Life == initialLife - 5,
            $"filter={filtered} overflow={immediate} repeat={repeated} life={leader.Life}");
    }

    private static void ZoneMoveAndPrintedCopy(Action<string, bool, string> check)
    {
        var state = CoreState(2206, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(new CardDef { CardId = 829, Name = "Cost four fixture", Kind = CardKind.Follower,
            BaseCost = 4, BaseAttack = 2, BaseLife = 3 });
        state.RegisterCard(new CardDef { CardId = 830, Name = "Cost two fixture", Kind = CardKind.Follower,
            BaseCost = 2, BaseAttack = 1, BaseLife = 2 });
        var low = state.CreateEntity(830, ZoneRef.Deck, 0);
        var high = state.CreateEntity(829, ZoneRef.Deck, 0);
        var ability = parser.ParseAbilities("""
            on_play:
                select self:deck<Follower> sort=Cost-desc Random(1) where prop:Cost < 5
                move $selected to Board
                select self:hand<Follower> First(1)
                banish $selected
                spawn_copy 1 of $selected to Deck
            """).Single();
        var original = state.CreateEntity(829, ZoneRef.Hand, 0);
        original.Cost = 1;
        original.Attack = 12;
        original.Keywords.Add(state.Schema.Keyword("ward"));
        vm.PushAbility(ability, new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        var copy = state.Players[0].Deck.SingleOrDefault(e => e != low);
        check("牌组检索移动真实实体，消失后的同名复制恢复印刷属性",
            parser.Errors.Count == 0 && high.Zone == ZoneRef.Board && low.Zone == ZoneRef.Deck && original.Zone == ZoneRef.Banished
            && copy != null && copy.EntityId != original.EntityId && copy.Def == original.Def && copy.Cost == 4
            && copy.Attack == 2 && copy.Life == 3 && copy.Keywords.Count == 0,
            $"fromDeck={high.Zone} copy={copy?.Cost}/{copy?.Attack}");
    }
}
