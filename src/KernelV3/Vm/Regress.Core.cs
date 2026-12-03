using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

// ============================================================================
// 核心回路回归：召唤失调 / 状态结算（SBA）/ 触发代词 / 属性减半
//
// 本轮钉住的四处缺口都在**每次原子动作之后**都会经过的回路上，
// 所以每一条都必须先钉现状再改：
//
//   1 召唤失调：EnteredTurn 只有 PlayCard 会写，能力召唤出来的实体恒为 0，
//     而 TurnNumber 已经 5+ —— CanAttack 认为它「不是本回合入场的」，
//     召唤出的随从当回合就能攻击主战者。
//   2 护符被 SBA 秒杀：ProcessStateBasedActions 把场上所有 Life<=0 的实体
//     当阵亡，而护符没有生命值概念（Life 恒 0），拍下来第一个 SBA 就进墓地。
//   3 触发主体代词：$self / $trigger 的主体过滤器是**槽位**目标，
//     判定作用域没带 Source / Trigger 锚点，池子恒空 ——
//     「本卡受到伤害时」这类监听器一次都不触发。
//   4 Halve 目标：生命减半必须对真实目标取 MaxLife，奇数向上取整。
// ============================================================================
public static partial class Regress
{
    public static string RunCore()
    {
        int pass = 0, total = 0;
        var log = new System.Text.StringBuilder();

        void Chk(string name, bool ok, string detail)
        {
            total++;
            if (ok) pass++;
            log.AppendLine((ok ? "[OK]   " : "[FAIL] ") + name + "  —— " + detail);
        }

        SummonSickness(Chk);
        AmuletSurvivesStateBasedActions(Chk);
        TriggerSubjectSlots(Chk);
        HalveDefenseTargets(Chk);
        DeckParityAndLeaderLife(Chk);
        ChooseFollowerOrLeader(Chk);
        ExtraTurns(Chk);
        CombatDamageByLife(Chk);
        CombatDamageByLifeUntilTurnEnd(Chk);
        RedirectLeaderDamage(Chk);
        WinMatchByEffect(Chk);
        BoardMergeAndBurial(Chk);
        BurialResultIsLocal(Chk);
        ManeuverRoundTrip(Chk);
        ChoosePlayVariant(Chk);
        UnionBurst(Chk);
        AffiliationAndAbilityTransfer(Chk);
        GrantAndReplaceTrait(Chk);
        DuplicateHandAdditions(Chk);
        HandAdditionCostChanges(Chk);
        CollectionExtremes(Chk);
        ConditionalHandCosts(Chk);
        PerTargetStats(Chk);
        MixedBoardChoiceAndDuration(Chk);
        TurnEndGrantedMultiplier(Chk);
        LifeAdjustmentPipelines(Chk);
        ConditionalSummonSequence(Chk);
        RandomDistinctCostMoves(Chk);
        BanishReplacement(Chk);
        TempestMechanics(Chk);
        WonderlandMechanics(Chk);
        StatTriggersAndRepeatedAbilities(Chk);
        AlternateTiersAndAbilityRemoval(Chk);
        FanfareFilterAndTurnLimitedBuff(Chk);
        PlayModeEventsAndPoolCounters(Chk);
        DawnOfCalamityMechanics(Chk);
        OmenOfStormsMechanics(Chk);
        GodwyrmMechanics(Chk);
        HeroesMechanics(Chk);
        FeedbackKeywordRules(Chk);
        LegacyScriptCompatibility(Chk);
        EvolutionPrintedStats(Chk);
        CardsReturnedToDeck(Chk);
        Avarice(Chk);
        Sv1GapFixes(Chk);
        ReviewErrorsMechanics(Chk);
        ZeroDamageCombatAndWrath(Chk);
        ReanimateTraitRule(Chk);

        log.AppendLine("OK " + pass + "/" + total);
        var head = new System.Text.StringBuilder();
        head.AppendLine();
        head.AppendLine("=== 回归 Core " + pass + "/" + total + " ===");
        head.Append(log);
        return head.ToString();
    }

    private static void BoardMergeAndBurial(Action<string, bool, string> chk)
    {
        var state = CoreState(2112, out var turns, out var vm);
        var schema = state.Schema;
        var listener = new AbilityDef
        {
            Trigger = TriggerSpec.Of(CoreEvent.OnBurialRite),
            Body = new EffectNode[] { new GrantExtraTurnNode() },
        };
        var partnerTarget = new TargetSpec
        {
            Zone = ZoneRef.Board, Owner = ZoneScope.Self, Mode = SelectMode.First, Count = NumExpr.Const(1),
            Where = new HasCardNameExpr { CardId = 687, Of = TargetSpec.Item },
        };
        var merge = new MergeBoardNode { Partner = partnerTarget, ResultCardId = 688, OutSlot = "$merged" };
        var burial = new BurialRiteNode { Count = NumExpr.Const(2), OutSlot = "$buried" };
        var parser = new AstCanonicalParser(schema);
        var parsed = parser.ParseAbilities(AstCanonicalPrinter.PrintAbilityDef(new AbilityDef
        {
            Trigger = TriggerSpec.Of(CoreEvent.OnPlay), Body = new EffectNode[] { merge, burial },
        }));
        chk("合成与葬送 AST 往返", parser.Errors.Count == 0 && parsed.FirstOrDefault()?.Body is
            [MergeBoardNode { ResultCardId: 688, OutSlot: "$merged" }, BurialRiteNode { Count.Value: 2, OutSlot: "$buried" }],
            string.Join(" / ", parser.Errors));

        var lastWords = new AbilityDef
        {
            Trigger = TriggerSpec.Of(CoreEvent.OnDestroy),
            Body = new EffectNode[] { new DealDamageNode { Target = TargetSpec.SelfLeader, Amount = NumExpr.Const(3) } },
        };
        state.RegisterCard(CoreCard(686, "Merge fixture", CardKind.Follower, 1, 2, new[] { lastWords }));
        state.RegisterCard(CoreCard(687, "Partner fixture", CardKind.Follower, 1, 2));
        state.RegisterCard(CoreCard(688, "Result fixture", CardKind.Follower, 4, 4));
        state.RegisterCard(CoreCard(689, "Listener fixture", CardKind.Amulet, 0, 0, new[] { listener }));
        var source = state.CreateEntity(686, ZoneRef.Board, 0);
        var scope = new VmScope { Controller = 0, Owner = ZoneScope.Self, Source = EntityRef.From(source) };
        vm.PushBody(new EffectNode[] { merge }, scope);
        vm.StepUntilBlocked();
        bool noPartner = source.Zone == ZoneRef.Board && scope.Read("$merged").Count == 0;
        var firstPartner = state.CreateEntity(687, ZoneRef.Board, 0);
        var otherPartner = state.CreateEntity(687, ZoneRef.Board, 0);
        state.CreateEntity(689, ZoneRef.Board, 0);
        var filler = state.CreateEntity(686, ZoneRef.Board, 0);
        vm.PushBody(new EffectNode[] { merge }, scope);
        vm.StepUntilBlocked();
        chk("满场合成按顺序消耗一份素材", noPartner && state.Players[0].Board.Count == 4
            && source.Zone == ZoneRef.Banished && firstPartner.Zone == ZoneRef.Banished && otherPartner.Zone == ZoneRef.Board
            && state.Players[0].DestroyedThisMatch.Count == 0 && scope.Read("$merged").Count == 1
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnBanish) == 2
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnBoardMerge) == 1,
            $"board={state.Players[0].Board.Count} partner={firstPartner.Zone}/{otherPartner.Zone}");

        var first = state.CreateEntity(686, ZoneRef.Hand, 0);
        var second = state.CreateEntity(686, ZoneRef.Hand, 0);
        var third = state.CreateEntity(686, ZoneRef.Hand, 0);
        vm.PushBody(new EffectNode[] { burial }, scope);
        vm.StepUntilBlocked();
        bool lacksSpace = vm.Pending == null && scope.Read("$buried").Count == 0 && state.Players[0].Hand.Count == 3;
        state.BanishEntity(filler);
        vm.PushBody(new EffectNode[] { burial }, scope);
        vm.StepUntilBlocked();
        var prompt = vm.Pending;
        if (prompt != null)
        {
            vm.SubmitChoice(prompt.ChoiceId, new[] { first.EntityId, second.EntityId });
            vm.StepUntilBlocked();
        }
        var matchCounter = schema.Counter("burial_rite");
        var turnCounter = schema.Counter("burial_rite_this_turn");
        chk("葬送要求足够空位和精确选择，保留破坏记录并压制谢幕曲", lacksSpace
            && prompt is { MinSelect: 2, MaxSelect: 2 } && state.Players[0].DestroyedThisMatch.Count == 2
            && state.ReadCounter(0, matchCounter) == 2 && state.ReadCounter(0, turnCounter) == 2
            && state.ReadCounter(0, schema.Counter("shadow")) == 2 && state.Players[0].Leader.Life == 21
            && scope.Read("$buried").Count == 2 && third.Zone == ZoneRef.Hand && state.Players[0].PendingExtraTurns == 2,
            $"space={lacksSpace} burial={state.ReadCounter(0, matchCounter)} leader={state.Players[0].Leader.Life}");
    }

    private static void ManeuverRoundTrip(Action<string, bool, string> chk)
    {
        var outcomes = new List<bool>();
        for (int action = 0; action < 6; action++)
        {
            var state = CoreState(2130 + action, out _, out var vm);
            var keyword = state.Schema.Keyword("maneuver");
            var trigger = new TriggerSpec
            {
                Event = CoreEvent.OnEnterField,
                SubjectFilter = TargetSpec.InZone(ZoneRef.Board)
                    .WithWhere(new NotSameEntityExpr { Of = TargetSpec.Item }),
            };
            state.RegisterCard(new CardDef
            {
                CardId = 690, Name = "Vehicle fixture", Kind = CardKind.Follower, BaseAttack = 2, BaseLife = 3,
                InnateKeywords = new[] { keyword },
                Abilities = new[] { new AbilityDef { Trigger = trigger, Body = new EffectNode[] { new MountPilotNode() } } },
            });
            state.RegisterCard(CoreCard(691, "Pilot fixture", CardKind.Follower, 3, 4));
            var vehicle = state.CreateEntity(690, ZoneRef.Board, 0);
            vehicle.EnteredTurn = 0;
            var combat = new CombatResolver(state, state.Schema);
            bool emptyBlocked = !combat.CanAttack(vehicle, state.Players[1].Leader, out _);
            var pilot = state.SpawnCard(691, ZoneRef.Board, 0);
            vm.StepUntilBlocked();
            bool onBoard = vehicle.IsManeuvering && pilot.Zone == ZoneRef.None && state.Players[0].Board.Count == 1
                && state.GetLive(pilot.EntityId, pilot.EntrySerial) == null && combat.CanAttack(vehicle, state.Players[1].Leader, out _)
                && state.EventLog.Count(e => e.Kind == CoreEvent.OnManeuver) == 1
                && !state.EventLog.Any(e => e.Kind == CoreEvent.OnLeaveField);
            switch (action)
            {
                case 0: state.DestroyEntity(vehicle); break;
                case 1: state.BanishEntity(vehicle); break;
                case 2: state.MoveEntity(vehicle, ZoneRef.Hand, 0); break;
                case 3: vehicle.Life = 0; state.ProcessStateBasedActions(); break;
                case 4: state.TransformEntity(vehicle, 691); break;
                case 5:
                    vm.PushBody(new EffectNode[] { new ModifyKeywordNode { Op = KeywordOp.SilenceAll, Target = TargetSpec.Self } },
                        new VmScope { Controller = 0, Source = EntityRef.From(vehicle) });
                    vm.StepUntilBlocked();
                    state.BanishEntity(vehicle);
                    break;
            }
            vm.StepUntilBlocked();
            bool result = action == 4
                ? state.Players[0].Board.Single() == vehicle && vehicle.Def.CardId == 691
                : action == 5 ? state.Players[0].Board.Count == 0
                : state.Players[0].Board.Single().Def.CardId == 691 && state.Players[0].Board.Single() != pilot;
            outcomes.Add(emptyBlocked && onBoard && result && !vehicle.IsManeuvering
                && state.EventLog.Count(e => e.Kind == CoreEvent.OnEnterField) == 1
                && state.EventLog.Count(e => e.Kind == CoreEvent.OnDismount) == (action >= 4 ? 0 : 1));
        }
        chk("操控覆盖正常离场、变身及失去操控能力", outcomes.All(v => v), string.Join(", ", outcomes));

        var full = CoreState(2138, out _, out _, new MatchRules { MaxBoardSize = 3 });
        full.RegisterCard(new CardDef { CardId = 690, Kind = CardKind.Follower, BaseLife = 1,
            InnateKeywords = new[] { full.Schema.Keyword("maneuver") } });
        full.RegisterCard(CoreCard(691, "Pilot fixture", CardKind.Follower, 1, 1));
        var first = full.CreateEntity(690, ZoneRef.Board, 0);
        var second = full.CreateEntity(690, ZoneRef.Board, 0);
        var firstPilot = full.CreateEntity(691, ZoneRef.Board, 0);
        bool firstMounted = full.MountPilot(first, firstPilot, preserveState: false);
        var secondPilot = full.CreateEntity(691, ZoneRef.Board, 0);
        bool secondMounted = full.MountPilot(second, secondPilot, preserveState: false);
        full.CreateEntity(691, ZoneRef.Board, 0);
        var merged = full.MergeBoard(first, second, 691, MergeRemoval.Remove);
        chk("操控回场格不足时只处理能回场的乘员", firstMounted && secondMounted && merged != null
            && full.Players[0].Board.Count == 3 && full.EventLog.Count(e => e.Kind == CoreEvent.OnDismount) == 1
            && full.Players[0].Cemetery.Count == 0 && full.Players[0].DestroyedThisMatch.Count == 0,
            $"board={full.Players[0].Board.Count} dismounts={full.EventLog.Count(e => e.Kind == CoreEvent.OnDismount)}");
    }

    private static void ChoosePlayVariant(Action<string, bool, string> chk)
    {
        var state = new BattleState(seed: 2140);
        var match = new MatchRunner(state);
        var sourceDef = new CardDef
        {
            CardId = 692, Name = "Form fixture", Kind = CardKind.Follower, BaseCost = 1, BaseAttack = 1, BaseLife = 1,
            PlayVariants = new[] { new PlayVariant(693), new PlayVariant(694), new PlayVariant(695, Condition: new ConstBoolExpr(false)) },
        };
        var chooseEnemy = TargetSpec.ChooseInZone(ZoneRef.Board, ZoneScope.Opponent, 1)
            .WithWhere(new HasKindExpr { Of = TargetSpec.Item, Kind = CardKind.Follower });
        var parser = new AstCanonicalParser(state.Schema);
        var fromChoice = parser.ParseCard(AstCanonicalPrinter.PrintCard(sourceDef).Replace("play_variant:", "choice:"));
        bool parsedChoice = parser.Errors.Count == 0 && fromChoice?.PlayVariants.Count == 3;
        state.RegisterCard(fromChoice ?? sourceDef);
        state.RegisterCard(CoreCard(693, "Unit form fixture", CardKind.Follower, 2, 2));
        state.RegisterCard(new CardDef
        {
            CardId = 694, Name = "Spell form fixture", Kind = CardKind.Spell, BaseCost = 9,
            Abilities = new[] { new AbilityDef { Trigger = TriggerSpec.Of(CoreEvent.OnPlay), Body = new EffectNode[] {
                new DealDamageNode { Target = chooseEnemy, Amount = NumExpr.Const(1) },
            } } },
        });
        state.RegisterCard(CoreCard(695, "Unavailable fixture", CardKind.Follower, 3, 3));
        var deck = Enumerable.Repeat(693, 12).ToArray();
        match.Start(0, deck, deck);
        match.ConfirmMulligan();
        var card = state.CreateEntity(692, ZoneRef.Hand, 0);
        var pickable = Enumerable.Range(0, 2).Select(_ => state.CreateEntity(693, ZoneRef.Board, 1)).ToArray();

        bool began = match.PlayCard(card);
        var prompt = match.PendingChoice;
        bool invalidRejected = !match.SubmitChoice(prompt?.ChoiceId ?? 0, new[] { 695 });
        bool cancelled = match.CancelPendingChoice() && card.Def.CardId == 692 && card.Zone == ZoneRef.Hand
            && match.Turns.AvailablePp(0) == 1;
        match.PlayCard(card);
        bool chose = match.SubmitChoice(match.PendingChoice.ChoiceId, new[] { 694 });
        var targetPrompt = match.PendingChoice;
        bool paidAfter = card.Def.CardId == 692 && match.Turns.AvailablePp(0) == 1;
        bool targetSelected = targetPrompt != null && match.SubmitChoice(targetPrompt.ChoiceId, new[] { pickable[1].EntityId });
        chk("出牌抉择先选形态再选目标，取消零消耗并按原费用结算", began && invalidRejected && cancelled && chose && paidAfter
            && targetSelected && prompt?.Candidates.SequenceEqual(new[] { 693, 694 }) == true
            && pickable[0].Life == 2 && pickable[1].Life == 1 && card.Def.CardId == 694 && card.Zone == ZoneRef.Cemetery
            && state.Players[0].PlayedThisMatch.Single().CardId == 694
            && !state.EventLog.Any(e => e.Kind == CoreEvent.OnTransform) && match.Turns.AvailablePp(0) == 0,
            $"cancel={cancelled} target={targetSelected} pps={match.Turns.AvailablePp(0)} card={card.Def.CardId}");

        var summoned = state.SpawnCard(692, ZoneRef.Board, 0);
        match.Vm.StepUntilBlocked();
        var parse = parser.ParseCard(AstCanonicalPrinter.PrintCard(fromChoice ?? sourceDef));
        var tree = new Diy.DiyBlockDecompiler(state.Schema).Decompile(parse);
        var compiled = new Diy.DiyBlockCompiler(state.Schema).Compile(tree);
        chk("出牌抉择仅用于手牌打出，卡面、AST 和积木保留条件", summoned.Def.CardId == 692 && match.PendingChoice == null
            && parsedChoice && parser.Errors.Count == 0 && compiled.Ok && compiled.Def.PlayVariants.Count == 3
            && compiled.Def.PlayVariants[2].Condition is ConstBoolExpr { Value: false },
            string.Join(" / ", parser.Errors.Concat(compiled.Errors)));
    }

    private static void UnionBurst(Action<string, bool, string> chk)
    {
        var state = CoreState(2143, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var def = parser.ParseCard("""
            card 696 "Burst fixture" (Follower, cost=1, atk=1, life=2):
                on_play:
                    if union_burst(7):
                        deal 1 damage to opp:leader
            """);
        if (def == null || parser.Errors.Count != 0)
        {
            chk("连结爆发 PyAST 解析", false, string.Join(" / ", parser.Errors));
            return;
        }
        var decompiler = new Diy.DiyBlockDecompiler(state.Schema);
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(decompiler.Decompile(def));
        string script = AstCanonicalPrinter.PrintCard(rebuilt.Def ?? def);
        chk("连结爆发阈值在 PyAST、中文卡面和积木之间保留", rebuilt.Ok && script.Contains("union_burst(7)")
            && new ChineseCardPrinter().PrintCard(def).Contains("【连结爆发】7"), string.Join(" / ", rebuilt.Errors));

        state.RegisterCard(def);
        state.RegisterCard(CoreCard(697, "Evolution fixture", CardKind.Follower, 1, 2));
        state.RegisterCard(new CardDef { CardId = 698, Kind = CardKind.Follower, BaseLife = 2,
            PlayVariants = new[] { new PlayVariant(696) } });
        var early = state.CreateEntity(696, ZoneRef.Hand, 0);
        var late = state.CreateEntity(696, ZoneRef.Deck, 0);
        var modified = state.CreateEntity(696, ZoneRef.Deck, 0);
        var opponent = state.CreateEntity(696, ZoneRef.Hand, 1);
        var choice = state.CreateEntity(698, ZoneRef.Hand, 0);
        var manual = state.CreateEntity(697, ZoneRef.Board, 0);
        var automatic = state.CreateEntity(697, ZoneRef.Board, 0);
        var opposing = state.CreateEntity(697, ZoneRef.Board, 1);
        var gauge = state.Schema.Counter("union_burst_gauge");

        bool manualEvolved = turns.Evolve(0, manual, super: false, vm);
        state.DrawCards(0, 2);
        bool lateHasNoHistory = state.ReadEntityCounter(late, gauge) == 0;
        state.ActivePlayer = 1;
        foreach (var target in new[] { automatic, opposing })
        {
            vm.PushBody(new EffectNode[] { new EvolveNode { Target = TargetSpec.Self } },
                new VmScope { Controller = target.PlayerId, Source = EntityRef.From(target) });
            vm.StepUntilBlocked();
        }
        bool progress = state.ReadEntityCounter(early, gauge) == 2 && state.ReadEntityCounter(late, gauge) == 1
            && state.ReadEntityCounter(opponent, gauge) == 1 && state.ReadEntityCounter(choice, gauge) == 2
            && state.ReadEntityCounter(early, state.Schema.Counter("skybound_gauge")) == 0;
        var adjustment = parser.ParseAbilities("on_play: counter union_burst_gauge on $self by 1");
        if (parser.Errors.Count == 0 && adjustment.Count == 1)
            vm.PushBody(adjustment[0].Body, new VmScope { Controller = 0, Source = EntityRef.From(modified) });
        vm.StepUntilBlocked();

        state.ActivePlayer = 0;
        state.WriteCounter(0, state.Schema.Counter("pp"), 3);
        var leader = state.Players[1].Leader;
        bool ready = turns.PlayCard(0, early, vm) && leader.Life == 20;
        bool waiting = turns.PlayCard(0, late, vm) && leader.Life == 20;
        bool directlyAdvanced = turns.PlayCard(0, modified, vm) && leader.Life == 19;
        chk("连结爆发按各张卡的手牌经历和当前回合结算", manualEvolved && lateHasNoHistory && progress
            && ready && waiting && directlyAdvanced, $"manual={manualEvolved} progress={progress} plays={ready}/{waiting}/{directlyAdvanced}");
    }

    private static void AffiliationAndAbilityTransfer(Action<string, bool, string> chk)
    {
        var state = CoreState(2141, out _, out var vm);
        var schema = state.Schema;
        var printedClan = schema.Clan("Warden");
        var newClan = schema.Clan("Neutral");
        var oldTrait = schema.Trait("Old");
        var newTrait = schema.Trait("New");
        AbilityDef LastWords(int harm) => new()
        {
            Trigger = TriggerSpec.Of(CoreEvent.OnDestroy),
            Body = new EffectNode[] { new DealDamageNode { Target = TargetSpec.OpponentLeader, Amount = NumExpr.Const(harm) } },
        };
        state.RegisterCard(new CardDef { CardId = 696, Name = "Donor fixture", Kind = CardKind.Follower, BaseLife = 3,
            Clan = printedClan, Traits = new[] { oldTrait }, Abilities = new[] { LastWords(2) } });
        state.RegisterCard(CoreCard(697, "Recipient fixture", CardKind.Follower, 2, 2));
        var recipient = state.CreateEntity(697, ZoneRef.Board, 0);
        var donor = state.CreateEntity(696, ZoneRef.Board, 1);
        var unaffected = state.CreateEntity(696, ZoneRef.Board, 1);
        unaffected.Keywords.Add(schema.Keyword("immune_effects_except_stats"));
        state.GrantAbility(donor, LastWords(3));
        var scope = new VmScope { Owner = ZoneScope.Self, Controller = 0, Source = EntityRef.From(recipient) };
        scope.Bind("$donor", new[] { donor, unaffected });
        var target = new TargetSpec { SourceKind = TargetSourceKind.Slot, Slot = "$donor" };
        vm.PushBody(new EffectNode[]
        {
            new ChangeAffiliationNode { Target = target, Clan = newClan, Trait = newTrait, ReplaceTraits = true },
            new ModifyStatsNode { Target = target, Attack = NumExpr.Const(1) },
            new CopyTriggeredAbilitiesNode { Donor = target, Steal = true },
        }, scope);
        vm.StepUntilBlocked();
        var snapshot = donor.TakeSnapshot();
        bool effective = vm.Eval.EvalBool(new HasClanExpr { Of = target, Clan = newClan }, scope);
        var copy = state.SpawnCopy(EntityRef.From(donor), ZoneRef.Hand, 0);
        scope.Bind("$invoke", new[] { donor });
        var invoke = new InvokeAbilityNode { Event = CoreEvent.OnDestroy,
            Target = new TargetSpec { SourceKind = TargetSourceKind.Slot, Slot = "$invoke" } };
        vm.PushBody(new EffectNode[] { invoke }, scope);
        vm.StepUntilBlocked();
        bool removedNotInvoked = state.Players[0].Leader.Life == 21 && state.Players[1].Leader.Life == 21;
        state.GrantAbility(donor, LastWords(1));
        vm.PushBody(new EffectNode[] { invoke }, scope);
        vm.StepUntilBlocked();
        chk("发动有效的授予能力时使用原持有者的视角", removedNotInvoked
            && state.Players[0].Leader.Life == 20 && state.Players[1].Leader.Life == 21,
            $"leaders={state.Players[0].Leader.Life}/{state.Players[1].Leader.Life}");
        state.DestroyEntity(donor);
        state.DestroyEntity(recipient);
        vm.StepUntilBlocked();
        chk("改变职业和兵种保留卡面定义，免疫仍允许攻防变化", effective && snapshot.Clan.Equals(newClan)
            && snapshot.Traits.SequenceEqual(new[] { newTrait }) && donor.Def.Clan.Equals(printedClan)
            && copy.Clan.Equals(newClan) && unaffected.Clan.Equals(printedClan) && unaffected.Attack == 1,
            $"live={donor.Clan.Name} snapshot={snapshot.Clan.Name} protected={unaffected.Clan.Name}");
        chk("夺取印制和授予的谢幕曲，原目标仍能获得新的谢幕曲", donor.LastWordsRemoved
            && !unaffected.LastWordsRemoved && state.Players[0].Leader.Life == 19 && state.Players[1].Leader.Life == 16,
            $"leaders={state.Players[0].Leader.Life}/{state.Players[1].Leader.Life}");
    }

    private static void BurialResultIsLocal(Action<string, bool, string> chk)
    {
        var state = CoreState(2209, out _, out var vm, new MatchRules { MaxBoardSize = 2 });
        var schema = state.Schema;
        var parser = new AstCanonicalParser(schema);
        var ability = parser.ParseAbilities("""
            on_play:
                if ctr:fixture_gate = 0:
                    burial_rite 1 -> $selected
                if count($selected) = 1:
                    deal 1 damage to opponent:leader
            """).Single();
        var counterCondition = parser.ParseAbilities(
            "on_play if ctr:burial_rite > 0 and ctr:burial_rite_this_turn > 0: restore 1 life to self:leader");
        var counterFixture = CoreCard(838, "Burial counter descriptions", CardKind.Spell, 0, 0, counterCondition);
        string description = new ChineseCardPrinter().PrintCard(counterFixture);
        state.RegisterCard(CoreCard(839, "Burial result fixture", CardKind.Follower, 1, 3));
        var source = state.CreateEntity(839, ZoneRef.Board, 0);
        var filler = state.CreateEntity(839, ZoneRef.Board, 0);
        var material = state.CreateEntity(839, ZoneRef.Hand, 0);
        var remaining = state.CreateEntity(839, ZoneRef.Hand, 0);
        var history = schema.Counter("burial_rite");
        state.WriteCounter(0, history, 3);
        source.LastSelectedRefs.Add(EntityRef.From(source));
        var enemyLeader = state.Players[1].Leader;
        int originalLife = enemyLeader.Life;
        VmScope Run()
        {
            var scope = new VmScope { Controller = 0, Source = EntityRef.From(source) };
            scope.Bind(TargetSpec.SlotSelected, new[] { source });
            vm.PushAbility(ability, scope);
            vm.StepUntilBlocked();
            return scope;
        }

        var full = Run();
        bool fullSkipped = vm.Pending == null && full.Read(TargetSpec.SlotSelected).Count == 0
            && material.Zone == ZoneRef.Hand && enemyLeader.Life == originalLife;

        state.BanishEntity(filler);
        var success = Run();
        bool prompted = vm.Pending?.Candidates.ToHashSet().SetEquals(new[] { material.EntityId, remaining.EntityId }) == true;
        if (prompted) vm.SubmitChoice(vm.Pending.ChoiceId, new[] { material.EntityId });
        vm.StepUntilBlocked();
        bool resolved = success.Read(TargetSpec.SlotSelected).Any(r => r.EntityId == material.EntityId)
            && material.Zone == ZoneRef.Cemetery && enemyLeader.Life == originalLife - 1;

        state.MoveEntity(remaining, ZoneRef.Deck, 0);
        var empty = Run();
        bool emptySkipped = vm.Pending == null && empty.Read(TargetSpec.SlotSelected).Count == 0
            && enemyLeader.Life == originalLife - 1 && state.ReadCounter(0, history) == 4;
        chk("葬送结果仅代表本次，满场和手牌无素材均写入空结果并清除旧选择",
            parser.Errors.Count == 0 && fullSkipped && prompted && resolved && emptySkipped
            && description.Contains("本局已葬送的随从数") && description.Contains("本回合已葬送的随从数"),
            $"full={fullSkipped} prompted={prompted} success={resolved} empty={emptySkipped}");
    }

    private static void GrantAndReplaceTrait(Action<string, bool, string> chk)
    {
        var state = CoreState(2208, out var turns, out var vm);
        var schema = state.Schema;
        var parser = new AstCanonicalParser(schema);
        var action = parser.ParseCard("""
            card 836 "Trait reassignment fixture" (Spell, cost=1):
                on_play:
                    select self:board<Follower> Choose(1)
                    grant_trait "Scout Wing" to $selected
                    replace_trait Guard with Captain on $selected
                    replace_trait Missing with Unwanted on $selected
                    if has trait Captain($selected) and not has trait Guard($selected) and has trait "Scout Wing"($selected):
                        counter trait_fixture by 1
            """);
        bool parsed = parser.Errors.Count == 0;
        var guard = schema.Trait("Guard");
        var captain = schema.Trait("Captain");
        var veteran = schema.Trait("Veteran");
        var scout = schema.Trait("Scout Wing");
        var clan = schema.Clan("Warden");
        state.RegisterCard(action);
        var follower = new CardDef
        {
            CardId = 837, Name = "Two traits fixture", Kind = CardKind.Follower,
            BaseAttack = 2, BaseLife = 4, Clan = clan, Traits = new[] { guard, veteran },
        };
        state.RegisterCard(follower);
        var selected = state.CreateEntity(837, ZoneRef.Board, 0);
        var other = state.CreateEntity(837, ZoneRef.Board, 0);
        selected.Life = 2;
        int entry = selected.EntrySerial;

        state.WriteCounter(0, schema.Counter("pp"), 1);
        bool played = turns.PlayCard(0, state.CreateEntity(836, ZoneRef.Hand, 0), vm);
        bool chose = vm.Pending?.Candidates.Contains(selected.EntityId) == true;
        if (chose) vm.SubmitChoice(vm.Pending.ChoiceId, new[] { selected.EntityId });
        vm.StepUntilBlocked();
        bool converted = selected.Traits.SetEquals(new[] { captain, veteran, scout })
            && selected.Clan.Equals(clan) && selected.Life == 2 && selected.EntrySerial == entry
            && other.Traits.SetEquals(new[] { guard, veteran }) && selected.Def == follower
            && state.ReadCounter(0, schema.Counter("trait_fixture")) == 1;

        state.DestroyEntity(selected);
        var historicCheck = parser.ParseAbilities("""
            on_play if count(self:cemetery<Follower> history=DestroyedThisMatch All where has trait Captain and not has trait Guard) = 1:
                draw 1
            """).Single().Condition;
        bool historical = parser.Errors.Count == 0 && vm.Eval.EvalBool(historicCheck, new VmScope { Controller = 0 });
        var blocks = new Diy.DiyBlockDecompiler(schema).Decompile(action);
        var rebuilt = new Diy.DiyBlockCompiler(schema).Compile(blocks);
        var canonical = AstCanonicalPrinter.PrintCard(action);
        var roundTrip = parser.ParseCard(canonical);
        chk("兵种可授予或按原兵种替换，历史筛选和积木往返保留转换",
            parsed && played && chose && converted && historical && rebuilt.Ok && parser.Errors.Count == 0
            && AstCanonicalPrinter.PrintCard(rebuilt.Def) == canonical && AstCanonicalPrinter.PrintCard(roundTrip) == canonical,
            $"parsed={parsed} converted={converted} history={historical} diy={rebuilt.Ok}");
    }

    private static void DuplicateHandAdditions(Action<string, bool, string> chk)
    {
        var state = CoreState(2142, out _, out var vm);
        var aura = new AbilityDef
        {
            Trigger = new TriggerSpec { Event = CoreEvent.PassiveAura, DuringTurn = TurnOwnerScope.Self },
            Body = new EffectNode[] { new DuplicateHandAdditionsNode { CardId = 698 } },
        };
        state.RegisterCard(CoreCard(698, "Hand fixture", CardKind.Follower, 2, 2));
        state.RegisterCard(CoreCard(699, "Aura fixture", CardKind.Amulet, 0, 0, new[] { aura }));
        var first = state.CreateEntity(699, ZoneRef.Board, 0);
        var second = state.CreateEntity(699, ZoneRef.Board, 0);
        var scope = new VmScope { Controller = 0, Owner = ZoneScope.Self };
        vm.PushBody(new EffectNode[] { new SpawnCardNode { CardId = 698, ToZone = ZoneRef.Hand } }, scope);
        vm.StepUntilBlocked();
        bool doubled = state.Players[0].Hand.Count == 2 && scope.Read(TargetSpec.SlotCreated).Count == 2;
        state.CreateEntity(698, ZoneRef.Deck, 0);
        state.DrawCards(0, 1);
        bool drawOnce = state.Players[0].Hand.Count == 3;
        var handSource = state.CreateEntity(698, ZoneRef.Cemetery, 0);
        state.MoveEntity(handSource, ZoneRef.Hand, 0);
        bool cemeteryDoubled = state.Players[0].Hand.Count == 5;
        state.ActivePlayer = 1;
        state.SpawnCard(698, ZoneRef.Hand, 0);
        bool otherTurn = state.Players[0].Hand.Count == 6;
        state.ActivePlayer = 0;
        state.BanishEntity(first);
        state.BanishEntity(second);
        state.SpawnCard(698, ZoneRef.Hand, 0);
        var parser = new AstCanonicalParser(state.Schema);
        var parsed = parser.ParseAbilities(AstCanonicalPrinter.PrintAbilityDef(aura));
        chk("指定牌加手翻倍：不叠加、限定回合和来源，输出槽包含副本", doubled && drawOnce && cemeteryDoubled && otherTurn
            && state.Players[0].Hand.Count == 7 && parser.Errors.Count == 0
            && parsed.SingleOrDefault()?.Body.SingleOrDefault() is DuplicateHandAdditionsNode { CardId: 698 },
            $"created={scope.Read(TargetSpec.SlotCreated).Count} draw={drawOnce} cemetery={cemeteryDoubled} hand={state.Players[0].Hand.Count}");
    }

    private static void HandAdditionCostChanges(Action<string, bool, string> chk)
    {
        var state = CoreState(2144, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        const int cardId = 710, observerId = 711;
        var abilities = parser.ParseAbilities("on_add_to_hand on(any:hand All): halve_cost $trigger");
        var printed = AstCanonicalPrinter.PrintAbilities(abilities);
        bool syntax = parser.Errors.Count == 0 && printed.Contains("on_add_to_hand")
            && parser.ParseAbilities(printed).SingleOrDefault()?.Trigger.Event == CoreEvent.OnAddToHand
            && parser.Errors.Count == 0;
        state.RegisterCard(new CardDef { CardId = cardId, Kind = CardKind.Follower, BaseCost = 7, BaseLife = 2 });
        state.RegisterCard(CoreCard(observerId, "Hand observer fixture", CardKind.Amulet, 0, 0, abilities));
        var observer = state.CreateEntity(observerId, ZoneRef.Board, 0);
        var firstDraw = state.CreateEntity(cardId, ZoneRef.Deck, 0);
        var secondDraw = state.CreateEntity(cardId, ZoneRef.Deck, 0);
        state.DrawCards(0, 2);
        vm.StepUntilBlocked();
        var searched = state.CreateEntity(cardId, ZoneRef.Deck, 1);
        state.MoveEntity(searched, ZoneRef.Hand, 1);
        var returned = state.CreateEntity(cardId, ZoneRef.Board, 1);
        returned.Cost = 1;
        state.MoveEntity(returned, ZoneRef.Hand, 1);
        var copied = state.SpawnCopy(EntityRef.From(firstDraw), ZoneRef.Hand, 1, exact: true);
        var batch = new VmScope { Controller = 1 };
        vm.PushBody(new EffectNode[] { new SpawnCardNode { CardId = cardId, ToZone = ZoneRef.Hand, Count = NumExpr.Const(3) } }, batch);
        vm.StepUntilBlocked();
        bool allEntryPaths = firstDraw.Cost == 4 && secondDraw.Cost == 4 && searched.Cost == 4 && returned.Cost == 4
            && copied.Cost == 2 && state.Players[1].Hand.Count == 6
            && state.Players[1].Hand.Where(e => e != copied).All(e => e.Cost == 4)
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnReturnToHand) == 1
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnAddToHand) == 8;

        while (state.Players[0].Hand.Count < state.Rules.MaxHandSize) state.CreateEntity(cardId, ZoneRef.Hand, 0);
        var overflow = state.CreateEntity(cardId, ZoneRef.Deck, 0);
        state.DrawCards(0, 1);
        vm.StepUntilBlocked();
        bool overflowSkipped = overflow.Zone == ZoneRef.Cemetery && overflow.Cost == 7
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnAddToHand) == 8;

        observer.IsSilenced = true;
        var whileSilenced = state.SpawnCard(cardId, ZoneRef.Hand, 1);
        vm.StepUntilBlocked();
        state.BanishEntity(observer);
        var afterLeaving = state.SpawnCard(cardId, ZoneRef.Hand, 1);
        vm.StepUntilBlocked();
        chk("加手牌监听按张、跨玩家改费用，沉默或离场后只停止后续改费", syntax && allEntryPaths
            && overflowSkipped && whileSilenced.Cost == 7 && afterLeaving.Cost == 7 && firstDraw.Cost == 4,
            $"syntax={syntax} paths={allEntryPaths} overflow={overflowSkipped} costs={firstDraw.Cost}/{whileSilenced.Cost}/{afterLeaving.Cost}");

        var setter = parser.ParseAbilities("on_add_to_hand on(self:hand All): set_cost $trigger to 3");
        state.RegisterCard(CoreCard(712, "Hand setter fixture", CardKind.Amulet, 0, 0, setter));
        state.CreateEntity(712, ZoneRef.Board, 1);
        var set = state.SpawnCard(cardId, ZoneRef.Hand, 1);
        vm.StepUntilBlocked();
        chk("加手牌监听可直接设定费用", parser.Errors.Count == 0 && set.Cost == 3, $"cost={set.Cost}");

        var timeline = CoreState(2146, out _, out var timelineVm);
        timeline.RegisterCard(state.CardDefOf(cardId));
        timeline.RegisterCard(state.CardDefOf(observerId));
        var arriving = timeline.CreateEntity(observerId, ZoneRef.Hand, 0);
        timelineVm.PushBody(new EffectNode[]
        {
            new SpawnCardNode { CardId = cardId, ToZone = ZoneRef.Hand },
            new MoveZoneNode { Target = TargetSpec.Self, ToZone = ZoneRef.Board },
            new SpawnCardNode { CardId = cardId, ToZone = ZoneRef.Hand },
        }, new VmScope { Controller = 0, Source = EntityRef.From(arriving) });
        timelineVm.StepUntilBlocked();
        var costs = timeline.Players[0].Hand.Select(e => e.Cost).ToArray();
        chk("加手牌监听不追溯同一条效果中较早的加手牌", costs.SequenceEqual(new[] { 7, 4 }), string.Join("/", costs));
    }

    private static void CollectionExtremes(Action<string, bool, string> chk)
    {
        var state = CoreState(2145, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var spell = parser.ParseCard("""
            card 713 "Extremum fixture" (Spell):
                on_play:
                    deal maxof prop:Attack (self:board<Follower> All) damage to opp:board<Follower> Choose(1)
            """);
        if (parser.Errors.Count != 0 || spell?.Abilities.SingleOrDefault()?.Body.SingleOrDefault() is not DealDamageNode damage)
        {
            chk("集合极值 PyAST 解析", false, string.Join(" / ", parser.Errors));
            return;
        }

        var tree = new Diy.DiyBlockDecompiler(state.Schema).Decompile(spell);
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(tree);
        string output = AstCanonicalPrinter.PrintCard(rebuilt.Def ?? spell);
        var min = parser.ParseAbilities("on_play: deal minof:Attack(self:board<Follower> All) damage to opp:leader");
        var minExpr = (min.SingleOrDefault()?.Body.SingleOrDefault() as DealDamageNode)?.Amount;
        bool minSyntax = parser.Errors.Count == 0 && minExpr is { Op: NumOp.ExtremeOf, TakeMax: false };
        var eval = new VmEval(state);
        var scope = new VmScope { Controller = 0 };
        bool empty = eval.EvalNum(damage.Amount, scope) == 0 && eval.EvalNum(minExpr, scope) == 0;

        state.RegisterCard(CoreCard(714, "Stat fixture", CardKind.Follower, 1, 10));
        state.RegisterCard(CoreCard(715, "Nonfollower fixture", CardKind.Amulet, 12, 0));
        var first = state.CreateEntity(714, ZoneRef.Board, 0);
        var second = state.CreateEntity(714, ZoneRef.Board, 0);
        state.CreateEntity(715, ZoneRef.Board, 0);
        var enemy = state.CreateEntity(714, ZoneRef.Board, 1);
        state.CreateEntity(714, ZoneRef.Board, 1);
        first.Attack = -2;
        second.Attack = -3;
        bool respectsStat = eval.EvalNum(damage.Amount, scope) == 0 && eval.EvalNum(minExpr, scope) == 0;

        first.Attack = second.Attack = 5;
        bool tie = eval.EvalNum(damage.Amount, scope) == 5;
        vm.PushBody(spell.Abilities[0].Body, scope);
        var pending = vm.StepUntilBlocked() == VmStatus.WaitingForInput ? vm.Pending : null;
        first.Attack = 1;
        second.Attack = 6;
        bool distinct = eval.EvalNum(damage.Amount, scope) == 6 && eval.EvalNum(minExpr, scope) == 1;
        if (pending != null) vm.SubmitChoice(pending.ChoiceId, new[] { enemy.EntityId });
        vm.StepUntilBlocked();
        chk("集合极值按结算时的集合取值，空集合为零，沿用属性读取规则", rebuilt.Ok && output.Contains("maxof:Attack(")
            && new ChineseCardPrinter().PrintCard(spell).Contains("最高") && minSyntax && empty && respectsStat && tie && distinct
            && pending?.Candidates.Count == 2 && enemy.Life == 4,
            $"empty={empty} stat={respectsStat} tie={tie} distinct={distinct} candidates={pending?.Candidates.Count} life={enemy.Life}");
    }

    private static void ConditionalHandCosts(Action<string, bool, string> chk)
    {
        var state = new BattleState(seed: 2147);
        var parser = new AstCanonicalParser(state.Schema);
        const int bodyId = 716, unitId = 717, amuletId = 718;
        var def = parser.ParseCard("""
            card 716 "Conditional cost fixture" (Follower, cost=7, atk=1, life=2):
                aura zone=Hand:
                    if prop:Life(self:leader All) <= 12:
                        if prop:Cost($self) >= 6:
                            modify_cost $self by -3
                    if count(self:board All) >= 2:
                        modify_cost $self by -2
                fanfare:
                    deal 1 damage to opp:board<Follower> Choose(1)
                accelerate "Alternate fixture" (cost=1):
                    on_play:
                        deal 1 damage to opp:leader
            """);
        if (def == null || parser.Errors.Count != 0)
        {
            chk("手牌条件改费 PyAST 解析", false, string.Join(" / ", parser.Errors));
            return;
        }
        string script = AstCanonicalPrinter.PrintCard(def);
        bool roundTrip = parser.ParseCard(script) != null && parser.Errors.Count == 0;
        var blocks = new Diy.DiyBlockDecompiler(state.Schema).Decompile(def);
        var compiled = new Diy.DiyBlockCompiler(state.Schema).Compile(blocks);
        parser.ParseAbilities("aura zone=Hand:\n    if true:\n        draw 1");
        chk("手牌常驻条件改费通过 PyAST 与积木往返，并在中文卡面显示", roundTrip && compiled.Ok
            && AstCanonicalPrinter.PrintCard(compiled.Def).Contains("aura zone=Hand") && parser.Errors.Count > 0
            && new ChineseCardPrinter().PrintCard(def).Contains("此卡在手牌期间"), string.Join(" / ", compiled.Errors));

        state.RegisterCard(def);
        state.RegisterCard(CoreCard(unitId, "Unit fixture", CardKind.Follower, 1, 3));
        state.RegisterCard(CoreCard(amuletId, "Board fixture", CardKind.Amulet, 0, 0));
        var match = new MatchRunner(state);
        var deck = Enumerable.Repeat(unitId, 12).ToArray();
        match.Start(0, deck, deck);
        match.ConfirmMulligan();
        var card = state.CreateEntity(bodyId, ZoneRef.Hand, 0);
        var foe1 = state.CreateEntity(unitId, ZoneRef.Board, 1);
        var foe2 = state.CreateEntity(unitId, ZoneRef.Board, 1);
        state.WriteCounter(0, state.Schema.Counter("pp"), 3);
        var leader = state.Players[0].Leader;
        bool inactive = state.EffectiveCost(card) == 7
            && match.EvaluateHandCardPresentation(0, card, true) == (TurnRunner.HandPlayMode.Accelerate, 1);
        leader.Life = 12;
        bool discountOnLife = state.EffectiveCost(card) == 4;
        state.CreateEntity(unitId, ZoneRef.Board, 0);
        var amulet = state.CreateEntity(amuletId, ZoneRef.Board, 0);
        bool combined = state.EffectiveCost(card) == 2;
        match.Vm.PushBody(new EffectNode[] { new ModifyCostNode { Target = TargetSpec.Self,
            Op = CostModOp.Add, Value = NumExpr.Const(-1) } }, new VmScope { Controller = 0, Source = EntityRef.From(card) });
        match.Vm.StepUntilBlocked();
        bool stacked = card.Cost == 6 && state.EffectiveCost(card) == 1;
        card.IsSilenced = true;
        bool silenced = state.EffectiveCost(card) == 6;
        card.IsSilenced = false;
        leader.Life = 13;
        bool healed = state.EffectiveCost(card) == 4;
        state.BanishEntity(amulet);
        bool lostBoardSlot = state.EffectiveCost(card) == 6;
        state.CreateEntity(amuletId, ZoneRef.Board, 0);
        leader.Life = 12;
        chk("手牌报价随阈值双向变化并保留一次性改费", inactive && discountOnLife && combined && stacked
            && silenced && healed && lostBoardSlot && state.EffectiveCost(card) == 1,
            $"life={discountOnLife}/{healed} board={combined}/{lostBoardSlot} stored={card.Cost}");

        // 己方视角：手牌 EntityId 原样下发，可按 id 精确定位。
        var own = Net.FogOfWarSanitizer.BuildForViewer(state, match, 0, 0).Players[0].Hand.Single(e => e.EntityId == card.EntityId);
        // 对手视角：手牌是暗牌，EntityId 被掩码成 -100-idx，只能按真实手牌下标定位同一张卡。
        int ownIdx = state.Players[0].Hand.FindIndex(e => ReferenceEquals(e, card));
        var hidden = Net.FogOfWarSanitizer.BuildForViewer(state, match, 1, 0).Players[0].Hand[ownIdx];
        var scope = new VmScope { Controller = 0, Source = EntityRef.From(card) };
        bool sameCost = new VmEval(state).EvalNum(NumExpr.Prop(StatKey.Cost), scope) == 1
            && match.EvaluateHandCardPresentation(0, card, true) == (TurnRunner.HandPlayMode.Normal, 1)
            && own.Cost == 6 && own.EffectiveHandCost == 1 && hidden.IsHidden && hidden.EffectiveHandCost == null;
        bool began = match.PlayCard(card);
        var pending = match.PendingChoice;
        bool selected = pending != null && match.SubmitChoice(pending.ChoiceId, new[] { foe2.EntityId });
        chk("条件手牌费用统一属性读取、联机报价、预选与扣费", sameCost && began && selected
            && pending.Candidates.SequenceEqual(new[] { foe1.EntityId, foe2.EntityId })
            && card.Zone == ZoneRef.Board && foe1.Life == 3 && foe2.Life == 2 && match.Turns.AvailablePp(0) == 2,
            $"quote={sameCost} choice={selected} zone={card.Zone} pp={match.Turns.AvailablePp(0)}");
    }

    private static void PerTargetStats(Action<string, bool, string> chk)
    {
        var state = CoreState(2148, out _, out var vm);
        state.RegisterCard(CoreCard(719, "Source fixture", CardKind.Follower, 4, 5));
        state.RegisterCard(CoreCard(720, "First target fixture", CardKind.Follower, 2, 2));
        state.RegisterCard(CoreCard(721, "Second target fixture", CardKind.Follower, 7, 7));
        var source = state.CreateEntity(719, ZoneRef.Board, 0);
        var first = state.CreateEntity(720, ZoneRef.Board, 0);
        var second = state.CreateEntity(721, ZoneRef.Board, 0);
        var scope = new VmScope { Controller = 0, Source = EntityRef.From(source) };
        scope.Bind(TargetSpec.SlotItem, new[] { source });
        var parser = new AstCanonicalParser(state.Schema);
        var ability = parser.ParseAbilities("on_play: set_stats self:board<Follower> other All to (prop:Attack($item) * 2)/(prop:Life($item) * 2)")
            .SingleOrDefault();
        if (ability == null || parser.Errors.Count != 0)
        {
            chk("逐目标攻防表达式解析", false, string.Join(" / ", parser.Errors));
            return;
        }

        var fixture = CoreCard(722, "Item expression fixture", CardKind.Spell, 0, 0, new[] { ability });
        var workspace = new Diy.DiyBlockDecompiler(state.Schema).Decompile(fixture);
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(workspace);
        vm.PushBody(ability.Body, scope);
        vm.StepUntilBlocked();
        bool ownValues = source.Attack == 4 && source.Life == 5 && first.Attack == 4 && first.Life == 4
            && second.Attack == 14 && second.Life == 14 && scope.Read(TargetSpec.SlotItem).Single().EntityId == source.EntityId;
        chk("set_stats 的 $item 逐项取值，外层绑定和积木往返保留", ownValues && rebuilt.Ok
            && AstCanonicalPrinter.PrintCard(rebuilt.Def).Contains("prop:Attack($item)")
            && new ChineseCardPrinter().PrintCard(fixture).Contains("该目标的攻击力"), $"stats={first.Attack}/{first.Life},{second.Attack}/{second.Life}");

        var all = TargetSpec.InZone(ZoneRef.Board, ZoneScope.Self);
        var basePlusItem = NumExpr.Add(NumExpr.Prop(StatKey.Attack, TargetSpec.Self), NumExpr.Prop(StatKey.Attack, TargetSpec.Item));
        vm.PushBody(new EffectNode[] { new ModifyStatsNode { Target = all, Op = StatModOp.Set, Attack = basePlusItem } }, scope);
        vm.StepUntilBlocked();
        bool readsBeforeWrites = source.Attack == 8 && first.Attack == 8 && second.Attack == 18;

        var roll = NumExpr.RandRange(1, 100, rollId: 9);
        vm.PushBody(new EffectNode[] {
            new ModifyStatsNode { Target = all, Op = StatModOp.Set, Attack = roll, Life = roll },
            new ModifyStatsNode { Target = TargetSpec.InZone(ZoneRef.Leader, ZoneScope.Self), Op = StatModOp.Set, Attack = roll },
        }, scope);
        vm.StepUntilBlocked();
        int shared = state.Players[0].Leader.Attack;
        chk("批量攻防修改先取值，同一能力的随机结果跨目标共享", readsBeforeWrites && shared > 0
            && state.Players[0].Board.All(e => e.Attack == shared && e.Life == shared), $"snapshot={readsBeforeWrites} roll={shared}");

        first.Attack = 3;
        first.Life = 2;
        first.MaxLife = 5;
        var multiply = parser.ParseAbilities("on_play: multiply_stats self:board<Follower> other All by 2/2").SingleOrDefault();
        bool multiplyParsed = parser.Errors.Count == 0 && multiply?.Body.SingleOrDefault() is ModifyStatsNode { Op: StatModOp.Multiply };
        var multiplyCard = CoreCard(722, "Multiplier fixture", CardKind.Spell, 0, 0, new[] { multiply });
        var multiplyBlocks = new Diy.DiyBlockCompiler(state.Schema).Compile(new Diy.DiyBlockDecompiler(state.Schema).Decompile(multiplyCard));
        if (multiplyParsed) vm.PushBody(multiply.Body, scope);
        vm.StepUntilBlocked();
        chk("攻防乘法独立缩放当前生命和生命上限，并保留积木语义", multiplyParsed && multiplyBlocks.Ok
            && AstCanonicalPrinter.PrintCard(multiplyBlocks.Def).Contains("multiply_stats ")
            && first.Attack == 6 && first.Life == 4 && first.MaxLife == 10 && source.Attack == shared,
            $"stats={first.Attack}/{first.Life}/{first.MaxLife}");
    }

    private static void MixedBoardChoiceAndDuration(Action<string, bool, string> chk)
    {
        var state = CoreState(2149, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var choose = parser.ParseAbilities("on_play: select opp:board Choose(1) where (is Follower or is Amulet)").SingleOrDefault();
        bool parsed = parser.Errors.Count == 0 && choose?.Body.SingleOrDefault() is SelectTargetNode;
        state.RegisterCard(CoreCard(723, "Board unit fixture", CardKind.Follower, 1, 1));
        state.RegisterCard(CoreCard(724, "Board amulet fixture", CardKind.Amulet, 0, 0));
        var follower = state.CreateEntity(723, ZoneRef.Board, 1);
        var amulet = state.CreateEntity(724, ZoneRef.Board, 1);
        var scope = new VmScope { Controller = 0 };
        if (parsed) vm.PushBody(choose.Body, scope);
        vm.StepUntilBlocked();
        var prompt = vm.Pending;
        if (prompt != null) vm.SubmitChoice(prompt.ChoiceId, new[] { amulet.EntityId });
        vm.StepUntilBlocked();
        chk("同一次点选可同时列出随从和护符", parsed && prompt?.Candidates.SequenceEqual(new[] { follower.EntityId, amulet.EntityId }) == true
            && vm.Pending == null && scope.Read(TargetSpec.SlotSelected).SingleOrDefault().EntityId == amulet.EntityId,
            $"parsed={parsed} candidates={prompt?.Candidates.Count}");

        parser.ParseAbilities("on_play: set_stats $self to 1/1 [dur=NextTurn]");
        bool rejectsUnknown = parser.Errors.Any(e => e.Contains("dur=NextTurn"));
        var legal = parser.ParseAbilities("on_play: set_stats $self to 1/1 [dur=UntilEndOfOpponentTurn]").SingleOrDefault();
        chk("显式非法 dur 报错，合法持续时间可解析", rejectsUnknown && parser.Errors.Count == 0
            && legal?.Body.SingleOrDefault() is ModifyStatsNode { Duration: DurationKind.UntilEndOfOpponentTurn },
            $"rejected={rejectsUnknown}");
    }

    private static void TurnEndGrantedMultiplier(Action<string, bool, string> chk)
    {
        var state = CoreState(2151, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var granted = parser.ParseAbilities("""
            on_enter:
                grant_ability to $self [dur=ThisTurn]:
                    turn_end turn=Self:
                        multiply_stats self:board<Follower> other All by 3/2
            """).SingleOrDefault();
        if (parser.Errors.Count > 0 || granted == null)
        {
            chk("限时授予的回合末倍率", false, string.Join(" / ", parser.Errors));
            return;
        }

        state.RegisterCard(CoreCard(731, "Multiplier grant fixture", CardKind.Follower, 1, 3, new[] { granted }));
        state.RegisterCard(CoreCard(732, "Affected fixture", CardKind.Follower, 2, 5));
        var ally = state.CreateEntity(732, ZoneRef.Board, 0);
        ally.Life = 3;
        var source = state.CreateEntity(731, ZoneRef.Board, 0);
        vm.EnqueueEvent(new VmEvent { Kind = CoreEvent.OnEnterField, Subject = EntityRef.From(source) });
        vm.StepUntilBlocked();
        bool held = state.GrantedAbilities.Any(g => g.e == source);
        turns.EndTurn(0, vm);
        bool expired = !state.GrantedAbilities.Any(g => g.e == source);
        state.TurnNumber++;
        turns.EndTurn(0, vm);
        chk("限时授予在本次回合末按目标倍率结算一次，之后到期", held && expired
            && source.Attack == 1 && ally.Attack == 6 && ally.Life == 6 && ally.MaxLife == 10,
            $"held={held} expired={expired} stats={ally.Attack}/{ally.Life}/{ally.MaxLife}");

        var replaced = CoreState(2152, out var replacementTurns, out var replacementVm);
        var old = new AstCanonicalParser(replaced.Schema).ParseAbilities("""
            turn_end turn=Self:
                transform self:board<Follower> All where prop:BaseCardId = 731 into #732
            """).Single();
        replaced.RegisterCard(CoreCard(731, "Replaceable fixture", CardKind.Follower, 1, 3, new[] { granted }));
        replaced.RegisterCard(CoreCard(732, "Replacement fixture", CardKind.Follower, 2, 5));
        replaced.RegisterCard(CoreCard(733, "Earlier listener fixture", CardKind.Amulet, 0, 0, new[] { old }));
        replaced.CreateEntity(733, ZoneRef.Board, 0);
        var unaffected = replaced.CreateEntity(732, ZoneRef.Board, 0);
        var replacedSource = replaced.CreateEntity(731, ZoneRef.Board, 0);
        replacementVm.EnqueueEvent(new VmEvent { Kind = CoreEvent.OnEnterField, Subject = EntityRef.From(replacedSource) });
        replacementVm.StepUntilBlocked();
        replacementTurns.EndTurn(0, replacementVm);
        chk("同一回合末事件中先被变身时，队列中的旧授予能力作废", replacedSource.Def.CardId == 732
            && unaffected.Attack == 2 && unaffected.Life == 5, $"source={replacedSource.Def.CardId} ally={unaffected.Attack}/{unaffected.Life}");
    }

    private static void LifeAdjustmentPipelines(Action<string, bool, string> chk)
    {
        var state = CoreState(2153, out _, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var ability = parser.ParseAbilities("on_play: adjust_life any:leader All to (3 + 5)").SingleOrDefault();
        if (parser.Errors.Count > 0 || ability?.Body.SingleOrDefault() is not AdjustLifeNode)
        {
            chk("生命调整解析", false, string.Join(" / ", parser.Errors));
            return;
        }
        var fixture = CoreCard(734, "Life adjustment fixture", CardKind.Spell, 0, 0, new[] { ability });
        var workspace = new Diy.DiyBlockDecompiler(state.Schema).Decompile(fixture);
        var rebuilt = new Diy.DiyBlockCompiler(state.Schema).Compile(workspace);
        string printed = AstCanonicalPrinter.PrintCard(fixture);
        var reparsed = parser.ParseCard(printed);
        chk("生命调整由 PyAST、中文卡面与 DIY 积木保留", rebuilt.Ok && reparsed != null
            && parser.Errors.Count == 0 && AstCanonicalPrinter.PrintCard(reparsed) == printed
            && AstCanonicalPrinter.PrintCard(rebuilt.Def) == printed
            && new ChineseCardPrinter().PrintCard(fixture).Contains("通过伤害或回复"), $"blocks={rebuilt.Ok}");

        var own = state.Players[0].Leader;
        var opposing = state.Players[1].Leader;
        own.Life = 13;
        opposing.Life = 5;
        var scope = new VmScope { Controller = 0 };
        vm.PushBody(ability.Body, scope);
        vm.StepUntilBlocked();
        var damage = state.EventLog.SingleOrDefault(e => e.Kind == CoreEvent.OnDamaged);
        var heal = state.EventLog.SingleOrDefault(e => e.Kind == CoreEvent.OnHealed);
        bool correctDeltas = own.Life == 8 && opposing.Life == 8 && own.MaxLife == 21 && opposing.MaxLife == 21
            && damage?.Subject?.EntityId == own.EntityId && damage.Amount == 5
            && heal?.Subject?.EntityId == opposing.EntityId && heal.Amount == 3;
        vm.PushBody(ability.Body, scope);
        vm.StepUntilBlocked();
        chk("生命调整按差额发受伤和回复事件，相等时无事件，生命上限保留", correctDeltas
            && state.EventLog.Count(e => e.Kind is CoreEvent.OnDamaged or CoreEvent.OnHealed) == 2,
            $"damage={damage?.Amount} heal={heal?.Amount} max={own.MaxLife}/{opposing.MaxLife}");

        own.Life = 13;
        opposing.Life = 5;
        opposing.MaxLife = 7;
        var barrier = state.Schema.Keyword("barrier");
        own.Keywords.Add(barrier);
        vm.PushBody(ability.Body, scope);
        vm.StepUntilBlocked();
        chk("生命调整遵循屏障和回复上限", own.Life == 13 && !own.Keywords.Contains(barrier)
            && opposing.Life == 7 && opposing.MaxLife == 7, $"life={own.Life}/{opposing.Life}");
    }

    private static void ConditionalSummonSequence(Action<string, bool, string> chk)
    {
        (bool parsed, int summons, int damage, bool destroyed) Run(int boardCards, bool hasToken)
        {
            var state = CoreState(2154, out var turns, out var vm);
            var parser = new AstCanonicalParser(state.Schema);
            var ability = parser.ParseAbilities("""
                turn_end turn=Self:
                    if count(self:board All) < 5 and count(self:board<Follower> All where prop:BaseCardId = 735) > 0:
                        if count(self:board All) = 3:
                            summon 1 #735
                            deal count(self:board<Follower> All where prop:BaseCardId = 735) damage to opponent:leader
                            destroy $self
                        else:
                            summon 1 #735
                """).SingleOrDefault();
            if (parser.Errors.Count > 0 || ability == null) return (false, 0, 0, false);
            state.RegisterCard(CoreCard(735, "Counted token fixture", CardKind.Follower, 1, 1));
            state.RegisterCard(CoreCard(736, "Board count fixture", CardKind.Amulet, 0, 0));
            state.RegisterCard(CoreCard(737, "Conditional spawn fixture", CardKind.Amulet, 0, 0, new[] { ability }));
            var source = state.CreateEntity(737, ZoneRef.Board, 0);
            for (int i = 1; i < boardCards; i++) state.CreateEntity(i == 1 && hasToken ? 735 : 736, ZoneRef.Board, 0);
            turns.EndTurn(0, vm);
            return (true, state.EventLog.Count(e => e.Kind == CoreEvent.OnSummon), 21 - state.Players[1].Leader.Life, source.Zone == ZoneRef.Cemetery);
        }

        var exact = Run(3, true);
        var fewer = Run(2, true);
        var more = Run(4, true);
        var full = Run(5, true);
        var missing = Run(3, false);
        var skipped = (true, 0, 0, false);
        var onlySummon = (true, 1, 0, false);
        chk("精确战场张数和指定随从在召唤前判定，结算只召唤一次并按新数量伤害",
            exact == (true, 1, 2, true) && fewer == onlySummon && more == onlySummon && full == skipped && missing == skipped,
            $"exact={exact} fewer={fewer} more={more} full={full} missing={missing}");
    }

    private static void RandomDistinctCostMoves(Action<string, bool, string> chk)
    {
        const string script = """
            on_play:
                move self:deck<Follower> RandomDistinctCost(prop:BoardSpace(self:leader)) where prop:BaseCardId != 741 to Board
                destroy $created
            """;
        var parseState = CoreState(0, out _, out _);
        var parser = new AstCanonicalParser(parseState.Schema);
        var ability = parser.ParseAbilities(script).SingleOrDefault();
        if (parser.Errors.Count != 0 || ability?.Body.Count != 2)
        {
            chk("异费随机检索语法", false, string.Join(" / ", parser.Errors));
            return;
        }

        var card = CoreCard(741, "Selection fixture", CardKind.Follower, 1, 2, new[] { ability });
        var printed = AstCanonicalPrinter.PrintCard(card);
        var roundTrip = parser.ParseCard(printed);
        var blocks = new Diy.DiyBlockDecompiler(parseState.Schema).Decompile(card);
        var rebuilt = new Diy.DiyBlockCompiler(parseState.Schema).Compile(blocks);
        bool syntax = parser.Errors.Count == 0 && roundTrip != null && AstCanonicalPrinter.PrintCard(roundTrip) == printed;
        bool rendered = new ChineseCardPrinter().PrintCard(card).Contains("费用各异");
        var rebuiltText = rebuilt.Ok ? AstCanonicalPrinter.PrintCard(rebuilt.Def) : "";
        bool matchesBlocks = rebuiltText == printed;
        chk("异费随机检索和战场空位支持 PyAST、卡面和积木往返", syntax && rendered && matchesBlocks,
            $"syntax={syntax} rendered={rendered} blocks={matchesBlocks}"
                + (matchesBlocks ? "" : " expected=" + printed.ReplaceLineEndings(" │ ") + " actual=" + rebuiltText.ReplaceLineEndings(" │ ")));

        int[] Run(int seed, int boardSize, bool oneCost, out bool valid)
        {
            var state = CoreState(seed, out _, out var vm, new MatchRules { MaxBoardSize = boardSize });
            state.RegisterCard(card);
            foreach (var (id, cost, kind) in new[]
            {
                (742, 0, CardKind.Follower), (743, 8, CardKind.Follower),
                (744, 8, CardKind.Follower), (745, 12, CardKind.Follower), (746, 5, CardKind.Amulet),
            })
                state.RegisterCard(new CardDef
                {
                    CardId = id, Name = "Deck fixture " + id, Kind = kind, BaseCost = cost, BaseAttack = 1, BaseLife = 2,
                });
            var source = state.CreateEntity(741, ZoneRef.Board, 0);
            var previous = state.CreateEntity(742, ZoneRef.Board, 1);
            source.LastCreatedRefs.Add(EntityRef.From(previous));
            var excluded = state.CreateEntity(741, ZoneRef.Deck, 0);
            var amulet = state.CreateEntity(746, ZoneRef.Deck, 0);
            int[] cards = oneCost ? new[] { 743, 744 } : new[] { 742, 743, 744, 745 };
            var originals = cards.Select(id => state.CreateEntity(id, ZoneRef.Deck, 0)).ToList();
            var scope = new VmScope { Controller = 0, Source = EntityRef.From(source) };
            vm.PushAbility(ability, scope);
            vm.StepUntilBlocked();
            var summoned = state.EventLog.Where(e => e.Kind == CoreEvent.OnSummon).Select(e => e.Subject.Value.EntityId).ToArray();
            var destroyed = state.EventLog.Where(e => e.Kind == CoreEvent.OnDestroy).Select(e => e.Subject.Value.EntityId).ToArray();
            int[] costs = summoned.Select(id => originals.Single(e => e.EntityId == id).Cost).ToArray();
            valid = vm.Status == VmStatus.Completed && costs.Distinct().Count() == costs.Length
                && costs.Length == Math.Min(boardSize - 1, oneCost ? 1 : 3)
                && summoned.SequenceEqual(destroyed) && source.Zone == ZoneRef.Board && previous.Zone == ZoneRef.Board
                && excluded.Zone == ZoneRef.Deck && amulet.Zone == ZoneRef.Deck
                && originals.Count(e => e.Zone == ZoneRef.Deck) == originals.Count - costs.Length;
            return costs;
        }

        var orders = new HashSet<string>();
        bool validOrders = true;
        for (int seed = 1; seed <= 24; seed++)
        {
            var costs = Run(seed, 3, false, out bool valid);
            validOrders &= valid;
            orders.Add(string.Join(",", costs));
        }
        var replay = Run(1, 3, false, out _).SequenceEqual(Run(1, 3, false, out _));
        var highAndZero = Run(1, 6, false, out bool thirdSlot).OrderBy(c => c).SequenceEqual(new[] { 0, 8, 12 });
        Run(2, 3, true, out bool tooFewCosts);
        Run(3, 1, false, out bool full);
        chk("异费检索随机排序，按实际空位移入原实体并只破坏本批对象", validOrders && orders.Count == 6 && replay
            && highAndZero && thirdSlot && tooFewCosts && full,
            $"orders={orders.Count} replay={replay} differentCosts={highAndZero} full={full}");
    }

    private static void BanishReplacement(Action<string, bool, string> chk)
    {
        var state = CoreState(2161, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var grants = parser.ParseAbilities("""
            fanfare:
                grant_keyword destroy_instead_of_banish to self:board<Follower> other All
            on_summon on(self:board<Follower> other All):
                grant_keyword destroy_instead_of_banish to $trigger
            """).ToArray();
        var lastWords = parser.ParseAbilities("last_words: deal 2 damage to opponent:leader").Single();
        var sourceDef = CoreCard(750, "Replacement grant fixture", CardKind.Follower, 2, 2, grants);
        state.RegisterCard(sourceDef);
        state.RegisterCard(CoreCard(751, "Replacement recipient fixture", CardKind.Follower, 1, 1, new[] { lastWords }));
        var early = state.CreateEntity(751, ZoneRef.Board, 0);
        var source = state.CreateEntity(750, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 1);
        bool played = turns.PlayCard(0, source, vm);
        var later = state.SpawnCard(751, ZoneRef.Board, 0);
        var enemy = state.SpawnCard(751, ZoneRef.Board, 1);
        vm.StepUntilBlocked();
        var replacement = state.Schema.Keyword("destroy_instead_of_banish");
        bool marked = early.Keywords.Contains(replacement) && later.Keywords.Contains(replacement)
            && !source.Keywords.Contains(replacement) && !enemy.Keywords.Contains(replacement);
        state.BanishEntity(source);
        var afterSource = state.SpawnCard(751, ZoneRef.Board, 0);
        vm.StepUntilBlocked();
        state.BanishEntity(early);
        state.BanishEntity(later);
        state.BanishEntity(afterSource);
        vm.StepUntilBlocked();
        bool correctEvents = state.EventLog.Count(e => e.Kind == CoreEvent.OnDestroy) == 2
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnBanish) == 2
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnLeaveField) == 4;
        chk("入场授予和后续召唤授予均可将放逐改为完整破坏，持有者独立保留效果", played && marked && correctEvents
            && early.Zone == ZoneRef.Cemetery && later.Zone == ZoneRef.Cemetery && afterSource.Zone == ZoneRef.Banished
            && state.ReadCounter(0, state.Schema.Counter("shadow")) == 2 && state.Players[0].DestroyedThisMatch.Count == 2
            && state.Players[1].Leader.Life == 17 && new ChineseCardPrinter().PrintCard(sourceDef).Contains("被消失时改为被破坏"),
            $"marked={marked} zones={early.Zone}/{later.Zone}/{afterSource.Zone} events={correctEvents}");

        var ghostAbilities = parser.ParseAbilities("on_leave on($self): banish $self").Append(lastWords).ToArray();
        state.RegisterCard(CoreCard(752, "Two replacements fixture", CardKind.Follower, 1, 1, ghostAbilities));
        var effect = state.SpawnCard(752, ZoneRef.Board, 0);
        var byRule = state.SpawnCard(752, ZoneRef.Board, 0);
        var explicitBanish = state.SpawnCard(752, ZoneRef.Board, 0);
        var silenced = state.SpawnCard(751, ZoneRef.Board, 0);
        foreach (var e in new[] { effect, byRule, explicitBanish, silenced }) e.Keywords.Add(replacement);
        vm.StepUntilBlocked();
        var silenceScope = new VmScope { Controller = 0, Source = EntityRef.From(silenced) };
        vm.PushAbility(parser.ParseAbilities("on_play: silence $self").Single(), silenceScope);
        vm.StepUntilBlocked();
        state.DestroyEntity(effect);
        state.BanishEntity(explicitBanish);
        byRule.Life = 0;
        state.ProcessStateBasedActions();
        state.BanishEntity(silenced);
        vm.StepUntilBlocked();
        chk("相反离场替代只结算一次，状态战死保留既有离场规则，沉默清除替代",
            effect.Zone == ZoneRef.Cemetery && explicitBanish.Zone == ZoneRef.Cemetery && byRule.Zone == ZoneRef.Banished
            && silenced.Zone == ZoneRef.Banished && state.Players[1].Leader.Life == 13 && vm.Status == VmStatus.Completed,
            $"zones={effect.Zone}/{explicitBanish.Zone}/{byRule.Zone}/{silenced.Zone}");
    }

    private static void LegacyScriptCompatibility(Action<string, bool, string> chk)
    {
        var state = CoreState(2150, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var abilities = parser.ParseAbilities("""
            on_play:
                if (prop:DeckCount % 2) + 1 == 1:
                    draw (1 + ctr:combo)
                buff self:board<Follower> All where base_card_id==729 +1/+2
            """);
        string script = AstCanonicalPrinter.PrintAbilities(abilities);
        bool parseOk = parser.Errors.Count == 0 && script.Contains("by +1/+2");
        var again = parser.ParseAbilities(script);
        bool roundTrip = parser.Errors.Count == 0 && AstCanonicalPrinter.PrintAbilities(again) == script;

        var unit = CoreCard(729, "Base identity fixture", CardKind.Follower, 2, 3);
        var other = CoreCard(730, "Unmatched fixture", CardKind.Follower, 1, 2);
        state.RegisterCard(unit);
        state.RegisterCard(other);
        var matched = state.CreateEntity(730, ZoneRef.Board, 0);
        matched.OriginalDef = unit;
        var unmatched = state.CreateEntity(730, ZoneRef.Board, 0);
        for (int i = 0; i < 4; i++) state.CreateEntity(730, ZoneRef.Deck, 0);
        state.WriteCounter(0, state.Schema.Counter("combo"), 1);
        var scope = new VmScope { Controller = 0, Source = EntityRef.From(matched) };
        if (again.Count == 1) vm.PushBody(again[0].Body, scope);
        vm.StepUntilBlocked();
        chk("旧脚本的算术条件、抽牌表达式、卡号筛选和加成往返并结算", parseOk && roundTrip
            && state.Players[0].Hand.Count == 2 && matched.Attack == 2 && matched.Life == 4
            && unmatched.Attack == 1 && unmatched.Life == 2,
            $"roundTrip={roundTrip} hand={state.Players[0].Hand.Count} stats={matched.Attack}/{matched.Life}");

        var ward = state.CreateEntity(730, ZoneRef.Board, 1);
        ward.Keywords.Add(state.Schema.Keyword("ward"));
        var hiddenFromAttack = state.CreateEntity(730, ZoneRef.Board, 1);
        hiddenFromAttack.Keywords.Add(state.Schema.Keyword("not_be_attacked"));
        var combat = new CombatResolver(state, state.Schema);
        matched.EnteredTurn = 0;
        var leader = state.Players[1].Leader;
        bool blocked = !combat.CanAttack(matched, leader, out _);
        matched.Keywords.Add(state.Schema.Keyword("ignore_guard"));
        chk("旧关键词别名接入守护、攻击限制和免进化点规则", blocked && combat.CanAttack(matched, leader, out _)
            && !combat.CanAttack(matched, hiddenFromAttack, out _)
            && state.Schema.Keyword("can_evolve_without_ep") == state.Schema.Keyword("free_evolve"), "检查运行时攻击合法性");

        var lockAura = parser.ParseAbilities("aura: grant_keyword cannot_be_played to self:hand<Follower> All");
        state.RegisterCard(CoreCard(731, "Hand lock source fixture", CardKind.Amulet, 0, 0, lockAura));
        var auraSource = state.CreateEntity(731, ZoneRef.Board, 0);
        var handCard = state.Players[0].Hand.FirstOrDefault() ?? state.CreateEntity(730, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 4);
        bool cannotPlay = !turns.CanPlayCard(0, handCard, out _) && !turns.PlayCard(0, handCard, vm)
            && turns.EvaluateHandCardPresentation(0, handCard, true).Mode == TurnRunner.HandPlayMode.Unplayable;
        state.BanishEntity(auraSource);
        chk("场上光环限制手牌出牌，来源离场立即解除", cannotPlay && turns.CanPlayCard(0, handCard, out _), "覆盖检查、执行和提示");

        var shadow = state.Schema.Counter("shadow");
        state.WriteCounter(0, shadow, 13);
        state.WriteCounter(1, shadow, 2);
        var reset = parser.ParseAbilities("on_play: counter shadow on self:leader = 0");
        if (reset.Count == 1) vm.PushBody(reset[0].Body, scope);
        vm.StepUntilBlocked();
        chk("主战者目标上的墓场归零作用于对应玩家", parser.Errors.Count == 0 && state.ReadCounter(0, shadow) == 0
            && state.ReadCounter(1, shadow) == 2, $"shadow={state.ReadCounter(0, shadow)}/{state.ReadCounter(1, shadow)}");
    }

    private static void EvolutionPrintedStats(Action<string, bool, string> chk)
    {
        const int printed = 780;
        var state = CoreState(2151, out var turns, out var vm);
        var selfAttack = NumExpr.Prop(StatKey.Attack, TargetSpec.Self);
        var ability = new AbilityDef
        {
            Trigger = new TriggerSpec { Event = CoreEvent.OnEvolve, ManualEvolveOnly = true },
            Condition = new CompareExpr { Left = selfAttack, Right = NumExpr.Const(3), Op = CompareOp.Eq },
            Body = new EffectNode[] { new SelectTargetNode { Target = TargetSpec.ChooseInZone(ZoneRef.Board, ZoneScope.Opponent, 1) } },
        };
        state.RegisterCard(new CardDef { CardId = printed, Kind = CardKind.Follower, BaseAttack = 2, BaseLife = 5,
            EvolvedStats = new EvolutionStats(0, 11), Abilities = new[] { ability } });
        var follower = state.CreateEntity(printed, ZoneRef.Board, 0);
        state.CreateEntity(printed, ZoneRef.Board, 1);
        state.CreateEntity(printed, ZoneRef.Board, 1);
        follower.Attack += 3;
        follower.Life -= 1;
        var prompt = PreChoiceInspector.Inspect(state, follower, PlayerActionKind.Evolve, Array.Empty<IReadOnlyList<int>>()).Prompt;
        bool preview = prompt?.Candidates.Count == 2 && follower.Attack == 5 && follower.Life == 4 && !follower.IsEvolved;
        bool manuallyEvolved = turns.Evolve(0, follower, super: false, vm);
        chk("自定义普通进化身材与预选一致，保留增益与伤害",
            preview && manuallyEvolved && follower.IsEvolved && follower.Attack == 3 && follower.Life == 10
            && follower.MaxLife == 11 && vm.Pending?.Candidates.Count == 2,
            $"preview={preview} 身材={follower.Attack}/{follower.Life}/{follower.MaxLife}");

        var auto = CoreState(2152, out _, out var autoVm);
        var unchanged = new CardDef { CardId = 781, Kind = CardKind.Follower, BaseAttack = 1, BaseLife = 1,
            EvolvedStats = new EvolutionStats(1, 1), Abilities = new[] { ability } };
        var explicitSuper = new CardDef { CardId = 782, Kind = CardKind.Follower, BaseAttack = 2, BaseLife = 2,
            EvolvedStats = new EvolutionStats(1, 1), SuperEvolvedStats = new EvolutionStats(7, 5) };
        var original = CoreCard(783, "Default fixture", CardKind.Follower, 2, 3);
        foreach (var def in new[] { unchanged, explicitSuper, original }) auto.RegisterCard(def);
        RuntimeEntity EvolveWithEffect(int cardId, bool super)
        {
            var entity = auto.CreateEntity(cardId, ZoneRef.Board, 0);
            autoVm.PushBody(new EffectNode[] { new EvolveNode { Target = TargetSpec.Self, IsSuperEvolve = super } },
                new VmScope { Owner = ZoneScope.Self, Controller = 0, Source = EntityRef.From(entity) });
            autoVm.StepUntilBlocked();
            return entity;
        }
        var same = EvolveWithEffect(781, false);
        var super = EvolveWithEffect(782, true);
        var standard = EvolveWithEffect(783, false);
        var standardSuper = EvolveWithEffect(783, true);
        var mixed = EvolveWithEffect(781, true);
        chk("效果进化支持零加成和自定义超进化，缺省按各自卡池规则",
            same.IsEvolved && same.Attack == 1 && same.Life == 1 && super.IsSuperEvolved && super.Attack == 7 && super.Life == 5
            && standard.Attack == 4 && standard.Life == 5 && standardSuper.Attack == 5 && standardSuper.Life == 6
            && mixed.Attack == 4 && mixed.Life == 4 && autoVm.Pending == null,
            $"零加成={same.Attack}/{same.Life} 超进化={super.Attack}/{super.Life} 默认={standard.Attack}/{standard.Life}");

        var timed = CoreState(2153, out _, out var timedVm);
        timed.RegisterCard(explicitSuper);
        var timedFollower = timed.CreateEntity(782, ZoneRef.Board, 0);
        var timedScope = new VmScope { Owner = ZoneScope.Self, Controller = 0, Source = EntityRef.From(timedFollower) };
        timedVm.PushBody(new EffectNode[]
        {
            new ModifyStatsNode { Target = TargetSpec.Self, Op = StatModOp.Set, Attack = NumExpr.Const(4),
                Life = NumExpr.Const(4), Duration = DurationKind.ThisTurn },
            new EvolveNode { Target = TargetSpec.Self, IsSuperEvolve = true },
            new ModifyStatsNode { Target = TargetSpec.Self, Op = StatModOp.Set, Attack = NumExpr.Const(1),
                Duration = DurationKind.ThisTurn },
        }, timedScope);
        timedVm.StepUntilBlocked();
        bool changed = timedFollower.Attack == 1 && timedFollower.Life == 7;
        int expired = timed.ExpireTemporaryModifiers(0);
        chk("限时设定值到期后保留进化差值", changed && expired == 2 && timedFollower.IsSuperEvolved
            && timedFollower.Attack == 7 && timedFollower.Life == 5 && timedFollower.MaxLife == 5,
            $"expired={expired} 身材={timedFollower.Attack}/{timedFollower.Life}/{timedFollower.MaxLife}");
    }

    private static void CardsReturnedToDeck(Action<string, bool, string> chk)
    {
        bool CheckPool(bool reset, ZoneRef origin)
        {
            var state = CoreState(2154, out _, out var vm, new MatchRules { ResetCardsReturnedToDeck = reset });
            var spellboost = state.Schema.Counter("spellboost");
            var printed = state.Schema.Trait("fixture_printed");
            var runtime = state.Schema.Trait("fixture_runtime");
            state.RegisterCard(new CardDef { CardId = 785, Kind = CardKind.Follower, BaseCost = 4,
                BaseAttack = 2, BaseLife = 3, Traits = new[] { printed } });
            var card = state.CreateEntity(785, origin, 0);
            card.Cost = 1;
            card.Attack = 5;
            card.IsEvolved = true;
            card.AttacksThisTurn = 1;
            card.Traits.Add(runtime);
            card.Counters[spellboost] = 3;
            state.GrantAbility(card, new AbilityDef { Trigger = TriggerSpec.Of(CoreEvent.OnDestroy) });
            vm.PushBody(new EffectNode[] { new MoveZoneNode { Target = TargetSpec.Self, ToZone = ZoneRef.Deck } },
                new VmScope { Controller = 0, Source = EntityRef.From(card) });
            vm.StepUntilBlocked();
            state.DrawCards(0, 1);
            return card.Zone == ZoneRef.Hand && card.Traits.Contains(printed) && (reset
                ? card.Cost == 4 && card.Attack == 2 && !card.IsEvolved && !card.Traits.Contains(runtime)
                    && card.AttacksThisTurn == 0 && !card.Counters.ContainsKey(spellboost) && state.GrantedAbilities.All(a => a.e != card)
                : card.Cost == 1 && card.Attack == 5 && card.IsEvolved && card.Traits.Contains(runtime)
                    && card.AttacksThisTurn == 1 && card.Counters[spellboost] == 3 && state.GrantedAbilities.Any(a => a.e == card));
        }
        chk("返回牌库按卡池规则重置或保留状态", CheckPool(true, ZoneRef.Hand) && CheckPool(true, ZoneRef.Board)
            && CheckPool(false, ZoneRef.Hand) && CheckPool(false, ZoneRef.Board), "手牌和战场各走 VM 移区再抽回");
    }

    private static void Avarice(Action<string, bool, string> chk)
    {
        var state = CoreState(2155, out var turns, out var vm, new MatchRules { CardsDrawnPerTurn = 0, MaxHandSize = 3 });
        const int id = 786;
        state.RegisterCard(CoreCard(id, "Avarice fixture", CardKind.Follower, 1, 1));
        var parser = new AstCanonicalParser(state.Schema);
        var abilities = parser.ParseAbilities("on_play: if avarice: draw 1");
        var condition = abilities.SelectMany(a => a.Body).OfType<ConditionalNode>().FirstOrDefault()?.Condition;
        var eval = new VmEval(state);
        var scope = new VmScope { Controller = 0 };
        var counter = state.Schema.Counter("deck_cards_added_to_hand_this_turn");

        state.CreateEntity(id, ZoneRef.Deck, 0);
        state.DrawCards(0, 1);
        var returned = state.CreateEntity(id, ZoneRef.Board, 0);
        state.MoveEntity(returned, ZoneRef.Hand, 0);
        state.SpawnCard(id, ZoneRef.Hand, 0);
        bool one = state.ReadCounter(0, counter) == 1 && !eval.EvalBool(condition, scope);
        var searched = state.CreateEntity(id, ZoneRef.Deck, 0);
        int drawEvents = state.EventLog.Count(e => e.Kind == CoreEvent.OnDraw);
        state.MoveEntity(searched, ZoneRef.Hand, 0);
        bool active = searched.Zone == ZoneRef.Cemetery && state.ReadCounter(0, counter) == 2
            && condition != null && eval.EvalBool(condition, scope)
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnDraw) == drawEvents;
        state.CreateEntity(id, ZoneRef.Deck, 1);
        state.DrawCards(1, 1);
        bool independent = state.ReadCounter(1, counter) == 1;
        turns.StartTurn(1, vm);
        chk("渴望统计抽牌和检索，区分回手、衍生、爆牌和回合", parser.Errors.Count == 0 && one && active && independent
            && state.ReadCounter(0, counter) == 0 && state.ReadCounter(1, counter) == 0
            && AstCanonicalPrinter.PrintAbilities(abilities).Contains("if avarice"),
            $"one={one} active={active} independent={independent}");
    }

    private static void ZeroDamageCombatAndWrath(Action<string, bool, string> chk)
    {
        var rules = new MatchRules { AllowZeroDamageAttacks = true, ResolveZeroDamageEvents = true };
        var state = CoreState(2156, out _, out var vm, rules);
        var leader = state.Players[0].Leader;
        var wrath = state.Schema.Counter("wrath");
        state.WriteCounter(0, wrath, 6);
        leader.KeywordValues[state.Schema.Keyword("damage_cap")] = 0;
        vm.PushBody(new EffectNode[] { new DealDamageNode { Target = TargetSpec.Self, Amount = NumExpr.Const(1) } },
            new VmScope { Controller = 0, Source = EntityRef.From(leader) });
        vm.StepUntilBlocked();
        bool counted = leader.Life == 21 && state.ReadCounter(0, wrath) == 7
            && state.EventLog.Count(e => e.Kind == CoreEvent.OnDamaged && e.Amount == 0) == 1;
        var immune = state.Schema.Keyword("immune_damage");
        leader.Keywords.Add(immune);
        state.ApplyDamage(leader, 1, 0);
        leader.Keywords.Remove(immune);
        leader.Keywords.Add(state.Schema.Keyword("redirect_damage_to_enemy_leader"));
        state.ApplyDamage(leader, 1, 0);
        chk("归零的伤害推动狂乱，免疫与伤害转移分别处理", counted && state.ReadCounter(0, wrath) == 7
            && state.Players[1].Leader.Life == 20, $"wrath={state.ReadCounter(0, wrath)}");

        bool CheckCombat(MatchRules poolRules, bool allowed)
        {
            var st = CoreState(2157, out _, out var fightVm, poolRules);
            st.RegisterCard(CoreCard(787, "Bane fixture", CardKind.Follower, 0, 4));
            st.RegisterCard(CoreCard(788, "Blocker fixture", CardKind.Follower, 1, 4));
            var attacker = st.CreateEntity(787, ZoneRef.Board, 0);
            attacker.EnteredTurn = 0;
            attacker.Keywords.Add(st.Schema.Keyword("bane"));
            var defender = st.CreateEntity(788, ZoneRef.Board, 1);
            var combat = new CombatResolver(st, st.Schema);
            if (combat.CanAttack(attacker, defender, out _) != allowed) return false;
            if (!allowed) return true;
            combat.ExecuteCombat(attacker, defender, fightVm);
            return defender.Zone == ZoneRef.Cemetery && defender.Life == 4 && attacker.Life == 3;
        }
        chk("零攻随从按卡池规则发起交战，必杀按交战结算", CheckCombat(rules, true)
            && CheckCombat(MatchRules.CreateStandard(), false), "零点交战伤害，目标仍被必杀破坏");
    }

    private static void ReanimateTraitRule(Action<string, bool, string> chk)
    {
        bool CheckPool(bool grantsDeparted)
        {
            var st = CoreState(2158, out _, out var vm, new MatchRules { ReanimateGrantsDepartedTrait = grantsDeparted });
            var originalTrait = st.Schema.Trait("fixture_original");
            var departed = st.Schema.Trait("亡者");
            st.RegisterCard(new CardDef { CardId = 789, Kind = CardKind.Follower, BaseCost = 2, BaseLife = 2,
                Traits = new[] { originalTrait } });
            var dead = st.CreateEntity(789, ZoneRef.Board, 0);
            st.DestroyEntity(dead);
            var parser = new AstCanonicalParser(st.Schema);
            var ability = parser.ParseAbilities("on_play: reanimate(2) +departed").Single();
            vm.PushBody(ability.Body, new VmScope { Controller = 0 });
            vm.StepUntilBlocked();
            var summoned = st.Players[0].Board.SingleOrDefault();
            if (parser.Errors.Count > 0 || summoned?.Def.CardId != 789 || !summoned.Traits.Contains(originalTrait)
                || summoned.Traits.Contains(departed) != grantsDeparted
                || st.Players[0].EnteredThisMatch.Last().Traits.Contains(departed) != grantsDeparted) return false;

            var copy = new VmScope { Controller = 0, Source = EntityRef.From(summoned) };
            vm.PushBody(new EffectNode[] { new SpawnCardNode { SourceKind = CardSourceKind.CopyOfTarget,
                CopyFrom = TargetSpec.Self, AddDepartedTrait = true } }, copy);
            vm.StepUntilBlocked();
            return st.Players[0].Board.Count == 2 && st.Players[0].Board.Last().Traits.Contains(departed);
        }
        chk("亡者召还按卡池赋予亡者兵种，保留原兵种及显式赋予", CheckPool(false) && CheckPool(true), "检查实体和入场历史");
    }

    private static void ExtraTurns(Action<string, bool, string> chk)
    {
        var rules = new MatchRules
        {
            StartingHandSize = 0,
            FirstTurnDrawCountFirstPlayer = 1,
            FirstTurnDrawCountSecondPlayer = 2,
            EvolveUnlockTurnFirstPlayer = 2,
            EvolveUnlockTurnSecondPlayer = 2,
        };
        var st = new BattleState(seed: 2108, rules: rules);
        var match = new MatchRunner(st);
        var effect = new GrantExtraTurnNode { Count = NumExpr.Const(2) };
        var parser = new Lang.AstCanonicalParser(st.Schema);
        var abilities = parser.ParseAbilities(Lang.AstCanonicalPrinter.PrintEffectNode(effect));
        chk("额外回合 AST 往返", parser.Errors.Count == 0 && abilities.Count == 1
            && abilities[0].Body.SingleOrDefault() is GrantExtraTurnNode { Count.Value: 2 },
            string.Join(", ", parser.Errors));

        st.RegisterCard(CoreCard(680, "Fixture", CardKind.Follower, 2, 2));
        var deck = Enumerable.Repeat(680, 12).ToArray();
        match.Start(1, deck, deck);
        match.ConfirmMulligan();
        st.RegisterCard(CoreCard(681, "Extra turn fixture", CardKind.Spell, 0, 0, new[]
        {
            new AbilityDef { Trigger = TriggerSpec.Of(CoreEvent.OnPlay), Body = new[] { effect } },
        }));
        var spell = st.CreateEntity(681, ZoneRef.Hand, 1);
        var follower = st.CreateEntity(680, ZoneRef.Board, 1);
        var combat = new CombatResolver(st, st.Schema);
        bool wasSick = !combat.CanAttack(follower, st.Players[0].Leader, out _);
        bool played = match.PlayCard(spell);
        int pending = st.Players[1].PendingExtraTurns;
        int initialDeck = st.Players[1].Deck.Count;
        match.EndTurn();
        var snapshot = Net.FogOfWarSanitizer.BuildForViewer(st, match, 0, 0);
        chk("额外回合执行完整的回合开始流程", played && pending == 2 && match.ActivePlayer == 1
            && match.TurnNumber == 2 && st.ReadCounter(1, st.Schema.Counter("max_pp")) == 2
            && st.Players[1].Deck.Count == initialDeck - 1 && wasSick
            && st.Players[1].EpUnlocked && !st.Players[0].EpUnlocked
            && combat.CanAttack(follower, st.Players[0].Leader, out _),
            $"player={match.ActivePlayer} turn={match.TurnNumber} pending={pending}");
        chk("联机同步双方各自的额外回合进度", snapshot.TurnNumber == 1
            && snapshot.Players[0].ExtraTurnsStarted == 0 && snapshot.Players[1].ExtraTurnsStarted == 1,
            $"round={snapshot.TurnNumber} extras={snapshot.Players[0].ExtraTurnsStarted}/{snapshot.Players[1].ExtraTurnsStarted}");

        match.EndTurn();
        bool secondExtraTurn = match.ActivePlayer == 1 && match.TurnNumber == 3;
        match.EndTurn();
        chk("额外回合用完后恢复正常轮转", secondExtraTurn && match.ActivePlayer == 0
            && match.TurnNumber == 1 && st.Players[0].Deck.Count == deck.Length - 2,
            $"player={match.ActivePlayer} turn={match.TurnNumber} hand={st.Players[0].Hand.Count}");
    }

    private static void CombatDamageByLife(Action<string, bool, string> chk)
    {
        var st = CoreState(2109, out _, out var vm);
        var parser = new AstCanonicalParser(st.Schema);
        var card = parser.ParseCard("card 682 \"Combat fixture\" (Follower, atk=2, life=8):\n    keywords: [attack_by_life]");
        bool mapped = parser.Errors.Count == 0 && card?.InnateKeywords.Any(k => k.Name == "combat_damage_by_life") == true;
        st.RegisterCard(card ?? CoreCard(682, "Combat fixture", CardKind.Follower, 2, 8));
        var attacker = st.CreateEntity(682, ZoneRef.Board, 0);
        var defender = st.CreateEntity(682, ZoneRef.Board, 1);
        attacker.EnteredTurn = 0;
        attacker.Attack = 0;
        attacker.Life = 3;
        defender.Life = 5;
        var combat = new CombatResolver(st, st.Schema);
        bool legal = combat.CanAttack(attacker, defender, out _);
        combat.ExecuteCombat(attacker, defender, vm);
        chk("attack_by_life 按当前生命结算战斗伤害，受伤前计算反击", mapped && defender.Life == 2
            && attacker.Zone == ZoneRef.Cemetery && defender.Attack == 2 && legal,
            $"defender={defender.Attack}/{defender.Life} attacker={attacker.Zone}");
    }

    private static void RedirectLeaderDamage(Action<string, bool, string> chk)
    {
        var st = CoreState(2110, out _, out _);
        var keyword = st.Schema.Keyword("redirect_damage_to_enemy_leader");
        var aura = new AbilityDef
        {
            Trigger = new TriggerSpec { Event = CoreEvent.PassiveAura, DuringTurn = TurnOwnerScope.Self },
            Body = new EffectNode[]
            {
                new ModifyKeywordNode { Target = TargetSpec.SelfLeader, Op = KeywordOp.Grant, Keyword = keyword },
            },
        };
        st.RegisterCard(CoreCard(683, "Redirect fixture", CardKind.Follower, 2, 2, new[] { aura }));
        var source = st.CreateEntity(683, ZoneRef.Board, 0);
        var self = st.Players[0].Leader;
        var other = st.Players[1].Leader;
        var barrier = st.Schema.Keyword("barrier");
        other.Keywords.Add(barrier);
        st.ApplyDamage(self, 3, 0);
        bool blocked = self.Life == 21 && other.Life == 21 && !other.Keywords.Contains(barrier);
        st.ApplyDamage(self, 3, 0);
        var damage = st.EventLog.LastOrDefault(ev => ev.Kind == CoreEvent.OnDamaged);
        bool redirected = self.Life == 21 && other.Life == 18 && damage?.Subject?.EntityId == other.EntityId
            && st.ReadCounter(0, st.Schema.Counter("wrath")) == 0;
        st.ActivePlayer = 1;
        st.ApplyDamage(self, 2, 1);
        bool opposingTurn = self.Life == 19 && other.Life == 18;
        st.ActivePlayer = 0;
        st.BanishEntity(source);
        st.ApplyDamage(self, 1, 0);
        chk("主战者伤害改向尊重光环时点与实际受伤者的屏障", blocked && redirected && opposingTurn
            && self.Life == 18 && other.Life == 18,
            $"barrier={blocked} redirected={redirected} opposingTurn={opposingTurn} life={self.Life}/{other.Life}");
    }

    private static void WinMatchByEffect(Action<string, bool, string> chk)
    {
        var st = new BattleState(seed: 2111);
        var match = new MatchRunner(st);
        var effect = new WinMatchNode { Owner = ZoneScope.Opponent };
        var parser = new Lang.AstCanonicalParser(st.Schema);
        var abilities = parser.ParseAbilities(Lang.AstCanonicalPrinter.PrintEffectNode(effect));
        bool roundTrip = parser.Errors.Count == 0 && abilities.Single().Body.Single() is WinMatchNode { Owner: ZoneScope.Opponent };
        st.RegisterCard(CoreCard(684, "Deck fixture", CardKind.Follower, 2, 2));
        var deck = Enumerable.Repeat(684, 12).ToArray();
        match.Start(1, deck, deck);
        match.ConfirmMulligan();
        st.RegisterCard(CoreCard(685, "Win match fixture", CardKind.Spell, 0, 0, new[]
        {
            new AbilityDef
            {
                Trigger = TriggerSpec.Of(CoreEvent.OnPlay),
                Body = new EffectNode[]
                {
                    effect,
                    new DealDamageNode { Target = TargetSpec.OpponentLeader, Amount = NumExpr.Const(20) },
                },
            },
        }));
        bool played = match.PlayCard(st.CreateEntity(685, ZoneRef.Hand, 1));
        chk("效果判胜立即结束对局并丢弃后续效果", roundTrip && played && match.Phase == MatchPhase.Finished
            && match.Winner() == 0 && st.Players[0].Leader.Life == 20,
            $"phase={match.Phase} winner={match.Winner()} life={st.Players[0].Leader.Life}");
    }

    private static void SummonSickness(Action<string, bool, string> chk)
    {
        var st = CoreState(2100, out _, out _);
        st.RegisterCard(CoreCard(100, "Plain", CardKind.Follower, 2, 2));
        st.RegisterCard(CoreCard(101, "Stormer", CardKind.Follower, 2, 2));
        st.RegisterCard(CoreCard(102, "Rusher", CardKind.Follower, 2, 2));
        var cr = new CombatResolver(st, st.Schema);

        // Summon 路径（不是 PlayCard）：SpawnCard 造出来的实体走 PlaceInZone 盖章。
        var plain = st.SpawnCard(100, ZoneRef.Board, 0);
        var enemyFollower = st.SpawnCard(100, ZoneRef.Board, 1);
        chk("core-1a 能力召唤的随从带上 EnteredTurn",
            plain.EnteredTurn == st.TurnNumber,
            "TurnNumber=" + st.TurnNumber + " EnteredTurn=" + plain.EnteredTurn);

        bool toLeader = cr.CanAttack(plain, st.Players[1].Leader, out var rLeader);
        chk("core-1b 召唤当回合不能攻击主战者", !toLeader, "reason=" + rLeader);

        bool toFollower = cr.CanAttack(plain, enemyFollower, out var rFollower);
        chk("core-1c 召唤当回合也不能攻击随从", !toFollower, "reason=" + rFollower);

        // 下一回合：TurnNumber 前进一轮后，同一张随从应当恢复攻击权。
        st.TurnNumber++;
        bool nextRound = cr.CanAttack(plain, st.Players[1].Leader, out var rNext);
        chk("core-1d 下一回合可以攻击主战者", nextRound, "reason=" + rNext);

        // 反向：上一回合入场的随从不能被误判成召唤失调。
        var storm = st.SpawnCard(101, ZoneRef.Board, 0);
        storm.Keywords.Add(st.Schema.Keyword("storm"));
        bool stormLeader = cr.CanAttack(storm, st.Players[1].Leader, out var rStorm);
        chk("core-1e 疾走随从召唤当回合可以攻击主战者", stormLeader, "reason=" + rStorm);

        var rush = st.SpawnCard(102, ZoneRef.Board, 0);
        rush.Keywords.Add(st.Schema.Keyword("rush"));
        bool rushFollower = cr.CanAttack(rush, enemyFollower, out var rRushF);
        bool rushLeader = cr.CanAttack(rush, st.Players[1].Leader, out var rRushL);
        chk("core-1f 突进随从当回合能打随从、不能打主战者",
            rushFollower && !rushLeader,
            "打随从=" + rushFollower + " 打主战者=" + rushLeader + " reason=" + rRushL);
    }

    // ---------- 2 护符不会被 SBA 秒杀 ----------

    private static void AmuletSurvivesStateBasedActions(Action<string, bool, string> chk)
    {
        {
            var st = CoreState(2200, out _, out _);
            st.RegisterCard(CoreCard(200, "Plain Amulet", CardKind.Amulet, 0, 0));
            var amulet = st.SpawnCard(200, ZoneRef.Board, 0);
            int destroyed = st.ProcessStateBasedActions();
            chk("core-2a 普通护符不会被状态结算破坏",
                amulet.Zone == ZoneRef.Board && destroyed == 0,
                "zone=" + amulet.Zone + " destroyed=" + destroyed);
        }

        {
            // 土之印层数归 0 仍然破坏（既有规则不得退化）。
            var st = CoreState(2201, out _, out _);
            CoreRegisterSigil(st);
            st.WriteCounter(0, st.Schema.Counter("earth_sigil"), 2);
            var sigil = st.FindEarthSigil(0);
            bool alive = sigil != null && sigil.Zone == ZoneRef.Board;
            st.WriteCounter(0, st.Schema.Counter("earth_sigil"), 0);
            chk("core-2b 土之印层数归 0 仍然破坏",
                alive && sigil.Zone == ZoneRef.Cemetery,
                "归零前在场=" + alive + " 归零后 zone=" + (sigil?.Zone.ToString() ?? "null"));
        }

        {
            // 土之印 / Clue 仍然免能力破坏（R-6.2）。
            var st = CoreState(2202, out _, out _);
            CoreRegisterSigil(st);
            st.WriteCounter(0, st.Schema.Counter("earth_sigil"), 2);
            var sigil = st.FindEarthSigil(0);
            st.DestroyEntity(sigil);
            chk("core-2c 土之印仍然免能力破坏",
                sigil != null && sigil.Zone == ZoneRef.Board,
                "zone=" + (sigil?.Zone.ToString() ?? "null"));
        }

        {
            // Countdown 归 0 仍然破坏。
            var st = CoreState(2203, out var tr, out var vm);
            var cdKey = st.Schema.Counter("countdown");
            st.RegisterCard(new CardDef
            {
                CardId = 201, Name = "Countdown Amulet", Kind = CardKind.Amulet, BaseCost = 1,
                Abilities = new[]
                {
                    new AbilityDef
                    {
                        Trigger = new TriggerSpec { Event = CoreEvent.PassiveAura },
                        Condition = BoolExpr.True,
                        Costs = new[] { new CostSpec
                        {
                            Kind = CostKind.Countdown, Amount = NumExpr.Const(1), Label = "countdown",
                        } },
                        Body = Array.Empty<EffectNode>(),
                    },
                },
            });
            var amulet = st.SpawnCard(201, ZoneRef.Board, 0);
            bool hadCountdown = amulet.Counters.TryGetValue(cdKey, out var cd) && cd == 1;
            tr.StartTurn(0, vm);
            chk("core-2d 吟唱归 0 仍然破坏",
                hadCountdown && amulet.Zone == ZoneRef.Cemetery,
                "初始吟唱=" + (hadCountdown ? "1" : "缺") + " zone=" + amulet.Zone);
        }

        {
            // 超进化随从的生命归零仍要破坏：SBA 是「已经死了」的收尾，
            // 不受 DestroyEntity 的超进化免破坏拦截。
            var st = CoreState(2204, out _, out _);
            st.RegisterCard(CoreCard(202, "Evolved", CardKind.Follower, 3, 3));
            var follower = st.SpawnCard(202, ZoneRef.Board, 0);
            follower.IsSuperEvolved = true;
            follower.Life = 0;
            st.ProcessStateBasedActions();
            chk("core-2e 超进化随从生命归零仍被状态结算破坏",
                follower.Zone == ZoneRef.Cemetery,
                "zone=" + follower.Zone);
        }
    }

    // ---------- 3 触发主体代词 ----------

    private static void TriggerSubjectSlots(Action<string, bool, string> chk)
    {
        var comp = new EnglishCompiler(CoreLexicon());

        {
            // "give it +1/+1" 的 it 必须指向刚进场的那一张，不是监听者自己。
            var st = CoreState(2300, out var tr, out var vm);
            var r = comp.Compile("Whenever an allied follower enters the field, give it +1/+1.");
            st.RegisterCard(CoreCard(300, "Watcher", CardKind.Follower, 1, 1, r.Abilities));
            st.RegisterCard(CoreCard(301, "Small", CardKind.Follower, 1, 1));
            var watcher = st.SpawnCard(300, ZoneRef.Board, 0);
            st.WriteCounter(0, st.Schema.Counter("pp"), 10);
            var played = st.SpawnCard(301, ZoneRef.Hand, 0);
            st.ClearEvents();
            // 布置阶段造的 watcher 入场也会发 OnEnterField；
            // 那不是本用例要测的事件，先丢掉待机触发再开始。
            vm.DropPendingTriggers();
            tr.PlayCard(0, played, vm);
            chk("core-3a 进场触发的 it 指向事件主体",
                played.Attack == 2 && played.Life == 2 && watcher.Attack == 1,
                "进场=" + played.Attack + "/" + played.Life + " 监听者=" + watcher.Attack + "/" + watcher.Life);
        }

        {
            // $self：只有受到伤害的那一张自己涨，旁观者不动。
            var st = CoreState(2301, out _, out var vm);
            var r = comp.Compile("Whenever this follower takes damage, give this follower +1/+0.");
            st.RegisterCard(CoreCard(310, "Watched", CardKind.Follower, 2, 5, r.Abilities));
            st.RegisterCard(CoreCard(311, "Bystander", CardKind.Follower, 2, 5));
            var watched = st.SpawnCard(310, ZoneRef.Board, 0);
            var bystander = st.SpawnCard(311, ZoneRef.Board, 0);
            st.ClearEvents();
            st.ApplyDamage(watched, 2, 1);
            vm.StepUntilBlocked();
            chk("core-3b 受伤触发只加受伤害的那张自己",
                watched.Attack == 3 && bystander.Attack == 2,
                "受伤者=" + watched.Attack + "/" + watched.Life + " 旁观者=" + bystander.Attack + "/" + bystander.Life);
        }

        {
            // $trigger 不能被泛化成「所有场景都用事件主体」：
            // "Whenever this follower attacks" 里的 this follower 必须仍是本卡。
            var st = CoreState(2302, out _, out var vm);
            var r = comp.Compile("Whenever this follower attacks, give this follower +1/+0.");
            st.RegisterCard(CoreCard(320, "Attacker", CardKind.Follower, 2, 5, r.Abilities));
            st.RegisterCard(CoreCard(321, "Other", CardKind.Follower, 2, 5));
            var attacker = st.SpawnCard(320, ZoneRef.Board, 0);
            var other = st.SpawnCard(321, ZoneRef.Board, 0);
            var defender = st.SpawnCard(321, ZoneRef.Board, 1);
            attacker.EnteredTurn = 0;
            other.EnteredTurn = 0;
            defender.EnteredTurn = 0;
            st.ClearEvents();
            new CombatResolver(st, st.Schema).ExecuteCombat(attacker, defender, vm);
            chk("core-3c 攻击时触发的 this follower 仍指本卡",
                attacker.Attack == 3 && other.Attack == 2,
                "攻击者=" + attacker.Attack + " 旁观者=" + other.Attack);
        }
    }

    // ---------- 4 Halve 的目标 ----------

    private static void HalveDefenseTargets(Action<string, bool, string> chk)
    {
        var comp = new EnglishCompiler(CoreLexicon());

        {
            var st = CoreState(2400, out _, out var vm);
            var r = comp.Compile("Fanfare: Halve your leader's defense.");
            st.RegisterCard(CoreCard(400, "Halver", CardKind.Follower, 1, 1, r.Abilities));
            st.WriteCounter(0, st.Schema.Counter("pp"), 10);
            var me = st.SpawnCard(400, ZoneRef.Hand, 0);
            new TurnRunner(st, st.Schema).PlayCard(0, me, vm);
            chk("core-4a Halve your leader's defense（21→11）",
                st.Players[0].Leader.Life == 11 && st.Players[1].Leader.Life == 21,
                "我方=" + st.Players[0].Leader.Life + " 敌方=" + st.Players[1].Leader.Life);
        }

        {
            var st = CoreState(2401, out _, out var vm);
            var r = comp.Compile("Fanfare: Halve an enemy follower's defense.");
            st.RegisterCard(CoreCard(401, "Enemy", CardKind.Follower, 5, 5));
            st.RegisterCard(CoreCard(402, "Halver", CardKind.Follower, 1, 1, r.Abilities));
            var enemy = st.SpawnCard(401, ZoneRef.Board, 1);
            st.WriteCounter(0, st.Schema.Counter("pp"), 10);
            var me = st.SpawnCard(402, ZoneRef.Hand, 0);
            new TurnRunner(st, st.Schema).PlayCard(0, me, vm);
            // 5 → 3：奇数向上取整。
            chk("core-4b Halve an enemy follower's defense（5→3，向上取整）",
                enemy.Life == 3 && enemy.Zone == ZoneRef.Board,
                "life=" + enemy.Life + " zone=" + enemy.Zone);
        }

        {
            // 主战者目标同样生效，且不误伤对方。
            var st = CoreState(2402, out _, out var vm);
            var r = comp.Compile("Fanfare: Halve the enemy leader's defense.");
            st.RegisterCard(CoreCard(403, "Halver", CardKind.Follower, 1, 1, r.Abilities));
            st.WriteCounter(0, st.Schema.Counter("pp"), 10);
            var me = st.SpawnCard(403, ZoneRef.Hand, 0);
            new TurnRunner(st, st.Schema).PlayCard(0, me, vm);
            chk("core-4c Halve the enemy leader's defense（21→11）",
                st.Players[1].Leader.Life == 11 && st.Players[0].Leader.Life == 21,
                "敌方=" + st.Players[1].Leader.Life + " 我方=" + st.Players[0].Leader.Life);
        }
    }

    private static void DeckParityAndLeaderLife(Action<string, bool, string> chk)
    {
        var state = CoreState(2500, out _, out var vm);
        var scope = new VmScope { Controller = 0 };
        var deckCount = NumExpr.CountOf(TargetSpec.InZone(ZoneRef.Deck));
        var evenDeck = new CompareExpr
        {
            Left = new NumExpr { Op = NumOp.Arith, Arith = ArithOp.Mod, Args = new[] { deckCount, NumExpr.Const(2) } },
            Op = CompareOp.Eq,
            Right = NumExpr.Const(0),
        };
        var lowLife = new CompareExpr
        {
            Left = NumExpr.Prop(StatKey.Life, TargetSpec.SelfLeader),
            Op = CompareOp.Le,
            Right = NumExpr.Const(10),
        };

        var filler = CoreCard(500, "Deck filler", CardKind.Spell, 0, 0);
        state.RegisterCard(filler);
        state.CreateEntity(filler.CardId, ZoneRef.Deck, 0);
        state.CreateEntity(filler.CardId, ZoneRef.Deck, 0);
        state.CreateEntity(filler.CardId, ZoneRef.Deck, 1);
        var pp = state.Schema.Counter("pp");
        state.WriteCounter(0, pp, 1);
        bool even = vm.Eval.EvalBool(evenDeck, scope);
        state.CreateEntity(filler.CardId, ZoneRef.Deck, 1);
        bool afterEnemyDeckChanged = vm.Eval.EvalBool(evenDeck, scope);
        state.DrawCards(0, 1);
        state.WriteCounter(0, pp, 2);
        bool odd = vm.Eval.EvalBool(evenDeck, scope);
        chk("core-5a 牌库奇偶取决于己方牌库，抽牌后重算", even && afterEnemyDeckChanged && !odd,
            $"两张={even} 敌方牌库变化后={afterEnemyDeckChanged} 一张={odd}");

        var leader = state.Players[0].Leader;
        state.Players[1].Leader.Life = 5;
        leader.Life = 11;
        bool above = vm.Eval.EvalBool(lowLife, scope);
        leader.Life = 10;
        bool at = vm.Eval.EvalBool(lowLife, scope);
        leader.Life = 11;
        bool restored = vm.Eval.EvalBool(lowLife, scope);
        chk("core-5b 生命阈值读取己方主战者当前生命", !above && at && !restored, $"11={above} 10={at} 回复后={restored}");
    }

    private static void ChooseFollowerOrLeader(Action<string, bool, string> chk)
    {
        var state = CoreState(2501, out var turn, out var vm);
        var effect = new AbilityDef
        {
            Trigger = TriggerSpec.Of(CoreEvent.OnPlay),
            Body = new EffectNode[]
            {
                new SelectTargetNode
                {
                    Target = new TargetSpec { Zone = ZoneRef.Board, Owner = ZoneScope.Opponent, IncludeLeader = true, Mode = SelectMode.Choose },
                },
                new DealDamageNode { Target = TargetSpec.Previous, Amount = NumExpr.Const(1) },
            },
        };
        var spell = CoreCard(501, "Choice probe", CardKind.Spell, 0, 0, new[] { effect });
        var follower = CoreCard(502, "Choice target", CardKind.Follower, 2, 3);
        var amulet = CoreCard(503, "Choice decoy", CardKind.Amulet, 0, 0);
        foreach (var card in new[] { spell, follower, amulet }) state.RegisterCard(card);
        var enemyFollower = state.SpawnCard(follower.CardId, ZoneRef.Board, 1);
        var hidden = state.SpawnCard(follower.CardId, ZoneRef.Board, 1);
        hidden.Keywords.Add(state.Schema.Keyword("ambush"));
        state.SpawnCard(follower.CardId, ZoneRef.Board, 0);
        state.SpawnCard(amulet.CardId, ZoneRef.Board, 1);
        var enemyLeader = state.Players[1].Leader;
        var hand = state.CreateEntity(spell.CardId, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 1);

        bool played = turn.PlayCard(0, hand, vm);
        var choice = vm.Pending;
        bool candidatesMatch = choice != null && choice.Candidates.Count == 2
            && choice.Candidates.Contains(enemyFollower.EntityId) && choice.Candidates.Contains(enemyLeader.EntityId);
        if (candidatesMatch)
        {
            vm.SubmitChoice(choice.ChoiceId, new[] { enemyLeader.EntityId });
            vm.StepUntilBlocked();
        }
        chk("core-5c 混合目标单选保留可选随从与敌方主战者", played && candidatesMatch
            && enemyLeader.Life == 20 && enemyFollower.Life == 3,
            $"候选数={choice?.Candidates.Count ?? 0} 敌方生命={enemyLeader.Life} 随从生命={enemyFollower.Life}");
    }

    // ---------- 公共设施 ----------

    private static BattleState CoreState(int seed, out TurnRunner tr, out CardVm vm, MatchRules rules = null)
    {
        var st = new BattleState(seed: seed, rules: rules);
        tr = new TurnRunner(st, st.Schema);
        vm = new CardVm(st);
        CardVm.Schema = st.Schema;
        st.RegisterCard(new CardDef { CardId = 99, Name = "L", Kind = CardKind.Leader, BaseLife = 21 });
        var l0 = st.CreateEntity(99, ZoneRef.Leader, 0);
        var l1 = st.CreateEntity(99, ZoneRef.Leader, 1);
        l0.Life = 21; l0.MaxLife = 21;
        l1.Life = 21; l1.MaxLife = 21;
        st.Players[0].Leader = l0;
        st.Players[1].Leader = l1;
        st.ActivePlayer = 0;
        st.TurnNumber = 5;
        vm.CurrentTurnOwner = 0;
        return st;
    }

    private static CardDef CoreCard(int id, string name, CardKind kind, int atk, int life,
                                    IReadOnlyList<AbilityDef> abilities = null)
        => new CardDef
        {
            CardId = id, Name = name, Kind = kind,
            BaseAttack = atk, BaseLife = life, BaseCost = 1,
            // CreateEntity 会遍历 Def.Abilities，null 会直接炸；无能力的卡给空数组。
            Abilities = abilities ?? Array.Empty<AbilityDef>(),
        };

    private static void CoreRegisterSigil(BattleState st)
        => st.RegisterCard(new CardDef
        {
            CardId = BattleState.MagicSedimentCardId, Name = "Magic Sediment",
            Kind = CardKind.Amulet, BaseCost = 1,
        });

    private static Lexicon CoreLexicon()
    {
        var lex = new Lexicon();
        foreach (var kw in new[] { "ward", "rush", "storm", "bane", "drain", "ambush", "aura", "intimidate", "barrier" })
            lex.AddKeyword(kw);
        lex.Build();
        return lex;
    }
}
