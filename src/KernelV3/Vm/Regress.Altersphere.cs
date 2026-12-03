using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private const string AlternateTierFixture = """
        card 850 "Alternate tier fixture" (Follower, cost=10, atk=2, life=3):
            fanfare: counter paid_tier by 10
            accelerate #850 (cost=7):
                on_play if prop:Cost($self) == 7:
                    select opponent:board<Amulet> Choose(1)
                    counter paid_tier by 7
            accelerate #850 (cost=2):
                on_play:
                    select opponent:board<Follower> Choose(1)
                    counter paid_tier by 2
        """;

    private static void AlternateTiersAndAbilityRemoval(Action<string, bool, string> check)
    {
        AccelerateTierRoundTrip(check);
        AccelerateTierSelection(check);
        TutorAccelerateFollowers(check);
        LosePrintedAbility(check);
        LoseGrantedAbility(check);
    }

    private static void TutorAccelerateFollowers(Action<string, bool, string> check)
    {
        const string fixture = """
            card 853 "Filtered tutor fixture" (Follower, clan=精灵, cost=1, atk=1, life=1):
                fanfare:
                    tutor self:deck<Follower> Random(1) where has accelerate
            """;
        var schema = GameSchema.CreateDefault();
        var parser = new AstCanonicalParser(schema);
        var def = parser.ParseCard(fixture);
        string canonical = AstCanonicalPrinter.PrintCard(def);
        bool parsed = parser.Errors.Count == 0 && canonical.Contains("where has accelerate")
            && AstCanonicalPrinter.PrintCard(parser.ParseCard(canonical)) == canonical && parser.Errors.Count == 0;
        var blocks = new Diy.DiyBlockDecompiler(schema).Decompile(def);
        var compiled = new Diy.DiyBlockCompiler(schema).Compile(blocks);
        bool blockRoundTrip = compiled.Ok && AstCanonicalPrinter.PrintCard(compiled.Def) == canonical;
        bool rendered = new ChineseCardPrinter().PrintCard(def).Contains("有【激奏】效果的随从");

        bool Run(int seed, bool matchingCards, out int selected)
        {
            var state = CoreState(seed, out var turns, out var vm);
            var p = new AstCanonicalParser(state.Schema);
            state.RegisterCard(p.ParseCard(fixture));
            state.RegisterCard(p.ParseCard(AlternateTierFixture));
            state.RegisterCard(new CardDef { CardId = 854, Kind = CardKind.Follower, Clan = state.Schema.Clan("精灵") });
            state.RegisterCard(new CardDef { CardId = 855, Kind = CardKind.Follower, CrystallizeDef = new CardDef { Kind = CardKind.Amulet } });
            state.RegisterCard(new CardDef { CardId = 856, Kind = CardKind.Spell, AccelerateDef = new CardDef { Kind = CardKind.Spell, BaseCost = 4 } });
            state.RegisterCard(new CardDef { CardId = 857, Kind = CardKind.Follower, Clan = state.Schema.Clan("中立"),
                AccelerateDef = new CardDef { Kind = CardKind.Spell, BaseCost = 4 } });
            foreach (int id in new[] { 854, 855, 856 }) state.CreateEntity(id, ZoneRef.Deck, 0);
            if (matchingCards)
                foreach (int id in new[] { 850, 857 }) state.CreateEntity(id, ZoneRef.Deck, 0);
            state.CreateEntity(850, ZoneRef.Deck, 1);
            var source = state.CreateEntity(def.CardId, ZoneRef.Hand, 0);
            state.WriteCounter(0, state.Schema.Counter("pp"), 1);
            bool played = turns.PlayCard(0, source, vm);
            var hand = state.Players[0].Hand;
            selected = hand.Count == 1 ? hand[0].Def.CardId : 0;
            return played && state.Players[1].Deck.Count == 1
                && state.EventLog.All(e => e.Kind != CoreEvent.OnDraw)
                && (matchingCards ? hand.Count == 1 && selected is 850 or 857
                    : hand.Count == 0 && state.Players[0].Deck.Count == 3);
        }

        var seen = new HashSet<int>();
        bool filtered = true;
        for (int seed = 1; seed <= 16; seed++)
        {
            filtered &= Run(seed, true, out int selected);
            seen.Add(selected);
        }
        bool noMatch = Run(17, false, out _);
        check("随机检索只匹配有激奏的随从，兼容单档、多档和中立卡，无匹配时不抽牌",
            parsed && blockRoundTrip && rendered && filtered && noMatch && seen.SetEquals(new[] { 850, 857 }),
            $"parse={parsed} blocks={blockRoundTrip} zh={rendered} filter={filtered} noMatch={noMatch} seen={string.Join(",", seen)}");
    }

    private static void AccelerateTierRoundTrip(Action<string, bool, string> check)
    {
        var schema = GameSchema.CreateDefault();
        var parser = new AstCanonicalParser(schema);
        var card = parser.ParseCard(AlternateTierFixture);
        bool parsed = parser.Errors.Count == 0 && card.AccelerateDefs.Select(a => a.BaseCost).SequenceEqual(new[] { 7, 2 });
        var canonical = AstCanonicalPrinter.PrintCard(card);
        var rebuilt = parser.ParseCard(canonical);
        bool cardRoundTrip = parser.Errors.Count == 0 && AstCanonicalPrinter.PrintCard(rebuilt) == canonical;
        var body = parser.ParseAbilitiesWithSubDefs(AstCanonicalPrinter.PrintBodyAndSubDefs(card));
        bool bodyRoundTrip = parser.Errors.Count == 0 && body.Accelerates.Count == 2;
        var blocks = new Diy.DiyBlockDecompiler(schema).Decompile(card);
        blocks.SelectedAccelerateTier = 1;
        var compiled = new Diy.DiyBlockCompiler(schema).Compile(blocks);
        bool blocksRoundTrip = compiled.Ok && AstCanonicalPrinter.PrintCard(compiled.Def) == canonical;
        var blockDiagnostic = !compiled.Ok ? string.Join(" | ", compiled.Errors)
            : blocksRoundTrip ? "OK" : AstCanonicalPrinter.PrintCard(compiled.Def).Replace('\n', '|');
        blocks.AccelerateCost = 7;
        bool rejectsDuplicateBlocks = !new Diy.DiyBlockCompiler(schema).Compile(blocks).Ok;
        parser.ParseCard(AlternateTierFixture.Replace("cost=2", "cost=7"));
        bool rejectsDuplicatePyAst = parser.Errors.Any(e => e.Contains("激奏费用重复"));
        var printer = new ChineseCardPrinter();
        string text = printer.PrintCard(card);
        check("多档激奏保留每档效体，整卡、效果块和积木能往返并拒绝同价档",
            parsed && cardRoundTrip && bodyRoundTrip && blocksRoundTrip && rejectsDuplicateBlocks && rejectsDuplicatePyAst
            && text.Contains("【激奏】2") && text.Contains("【激奏】7"),
            $"parse={parsed} card={cardRoundTrip} body={bodyRoundTrip} blocks={blockDiagnostic}");
    }

    private static void AccelerateTierSelection(Action<string, bool, string> check)
    {
        bool Run(int pp, int bonus, int expectedPay, TurnRunner.HandPlayMode expectedMode, bool full = false, bool amulet = true)
        {
            var state = CoreState(2210, out var turns, out _);
            var match = new MatchRunner(state);
            var vm = match.Vm;
            var parser = new AstCanonicalParser(state.Schema);
            var def = parser.ParseCard(AlternateTierFixture);
            state.RegisterCard(def);
            state.RegisterCard(CoreCard(851, "Low tier target fixture", CardKind.Follower, 1, 2));
            state.RegisterCard(CoreCard(852, "High tier target fixture", CardKind.Amulet, 0, 0));
            var low = state.CreateEntity(851, ZoneRef.Board, 1);
            var high = amulet ? state.CreateEntity(852, ZoneRef.Board, 1) : null;
            if (full)
                for (int i = 0; i < state.Rules.MaxBoardSize; i++) state.CreateEntity(851, ZoneRef.Board, 0);
            var ppCounter = state.Schema.Counter("pp");
            state.WriteCounter(0, ppCounter, pp);
            state.Players[0].BonusPp = bonus;
            var card = state.CreateEntity(def.CardId, ZoneRef.Hand, 0);
            var presentation = turns.EvaluateHandCardPresentation(0, card, true);
            var preview = PreChoiceInspector.Inspect(state, card, PlayerActionKind.PlayCard, Array.Empty<IReadOnlyList<int>>());
            bool restored = card.Def == def && card.Cost == 10;
            bool available = turns.CanPlayCard(0, card, out _);
            bool played = turns.PlayCard(0, card, vm);
            if (expectedMode == TurnRunner.HandPlayMode.Unplayable)
                return !played && !available && presentation == (expectedMode, expectedPay) && restored
                    && card.Zone == ZoneRef.Hand && state.ReadCounter(0, ppCounter) == pp && vm.Pending == null;

            var target = expectedPay == 2 ? low : expectedPay == 7 ? high : null;

            // 手牌报价必须在**打出之前**读取：PlayCard 之后这张卡已经离手（进战场或墓地），
            // 手牌 DTO 里自然不再有它 —— 在打完之后再按 EntityId 找手牌必然抛异常。
            var own = Net.FogOfWarSanitizer.BuildForViewer(state, match, 0, 0).Players[0]
                .Hand.SingleOrDefault(e => e.EntityId == card.EntityId);
            // 对手视角是暗牌，EntityId 被掩码，按真实手牌下标定位同一张。
            int cardIdx = state.Players[0].Hand.FindIndex(e => ReferenceEquals(e, card));
            var hidden = cardIdx >= 0
                ? Net.FogOfWarSanitizer.BuildForViewer(state, match, 1, 0).Players[0].Hand[cardIdx]
                : null;
            bool correctVisibleForm = target == null
                || (own != null && own.CardId == def.CardId && own.AccelerateCost == expectedPay
                    && hidden != null && hidden.AccelerateCost == null);
            bool choosesCorrectly = target == null
                ? preview.Prompt == null && vm.Pending == null
                : preview.Prompt?.Candidates.SequenceEqual(new[] { target.EntityId }) == true
                    && vm.Pending?.Candidates.SequenceEqual(new[] { target.EntityId }) == true;
            if (vm.Pending != null && target != null) vm.SubmitChoice(vm.Pending.ChoiceId, new[] { target.EntityId });
            vm.StepUntilBlocked();
            var eventDef = state.EventLog.Single(e => e.Kind == CoreEvent.OnPlay).Subject?.Snapshot?.Def;
            return played && available && restored && presentation == (expectedMode, expectedPay) && choosesCorrectly && correctVisibleForm
                && state.ReadCounter(0, state.Schema.Counter("paid_tier")) == expectedPay
                && state.ReadCounter(0, ppCounter) + state.Players[0].BonusPp == pp + bonus - expectedPay
                && vm.Pending == null && card.Def == def && eventDef?.BaseCost == expectedPay
                && card.Zone == (expectedMode == TurnRunner.HandPlayMode.Normal ? ZoneRef.Board : ZoneRef.Cemetery);
        }

        bool low = Run(6, 0, 2, TurnRunner.HandPlayMode.Accelerate);
        bool high = Run(6, 1, 7, TurnRunner.HandPlayMode.Accelerate);
        bool normal = Run(10, 0, 10, TurnRunner.HandPlayMode.Normal);
        bool full = Run(10, 0, 7, TurnRunner.HandPlayMode.Accelerate, full: true);
        bool noTarget = Run(7, 0, 7, TurnRunner.HandPlayMode.Unplayable, amulet: false);
        check("激奏档位在费用、可用额外 PP、预选与结算间一致，满场仍可激奏",
            low && high && normal && full && noTarget, $"low={low} high={high} normal={normal} full={full} noTarget={noTarget}");
    }

    private static void LosePrintedAbility(Action<string, bool, string> check)
    {
        var state = CoreState(2211, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var def = parser.ParseCard("""
            card 853 "Ability lifetime fixture" (Follower, atk=2, life=3):
                keywords: [ward]
                turn_end turn=Self:
                    if ctr:fixture_gate = 0:
                        counter expires by 1
                        lose_this_ability
                    counter after_loss by 1
                turn_end turn=Self:
                    counter retained by 1
            """);
        state.RegisterCard(def);
        var first = state.CreateEntity(853, ZoneRef.Board, 0);
        void End()
        {
            state.EmitEvent(new VmEvent { Kind = CoreEvent.TurnEnd, PlayerId = 0 });
            vm.StepUntilBlocked();
        }
        int Count(string name) => state.ReadCounter(0, state.Schema.Counter(name));
        End();
        bool firstRun = Count("expires") == 1 && Count("after_loss") == 1 && !first.IsSilenced
            && first.Keywords.Contains(state.Schema.Keyword("ward"));
        var exact = state.SpawnCopy(EntityRef.From(first), ZoneRef.Board, 0, exact: true);
        var fresh = state.SpawnCopy(EntityRef.From(first), ZoneRef.Board, 0, exact: false);
        End();
        bool copy = exact != null && fresh != null && Count("expires") == 2 && Count("after_loss") == 2 && Count("retained") == 4;
        state.MoveEntity(first, ZoneRef.Hand, 0);
        state.MoveEntity(first, ZoneRef.Board, 0);
        End();
        bool reset = Count("expires") == 3 && Count("after_loss") == 3 && Count("retained") == 7;

        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(def));
        var english = new EnglishCompiler(new Lexicon(state.Schema)).Compile("At the end of your turn, this card loses this ability.");
        check("失去当前能力后继续本次结算，同卡其他能力保留，精确复制继承且回手重置",
            parser.Errors.Count == 0 && firstRun && copy && reset && rebuilt.Ok
            && AstCanonicalPrinter.PrintCard(rebuilt.Def) == AstCanonicalPrinter.PrintCard(def)
            && new ChineseCardPrinter().PrintCard(def).Contains("失去此能力")
            && english.Ok && english.Abilities.Any(a => a.Body.Any(n => n is LoseThisAbilityNode)),
            $"first={firstRun} copy={copy} reset={reset} diy={rebuilt.Ok} english={english.Ok}");
    }

    private static void LoseGrantedAbility(Action<string, bool, string> check)
    {
        var state = CoreState(2212, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        state.RegisterCard(CoreCard(854, "Grant recipient fixture", CardKind.Follower, 1, 3));
        state.RegisterCard(CoreCard(855, "Grant origin fixture", CardKind.Amulet, 0, 0));
        var recipient = state.CreateEntity(854, ZoneRef.Board, 0);
        var provider = state.CreateEntity(855, ZoneRef.Board, 0);
        var plain = parser.ParseAbilities("""
            turn_end turn=Self:
                counter direct_grant by 1
                lose_this_ability
            """).Single();
        var aura = parser.ParseAbilities("""
            aura:
                grant_ability to self:board<Follower> All:
                    turn_end turn=Self:
                        counter aura_grant by 1
                        lose_this_ability
            """).Single();
        void Grant()
        {
            state.GrantAbility(recipient, plain);
            state.GrantAbility(provider, aura);
        }
        (int, int) End()
        {
            state.EmitEvent(new VmEvent { Kind = CoreEvent.TurnEnd, PlayerId = 0 });
            vm.StepUntilBlocked();
            return (state.ReadCounter(0, state.Schema.Counter("direct_grant")),
                state.ReadCounter(0, state.Schema.Counter("aura_grant")));
        }
        Grant();
        Grant();
        var first = End();
        var second = End();
        Grant();
        var again = End();
        check("同一个持有者的重复授予和同来源的光环实例独立失效，重新授予可以再触发",
            parser.Errors.Count == 0 && first == (2, 2) && second == (2, 2) && again == (3, 3),
            $"first={first} second={second} new={again}");
    }
}
