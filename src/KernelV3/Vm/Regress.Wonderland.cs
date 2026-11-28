using System;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void WonderlandMechanics(Action<string, bool, string> check)
    {
        AffiliationChangesInPlace(check);
        LockedPpGrowthAndLeaderEffects(check);
        HandSizeAtInsertion(check);
        SourceBoundAbilityAura(check);
        ModifierExpiresAtCasterTurnStart(check);
        AttackValueRestrictionsAndKeywordWarnings(check);
        HandPlayObserverAndDestroyedTargetStats(check);
        ChoiceRestrictionsAndEmptySelection(check);
        VengeanceAndWardAttackRestriction(check);
        AuraGrantedAttackProtectionValue(check);
        DistinctCardNames(check);
    }

    private static void AffiliationChangesInPlace(Action<string, bool, string> check)
    {
        var state = CoreState(2180, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var ability = parser.ParseAbilities("on_play: affiliation clan=中立 on self:board<Follower> All").Single();
        var original = new CardDef { CardId = 780, Name = "Affiliation fixture", Kind = CardKind.Follower,
            Clan = state.Schema.Clan("精灵"), BaseAttack = 3, BaseLife = 5, Traits = new[] { state.Schema.Trait("测试兵种") } };
        state.RegisterCard(original);
        var ally = state.CreateEntity(780, ZoneRef.Board, 0);
        var other = state.CreateEntity(780, ZoneRef.Board, 1);
        ally.Life = 2;
        int entry = ally.EntrySerial;
        vm.PushAbility(ability, new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        var fixture = CoreCard(781, "Affiliation effect fixture", CardKind.Spell, 0, 0, new[] { ability });
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(fixture));
        check("职业转换修改当前实体和后续职业筛选，保留原卡、兵种及受伤状态", ally.Clan == state.Schema.Clan("中立")
            && ally.Clan != ally.Def.Clan && other.Clan == original.Clan && ally.Def == original && ally.EntrySerial == entry
            && ally.Attack == 3 && ally.Life == 2 && ally.Traits.Contains(state.Schema.Trait("测试兵种"))
            && rebuilt.Ok && AstCanonicalPrinter.PrintCard(rebuilt.Def) == AstCanonicalPrinter.PrintCard(fixture),
            $"ally={ally.Clan.Name} other={other.Clan.Name} life={ally.Life}");
    }

    private static void LockedPpGrowthAndLeaderEffects(Action<string, bool, string> check)
    {
        var state = CoreState(2181, out var turns, out var vm, new MatchRules { PpGainPerTurn = 2 });
        var parser = new AstCanonicalParser(state.Schema);
        var abilities = parser.ParseAbilities("""
            fanfare:
                grant_keyword suppress_turn_start_pp_growth to self:leader [dur=ThisMatch]
                grant_ability to self:leader [dur=ThisMatch]:
                    turn_end turn=Self:
                        deal 1 damage to opponent:leader
                        draw 1
            """);
        state.RegisterCard(CoreCard(782, "Leader grant fixture", CardKind.Follower, 1, 1, abilities));
        state.RegisterCard(CoreCard(783, "Deck filler fixture", CardKind.Spell, 0, 0));
        for (int p = 0; p < 2; p++)
            for (int i = 0; i < 7; i++) state.CreateEntity(783, ZoneRef.Deck, p);
        var max = state.Schema.Counter("max_pp");
        var pp = state.Schema.Counter("pp");
        state.WriteCounter(0, max, 4);
        state.WriteCounter(0, pp, 4);
        var source = state.CreateEntity(782, ZoneRef.Hand, 0);
        bool played = turns.PlayCard(0, source, vm) && turns.PlayCard(0, state.CreateEntity(782, ZoneRef.Hand, 0), vm);
        state.DestroyEntity(source);
        turns.EndTurn(0, vm);
        bool stacked = state.Players[1].Leader.Life == 19 && state.Players[0].Hand.Count == 2;
        turns.StartTurn(1, vm);
        turns.EndTurn(1, vm);
        bool otherNormal = state.ReadCounter(1, max) == 2 && state.Players[1].Leader.Life == 19;
        turns.StartTurn(0, vm);
        bool refill = state.ReadCounter(0, max) == 4 && state.ReadCounter(0, pp) == 4;
        vm.PushAbility(parser.ParseAbilities("on_play: gain_max_pp 1").Single(), new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        turns.StartTurn(0, vm);
        check("领袖回合末能力可叠加，冻结只停自动涨费，正常回费与主动涨费保留", parser.Errors.Count == 0
            && played && stacked && otherNormal && refill && state.ReadCounter(0, max) == 5 && state.ReadCounter(0, pp) == 5,
            $"stacked={stacked} other={otherNormal} refill={refill} max={state.ReadCounter(0, max)}");
    }

    private static void HandSizeAtInsertion(Action<string, bool, string> check)
    {
        (bool evolved, bool canAttack, int pings, int[] sizes, bool description) Run(int initial, int cap, int turn,
            Action<BattleState> addCards)
        {
            var state = CoreState(2182, out _, out var vm, new MatchRules { MaxHandSize = cap });
            var parser = new AstCanonicalParser(state.Schema);
            var abilities = parser.ParseAbilities("""
                aura if not is Evolved:
                    grant_keyword cannot_attack to $self
                on_add_to_hand turn=Self on(self:hand All) if event_amount = 9 and not is Evolved:
                    evolve $self
                    deal 2 damage to opponent:leader
                """);
            var card = CoreCard(784, "Hand threshold fixture", CardKind.Follower, 2, 3, abilities);
            state.RegisterCard(card);
            state.RegisterCard(CoreCard(785, "Hand entry fixture", CardKind.Follower, 1, 1));
            var source = state.CreateEntity(784, ZoneRef.Board, 0);
            for (int j = 0; j < initial; j++) state.CreateEntity(785, ZoneRef.Hand, 0);
            state.ActivePlayer = vm.CurrentTurnOwner = turn;
            bool restrictedBefore = state.HasEffectiveKeyword(source, state.Schema.Keyword("cannot_attack"));
            addCards(state);
            vm.StepUntilBlocked();
            return (source.IsEvolved, restrictedBefore && !state.HasEffectiveKeyword(source, state.Schema.Keyword("cannot_attack")),
                state.EventLog.Count(e => e.Kind == CoreEvent.OnDamaged),
                state.EventLog.Where(e => e.Kind == CoreEvent.OnAddToHand).Select(e => e.Amount).ToArray(),
                parser.Errors.Count == 0 && new ChineseCardPrinter().PrintCard(card).Contains("入手后的手牌张数"));
        }

        var batch = Run(8, 11, 0, state => { state.SpawnCard(785, ZoneRef.Hand, 0); state.SpawnCard(785, ZoneRef.Hand, 0); });
        var draw = Run(8, 9, 0, state => { state.CreateEntity(785, ZoneRef.Deck, 0); state.DrawCards(0, 1); });
        var bounce = Run(8, 9, 0, state => state.MoveEntity(state.CreateEntity(785, ZoneRef.Board, 0), ZoneRef.Hand, 0));
        var full = Run(9, 9, 0, state => { state.CreateEntity(785, ZoneRef.Deck, 0); state.DrawCards(0, 1); });
        var otherTurn = Run(8, 9, 1, state => state.SpawnCard(785, ZoneRef.Hand, 0));
        check("入手事件记录每张牌当时的手牌数，抽牌、生成、回手与爆牌均按阈值结算",
            batch.description && batch.evolved && batch.canAttack && batch.pings == 1 && batch.sizes.SequenceEqual(new[] { 9, 10 })
            && draw.evolved && draw.pings == 1 && bounce.evolved && bounce.pings == 1
            && !full.evolved && full.sizes.Length == 0 && !otherTurn.evolved && otherTurn.sizes.SequenceEqual(new[] { 9 }),
            $"sizes={string.Join(',', batch.sizes)} draw={draw.evolved} bounce={bounce.evolved} full={full.evolved}");
    }

    private static void SourceBoundAbilityAura(Action<string, bool, string> check)
    {
        var state = CoreState(2183, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var abilities = parser.ParseAbilities("""
            aura:
                grant_ability to self:board<Follower> All:
                    clash:
                        deal 1 damage to $opposing
            """);
        var card = CoreCard(786, "Clash aura fixture", CardKind.Amulet, 0, 0, abilities);
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(card));
        state.RegisterCard(card);
        state.RegisterCard(CoreCard(787, "Aura recipient fixture", CardKind.Follower, 1, 10));
        var existing = state.CreateEntity(787, ZoneRef.Board, 0);
        var first = state.CreateEntity(786, ZoneRef.Board, 0);
        var second = state.CreateEntity(786, ZoneRef.Board, 0);
        var late = state.SpawnCard(787, ZoneRef.Board, 0);
        var defender = state.CreateEntity(787, ZoneRef.Board, 1);
        var combat = new CombatResolver(state, state.Schema);
        existing.EnteredTurn = -1;
        late.EnteredTurn = -1;
        combat.ExecuteCombat(existing, defender, vm);
        bool stacked = defender.Life == 7;
        state.DestroyEntity(first);
        combat.ExecuteCombat(late, defender, vm);
        bool oneLeft = defender.Life == 5;
        state.BanishEntity(second);
        existing.AttacksThisTurn = 0;
        combat.ExecuteCombat(existing, defender, vm);
        check("在场光环向当前及后来随从授予触发能力，两来源独立叠加并逐一解除", parser.Errors.Count == 0
            && rebuilt.Ok && AstCanonicalPrinter.PrintCard(rebuilt.Def) == AstCanonicalPrinter.PrintCard(card)
            && new ChineseCardPrinter().PrintCard(card).Contains("此卡在场期间")
            && stacked && oneLeft && defender.Life == 4,
            $"stacked={stacked} oneLeft={oneLeft} final={defender.Life}");
    }

    private static void ModifierExpiresAtCasterTurnStart(Action<string, bool, string> check)
    {
        var state = CoreState(2184, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var ability = parser.ParseAbilities("""
            on_play:
                grant_ability to self:leader [dur=UntilStartOfOwnTurn]:
                    aura:
                        damage_modifier TakenCap amount=3 mask=All on $self
            """).Single();
        state.RegisterCard(CoreCard(788, "Start duration filler fixture", CardKind.Spell, 0, 0));
        for (int p = 0; p < 2; p++) state.CreateEntity(788, ZoneRef.Deck, p);
        vm.PushAbility(ability, new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        var leader = state.Players[0].Leader;
        turns.EndTurn(0, vm);
        turns.StartTurn(1, vm);
        turns.EndTurn(1, vm);
        state.ApplyDamage(leader, 6, 1);
        int beforeOwnStart = leader.Life;
        turns.StartTurn(0, vm);
        state.ApplyDamage(leader, 6, 1);
        var fixture = CoreCard(789, "Start duration fixture", CardKind.Spell, 0, 0, new[] { ability });
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(fixture));
        check("下个己方回合开始才移除伤害上限，覆盖对手回合结束后的间隔", parser.Errors.Count == 0
            && beforeOwnStart == 18 && leader.Life == 12 && rebuilt.Ok
            && AstCanonicalPrinter.PrintCard(rebuilt.Def) == AstCanonicalPrinter.PrintCard(fixture), $"life={beforeOwnStart}/{leader.Life}");
    }

    private static void AttackValueRestrictionsAndKeywordWarnings(Action<string, bool, string> check)
    {
        var state = CoreState(2185, out _, out var vm, new MatchRules { AllowZeroDamageAttacks = true });
        var parser = new AstCanonicalParser(state.Schema);
        var wolf = parser.ParseCard("""
            card 790 "Attack protection fixture" (Follower, atk=3, life=3):
                keywords: [not_be_attacked_by_low_attack, ward, unk_protection]
                on_play: grant_keyword unk_extra to $self
            """);
        bool warnings = parser.Errors.Count == 0 && parser.Warnings.Count == 2
            && parser.Warnings.Any(w => w.Contains("unk_protection")) && parser.Warnings.Any(w => w.Contains("unk_extra"));
        var tiger = parser.ParseCard("""
            card 791 "Target protection fixture" (Follower, atk=2, life=3):
                keywords: [untouchable]
            """);
        warnings &= parser.Warnings.Count == 0;
        var hero = parser.ParseCard("""
            card 792 "Destroy protection fixture" (Follower, atk=2, life=3):
                keywords: [cannot_destroy]
            """);
        state.RegisterCard(wolf);
        state.RegisterCard(tiger);
        state.RegisterCard(hero);
        var attacker = state.CreateEntity(792, ZoneRef.Board, 0);
        attacker.EnteredTurn = -1;
        var protectedAttack = state.CreateEntity(790, ZoneRef.Board, 1);
        var untargetable = state.CreateEntity(791, ZoneRef.Board, 1);
        var indestructible = state.CreateEntity(792, ZoneRef.Board, 1);
        var combat = new CombatResolver(state, state.Schema);
        attacker.Attack = 0;
        bool zero = combat.CanAttack(attacker, protectedAttack, out _);
        attacker.Attack = 1;
        bool one = !combat.CanAttack(attacker, protectedAttack, out _) && combat.CanAttack(attacker, untargetable, out _);
        attacker.Attack = 2;
        bool two = combat.CanAttack(attacker, protectedAttack, out _);
        var scope = new VmScope { Controller = 0, Source = EntityRef.From(attacker) };
        vm.PushAbility(parser.ParseAbilities("on_play: select opponent:board<Follower> Choose(1)").Single(), scope);
        vm.StepUntilBlocked();
        var candidates = vm.Pending?.Candidates;
        bool targeting = candidates?.Contains(untargetable.EntityId) == false && candidates.Contains(indestructible.EntityId);
        if (vm.Pending != null) vm.SubmitChoice(vm.Pending.ChoiceId, new[] { indestructible.EntityId });
        vm.StepUntilBlocked();
        state.DestroyEntity(indestructible);
        bool survivesDestroy = indestructible.Zone == ZoneRef.Board;
        state.ApplyDamage(untargetable, 2, 0);
        state.ApplyDamage(indestructible, 3, 0);
        state.ProcessStateBasedActions();
        check("攻击力保护只比较指定攻值，指定免疫和破坏免疫各按自己的规则处理，未知关键词有提示",
            warnings && zero && one && two && targeting && untargetable.Life == 1 && survivesDestroy
            && indestructible.Zone == ZoneRef.Cemetery, $"attack={zero}/{one}/{two} target={targeting} warnings={warnings}");
    }

    private static void HandPlayObserverAndDestroyedTargetStats(Action<string, bool, string> check)
    {
        var state = CoreState(2186, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var costListener = parser.ParseAbilities("on_play zone=Hand on(self:board<Follower> All where prop:BaseCost >= 2): set_cost $self to 0");
        state.RegisterCard(CoreCard(793, "Hand observer fixture", CardKind.Spell, 0, 0, costListener));
        state.RegisterCard(new CardDef { CardId = 794, Name = "Played fixture", Kind = CardKind.Follower,
            BaseCost = 2, BaseAttack = 3, BaseLife = 2 });
        state.RegisterCard(CoreCard(795, "Recipient fixture", CardKind.Follower, 1, 1));
        var handObserver = state.CreateEntity(793, ZoneRef.Hand, 0);
        bool notDiscountedInitially = state.EffectiveCost(handObserver) == 1;
        state.WriteCounter(0, state.Schema.Counter("pp"), 2);
        var played = state.CreateEntity(794, ZoneRef.Hand, 0);
        bool discounted = turns.PlayCard(0, played, vm) && state.EffectiveCost(handObserver) == 0;
        var recipient = state.CreateEntity(795, ZoneRef.Board, 0);
        var transfer = parser.ParseAbilities("""
            on_play:
                select self:board<Follower> Random(1) where prop:BaseCardId = 794
                destroy $selected
                select self:board<Follower> Random(1) where prop:BaseCardId = 795
                buff $selected by +prop:Attack($choose1)/+prop:Attack($choose1)
            """).Single();
        vm.PushAbility(transfer, new VmScope { Controller = 0 });
        vm.StepUntilBlocked();
        check("手牌出牌监听生效，销毁后第一次选择的攻击力仍可用于第二个目标", notDiscountedInitially
            && discounted && parser.Errors.Count == 0 && played.Zone == ZoneRef.Cemetery && recipient.Attack == 4 && recipient.Life == 4,
            $"discounted={discounted} recipient={recipient.Attack}/{recipient.Life}");
    }

    private static void ChoiceRestrictionsAndEmptySelection(Action<string, bool, string> check)
    {
        var state = CoreState(2187, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var mixed = parser.ParseAbilities("""
            on_play:
                select opponent:board Choose(1) where (is Follower or is Amulet)
                deal 1 damage to $selected
            """).Single();
        state.RegisterCard(CoreCard(796, "Mixed choice fixture", CardKind.Spell, 0, 0, new[] { mixed }));
        state.RegisterCard(CoreCard(797, "Choice follower fixture", CardKind.Follower, 1, 6));
        state.RegisterCard(CoreCard(798, "Choice amulet fixture", CardKind.Amulet, 0, 0));
        var source = state.CreateEntity(796, ZoneRef.Hand, 0);
        var survivor = state.CreateEntity(797, ZoneRef.Board, 0);
        var forced = state.CreateEntity(797, ZoneRef.Board, 1);
        var ordinary = state.CreateEntity(797, ZoneRef.Board, 1);
        var amulet = state.CreateEntity(798, ZoneRef.Board, 1);
        forced.Keywords.Add(state.Schema.Keyword("taunt_only_me"));
        var preview = PreChoiceInspector.Inspect(state, source, PlayerActionKind.PlayCard, null);
        bool previewForced = preview.Prompt?.Candidates.SequenceEqual(new[] { forced.EntityId }) == true;
        vm.PushAbility(mixed, new VmScope { Controller = 0, Source = EntityRef.From(source) });
        vm.StepUntilBlocked();
        bool vmForced = vm.Pending?.Candidates.SequenceEqual(new[] { forced.EntityId }) == true;
        if (vm.Pending != null) vm.SubmitChoice(vm.Pending.ChoiceId, new[] { forced.EntityId });
        vm.StepUntilBlocked();
        forced.Keywords.Add(state.Schema.Keyword("aura"));
        preview = PreChoiceInspector.Inspect(state, source, PlayerActionKind.PlayCard, null);
        bool otherCandidates = preview.Prompt?.Candidates.ToHashSet().SetEquals(new[] { ordinary.EntityId, amulet.EntityId }) == true;

        var selection = parser.ParseAbilities("""
            on_play:
                select opponent:board<Follower> Choose(1) where prop:BaseCardId = 9999
                destroy $selected
                destroy $choose1
                select opponent:board<Follower> Random(1)
                deal 2 damage to $selected
            """).Single();
        source.LastSelectedRefs.Clear();
        source.LastSelectedRefs.Add(EntityRef.From(survivor));
        source.LastChooseRefs.Clear();
        source.LastChooseRefs.Add(new[] { EntityRef.From(survivor) }.ToList());
        state.BanishEntity(ordinary);
        vm.PushAbility(selection, new VmScope { Controller = 0, Source = EntityRef.From(source) });
        vm.StepUntilBlocked();
        check("混合点选共享强制指定规则，空选清空旧目标，随机仍可命中无法指定随从",
            parser.Errors.Count == 0 && previewForced && vmForced && otherCandidates
            && survivor.Zone == ZoneRef.Board && forced.Life == 3 && vm.Pending == null,
            $"preview={previewForced} runtime={vmForced} others={otherCandidates} protectedLife={forced.Life}");
    }

    private static void VengeanceAndWardAttackRestriction(Action<string, bool, string> check)
    {
        var state = CoreState(2188, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var guard = parser.ParseAbilities("on_play if is Vengeance(self:leader): draw 1").Single();
        var aura = parser.ParseAbilities("aura: grant_keyword enable_vengeance to self:leader").Single();
        var spell = CoreCard(799, "Conditional spell fixture", CardKind.Spell, 0, 0, new[] { guard });
        state.RegisterCard(CoreCard(800, "Leader state aura fixture", CardKind.Amulet, 0, 0, new[] { aura }));
        state.RegisterCard(CoreCard(801, "Combat recipient fixture", CardKind.Follower, 3, 6));
        var independentEffects = parser.ParseAbilities("""
            fanfare:
                select opponent:board Choose(1) where (is Follower or is Amulet)
                destroy $selected
            fanfare if is Vengeance(self:leader):
                grant_keyword storm to $self
            """);
        state.RegisterCard(CoreCard(808, "Optional target fixture", CardKind.Follower, 1, 3, independentEffects));
        var evaluator = new VmEval(state);
        bool Active(int player) => evaluator.EvalBool(guard.Condition, new VmScope { Controller = player });
        bool inactiveAtFullLife = !Active(0);
        var auraSource = state.CreateEntity(800, ZoneRef.Board, 0);
        bool forcedForOwner = Active(0) && !Active(1);
        state.BanishEntity(auraSource);
        bool removed = !Active(0);
        state.Players[0].Leader.Life = 10;
        bool atThreshold = Active(0);
        var source = state.CreateEntity(808, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 1);
        bool independent = turns.PlayCard(0, source, vm) && vm.Pending == null
            && state.HasEffectiveKeyword(source, state.Schema.Keyword("storm"));
        state.Players[0].Leader.Life = 11;
        bool aboveThreshold = !Active(0);
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(spell));

        var attacker = state.CreateEntity(801, ZoneRef.Board, 0);
        var defender = state.CreateEntity(801, ZoneRef.Board, 1);
        attacker.EnteredTurn = -1;
        attacker.Keywords.Add(state.Schema.Keyword("cannot_attack_followers_without_ward"));
        var combat = new CombatResolver(state, state.Schema);
        bool onlyLeader = !combat.CanAttack(attacker, defender, out _) && combat.CanAttack(attacker, state.Players[1].Leader, out _);
        defender.Keywords.Add(state.Schema.Keyword("ward"));
        bool onlyWard = combat.CanAttack(attacker, defender, out _) && !combat.CanAttack(attacker, state.Players[1].Leader, out _);
        check("复仇随当前生命及光环变化，攻击限制允许主战者与具守护的随从",
            parser.Errors.Count == 0 && inactiveAtFullLife && forcedForOwner && removed && atThreshold && aboveThreshold
            && rebuilt.Ok && AstCanonicalPrinter.PrintCard(rebuilt.Def) == AstCanonicalPrinter.PrintCard(spell)
            && independent && onlyLeader && onlyWard,
            $"vengeance={forcedForOwner}/{removed}/{atThreshold}/{aboveThreshold} independent={independent} combat={onlyLeader}/{onlyWard}");
    }

    private static void AuraGrantedAttackProtectionValue(Action<string, bool, string> check)
    {
        var state = CoreState(2189, out _, out _);
        var parser = new AstCanonicalParser(state.Schema);
        var aura = parser.ParseAbilities("aura: grant_keyword cannot_be_attacked_by_attack(2) to self:board<Follower> All").Single();
        state.RegisterCard(CoreCard(802, "Parameterized aura fixture", CardKind.Amulet, 0, 0, new[] { aura }));
        state.RegisterCard(CoreCard(803, "Aura combat follower fixture", CardKind.Follower, 1, 5));
        var source = state.CreateEntity(802, ZoneRef.Board, 1);
        var attacker = state.CreateEntity(803, ZoneRef.Board, 0);
        var defender = state.CreateEntity(803, ZoneRef.Board, 1);
        attacker.EnteredTurn = -1;
        var combat = new CombatResolver(state, state.Schema);
        bool oneAllowed = combat.CanAttack(attacker, defender, out _);
        attacker.Attack = 2;
        bool twoBlocked = !combat.CanAttack(attacker, defender, out _);
        state.BanishEntity(source);
        check("光环授予的指定攻值防护保留参数并随来源离场消失", parser.Errors.Count == 0
            && oneAllowed && twoBlocked && combat.CanAttack(attacker, defender, out _), $"one={oneAllowed} two={twoBlocked}");
    }

    private static void DistinctCardNames(Action<string, bool, string> check)
    {
        var state = CoreState(2190, out _, out _);
        var parser = new AstCanonicalParser(state.Schema);
        var guard = parser.ParseAbilities("on_play if distinct(self:board<Follower> All) >= 3: draw 1").Single();
        var historyGuard = parser.ParseAbilities("on_play if distinct(self:cemetery<Follower> history=DestroyedThisMatch All) = 2: draw 1").Single();
        state.RegisterCard(CoreCard(804, "Named follower fixture", CardKind.Follower, 1, 5));
        state.RegisterCard(CoreCard(805, "Named follower fixture", CardKind.Follower, 3, 5));
        state.RegisterCard(CoreCard(806, "Other named fixture", CardKind.Follower, 1, 5));
        state.RegisterCard(CoreCard(807, "Third named fixture", CardKind.Follower, 1, 5));
        var first = state.CreateEntity(804, ZoneRef.Board, 0);
        var second = state.CreateEntity(805, ZoneRef.Board, 0);
        var other = state.CreateEntity(806, ZoneRef.Board, 0);
        var scope = new VmScope { Controller = 0 };
        var evaluator = new VmEval(state);
        bool sameNameCountedOnce = !evaluator.EvalBool(guard.Condition, scope);
        state.CreateEntity(807, ZoneRef.Board, 0);
        bool thirdNameCounts = evaluator.EvalBool(guard.Condition, scope);
        state.DestroyEntity(first);
        state.DestroyEntity(second);
        state.DestroyEntity(other);
        check("不同卡名计数合并同名异编号卡片，在离场快照上使用相同规则",
            parser.Errors.Count == 0 && sameNameCountedOnce && thirdNameCounts && evaluator.EvalBool(historyGuard.Condition, scope),
            $"sameName={sameNameCountedOnce} differentNames={thirdNameCounts}");
    }
}
