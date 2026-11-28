using System;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Lang;

namespace ShadowverseFan.KernelV3.Vm;

public static partial class Regress
{
    private static void Sv1GapFixes(Action<string, bool, string> check)
    {
        G01_AuraConditionalOverflow(check);
        G02_OnAddToDeck(check);
        G03_OnCountdownChange(check);
        G04_OnReanimate(check);
        G05_TakenCapPreCapDamage(check);
        G06_DrawCreatedFilter(check);
        G07_PlayedHistoryAndOtherSelf(check);
        G07b_GillOwnTurnLastWords(check);
        G08_LastLifeBeforeDestruction(check);
        G09_SplitEntityCounter(check);
        G10_LastHealedAmount(check);
        G11_EvolveUnlocked(check);
        G12_BuffedUnitState(check);
        G13_SharesTraitWithDiscarded(check);
        G14_TurnDamageAndCounters(check);
        G15_CardAngleBracketAndMemoryWorld(check);
        G16_SlaughterDemonAccelerateCostReduction(check);
        G17_ResonanceCountAndMagnaZero(check);
        G18_DovHandTriggers(check);
        G19_EopSuppressInvokeAndShion(check);
        G20_EopHozumiDynamicDistinctCostAndDiscover(check);
        G21_CdbBounceCounters(check);
        G22_CdbReanimateThisTurnAndDrawTo(check);
        G23_EaaLootFusedAndPlayedLastOwnTurn(check);
        G24_EaaTransformCountWimaelAndDeckRule(check);
        G25_HorHasNecromancyAndHasEarthRite(check);
        G26_DamageModifierChargesMaxIncomingAndUniqueGrant(check);
        G27_CombatEventsAndReanimateOptions(check);
        G28_SpellboostFillForEachAndSplitOrder(check);
        G29_UnitStatesHistoriesAndMatchCounters(check);
        G30_FusedMaterialHealGroupAndInvokeFanfare(check);
        G31_ScratchAndCnlFullLosslessParity(check);
        G32_Sv2GapsSuperEvolveUnlockedOnBuffAndOnInvoke(check);
        G33_SpellboostHandOnlyAndAdherentOfElimination(check);
    }

    private static void G01_AuraConditionalOverflow(Action<string, bool, string> check)
    {
        var state = CoreState(2401, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var rider = parser.ParseCard("""
            card 9101 "龙骑兵测试" (Follower, clan=龙, cost=2, atk=2, life=2):
                aura:
                    if overflow:
                        buff $self +2/+0
            """);
        var guard = parser.ParseCard("""
            card 9102 "飞龙测试" (Follower, clan=龙, cost=3, atk=2, life=3):
                aura:
                    if overflow:
                        grant_keyword ward to $self
            """);
        var ramp = parser.ParseCard("""
            card 9103 "启示测试" (Spell, clan=龙, cost=2):
                on_play:
                    counter max_pp by 1
            """);
        state.RegisterCard(rider);
        state.RegisterCard(guard);
        state.RegisterCard(ramp);

        state.WriteCounter(0, state.Schema.Counter("max_pp"), 6);
        state.WriteCounter(0, state.Schema.Counter("pp"), 6);
        var eRider = state.CreateEntity(9101, ZoneRef.Board, 0);
        var eGuard = state.CreateEntity(9102, ZoneRef.Board, 0);
        state.ProcessStateBasedActions();
        var ward = state.Schema.Keyword("ward");
        bool before = eRider.Attack == 2 && !state.HasEffectiveKeyword(eGuard, ward);

        // 回合中途跳费到 7：立刻触发觉醒光环，无需等到下回合
        var spell = state.CreateEntity(9103, ZoneRef.Hand, 0);
        turns.PlayCard(0, spell, vm);
        bool after = eRider.Attack == 4 && state.HasEffectiveKeyword(eGuard, ward);

        check("G01 aura 条件块在回合中途觉醒时立刻生效",
            parser.Errors.Count == 0 && before && after,
            $"errs={parser.Errors.Count} before={before} after={after} atk={eRider.Attack} ward={state.HasEffectiveKeyword(eGuard, ward)}");
    }

    private static void G02_OnAddToDeck(Action<string, bool, string> check)
    {
        var state = CoreState(2402, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var watcher = parser.ParseCard("""
            card 9104 "实验体测试" (Follower, clan=复仇者, cost=5, atk=3, life=6):
                on_add_to_deck on(self:deck<Card> All):
                    buff $self +1/+0
            """);
        var adder = parser.ParseCard("""
            card 9105 "加牌库法术" (Spell, clan=复仇者, cost=1):
                on_play:
                    spawn 2 #9106 to Deck
            """);
        var distractor = CoreCard(9106, "衍生物", CardKind.Follower, 1, 1);
        state.RegisterCard(watcher);
        state.RegisterCard(adder);
        state.RegisterCard(distractor);

        state.TurnNumber = 2;
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        var eWatch = state.CreateEntity(9104, ZoneRef.Board, 0);
        // 干扰项：普通随从入场绝不触发 on_add_to_deck
        state.SpawnCard(9106, ZoneRef.Board, 0);
        vm.StepUntilBlocked();
        bool noFalseFire = eWatch.Attack == 3;

        // 真正往牌堆加 2 张卡 → +2/+0
        var s = state.CreateEntity(9105, ZoneRef.Hand, 0);
        turns.PlayCard(0, s, vm);
        bool firedTwice = eWatch.Attack == 5;

        check("G02 on_add_to_deck 仅在加入牌堆时触发、随从入场不误触",
            parser.Errors.Count == 0 && noFalseFire && firedTwice,
            $"errs={parser.Errors.Count} noFalse={noFalseFire} atk={eWatch.Attack}");
    }

    private static void G03_OnCountdownChange(Action<string, bool, string> check)
    {
        var state = CoreState(2403, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var pilgrim = parser.ParseCard("""
            card 9107 "巡礼之道测试" (Amulet, clan=主教, cost=2):
                countdown(5)
                on_countdown_change on($self):
                    if event_amount < 0 and event_secondary_amount == 1:
                        summon 1 #9108
            """);
        var falcon = CoreCard(9108, "圣隼测试", CardKind.Follower, 2, 1);
        var accel = parser.ParseCard("""
            card 9109 "教义加速测试" (Spell, clan=主教, cost=1):
                on_play:
                    advance_countdown self:board<Amulet> All by 2
            """);
        state.RegisterCard(pilgrim);
        state.RegisterCard(falcon);
        state.RegisterCard(accel);

        state.CreateEntity(9108, ZoneRef.Deck, 0);
        var ePilgrim = state.CreateEntity(9107, ZoneRef.Board, 0);
        // 回合自然倒数（SecondaryAmount=0）：不应召唤圣隼
        turns.StartTurn(0, vm);
        bool naturalNoSummon = state.Players[0].Board.Count(e => e.Def?.CardId == 9108) == 0;

        // 能力减少倒数（SecondaryAmount=1）：应召唤 1 个圣隼
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        var spell = state.CreateEntity(9109, ZoneRef.Hand, 0);
        turns.PlayCard(0, spell, vm);
        bool abilitySummoned = state.Players[0].Board.Count(e => e.Def?.CardId == 9108) == 1
            && ePilgrim.Counters[state.Schema.Counter("countdown")] == 2;

        check("G03 on_countdown_change 区分回合自然倒数与能力减倒数",
            parser.Errors.Count == 0 && naturalNoSummon && abilitySummoned,
            $"errs={parser.Errors.Count} natNo={naturalNoSummon} abilSum={abilitySummoned}");
    }

    private static void G04_OnReanimate(Action<string, bool, string> check)
    {
        var state = CoreState(2404, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var path = parser.ParseCard("""
            card 9110 "入魂道测试" (Amulet, clan=死灵术士, cost=7):
                on_reanimate turn=Self on(self:board<Follower> All):
                    pay shadow(4):
                        grant_keyword storm to $trigger
            """);
        var reanSpell = parser.ParseCard("""
            card 9111 "亡者召还法术" (Spell, clan=死灵术士, cost=2):
                on_play:
                    reanimate(5)
            """);
        var deadGuy = parser.ParseCard("card 9112 \"墓地随从\" (Follower, cost=3, atk=3, life=3):");
        var normalGuy = parser.ParseCard("card 9113 \"普通入场随从\" (Follower, cost=2, atk=2, life=2):");
        state.RegisterCard(path);
        state.RegisterCard(reanSpell);
        state.RegisterCard(deadGuy);
        state.RegisterCard(normalGuy);

        state.ActivePlayer = 0;
        vm.CurrentTurnOwner = 0;
        state.WriteCounter(0, state.Schema.Counter("shadow"), 6);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        state.CreateEntity(9110, ZoneRef.Board, 0);

        // 先放一个进墓地的随从
        var corpse = state.CreateEntity(9112, ZoneRef.Board, 0);
        state.DestroyEntity(corpse);
        vm.StepUntilBlocked();

        // 干扰项：普通召唤随从不触发 on_reanimate、不耗墓场、不得疾驰
        var storm = state.Schema.Keyword("storm");
        var normal = state.SpawnCard(9113, ZoneRef.Board, 0);
        vm.StepUntilBlocked();
        bool normalIgnored = !state.HasEffectiveKeyword(normal, storm)
            && state.ReadCounter(0, state.Schema.Counter("shadow")) == 7;

        // 亡者召还入场：扣 4 墓场并获得疾驰
        var sp = state.CreateEntity(9111, ZoneRef.Hand, 0);
        turns.PlayCard(0, sp, vm);
        var revived = state.Players[0].Board.FirstOrDefault(e => e.Def?.CardId == 9112);
        bool reanimatedGotStorm = revived != null && state.HasEffectiveKeyword(revived, storm)
            && state.ReadCounter(0, state.Schema.Counter("shadow")) == 4; // 7 + 1(spell) - 4

        check("G04 on_reanimate 仅对亡者召还入场触发、普通入场不误触",
            parser.Errors.Count == 0 && normalIgnored && reanimatedGotStorm,
            $"errs={parser.Errors.Count} normIgn={normalIgnored} revStorm={reanimatedGotStorm} shadow={state.ReadCounter(0, state.Schema.Counter("shadow"))}");
    }

    private static void G05_TakenCapPreCapDamage(Action<string, bool, string> check)
    {
        var rules = new MatchRules { ResolveZeroDamageEvents = true };
        var state = CoreState(2405, out var turns, out var vm, rules);
        var parser = new AstCanonicalParser(state.Schema);
        var mask = parser.ParseCard("""
            card 9114 "疫病假面测试" (Amulet, clan=吸血鬼, cost=2):
                countdown(5)
                aura:
                    damage_modifier TakenCap amount=0 mask=All reduce on self:leader
                on_damaged on(self:leader):
                    if event_secondary_amount > 0:
                        advance_countdown $self by event_secondary_amount
            """);
        state.RegisterCard(mask);

        var eMask = state.CreateEntity(9114, ZoneRef.Board, 0);
        var combat = new CombatResolver(state, state.Schema);
        var cdKey = state.Schema.Counter("countdown");
        int startHp = state.Players[0].Leader.Life;

        // 打主战者 3 点：被免伤为 0，假面倒数 5 → 2
        combat.ApplyDamage(state.Players[0].Leader, 3, 1, vm);
        vm.StepUntilBlocked();
        bool afterThree = state.Players[0].Leader.Life == startHp
            && eMask.Zone == ZoneRef.Board
            && eMask.Counters[cdKey] == 2;

        // 再打 2 点：仍免伤，假面倒数 2 → 0 并被破坏
        combat.ApplyDamage(state.Players[0].Leader, 2, 1, vm);
        vm.StepUntilBlocked();
        bool afterTwo = state.Players[0].Leader.Life == startHp && eMask.Zone == ZoneRef.Cemetery;

        check("G05 疫病假面免伤同时按原始伤害量减少倒数并归零破坏",
            parser.Errors.Count == 0 && afterThree && afterTwo,
            $"errs={parser.Errors.Count} after3={afterThree} after2={afterTwo} leaderHp={state.Players[0].Leader.Life} maskZone={eMask.Zone}");
    }

    private static void G06_DrawCreatedFilter(Action<string, bool, string> check)
    {
        var state = CoreState(2406, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var cat = parser.ParseCard("""
            card 9115 "幻影猫测试" (Follower, clan=吸血鬼, cost=6, atk=5, life=5):
                fanfare:
                    draw 2
                    deal (count($created where has clan 中立) * 2) damage to opponent:leader
            """);
        var neutral = parser.ParseCard("card 9116 \"中立卡\" (Follower, clan=中立, cost=1, atk=1, life=1):");
        var blood = parser.ParseCard("card 9117 \"血族卡\" (Follower, clan=吸血鬼, cost=1, atk=1, life=1):");
        state.RegisterCard(cat);
        state.RegisterCard(neutral);
        state.RegisterCard(blood);

        // 干扰项：手牌里先塞 2 张中立卡；牌库底放 3 张中立卡；牌库顶 2 张恰好 1 中立 + 1 血族
        state.CreateEntity(9116, ZoneRef.Hand, 0);
        state.CreateEntity(9116, ZoneRef.Hand, 0);
        // Deck[0] 是牌库顶
        state.CreateEntity(9116, ZoneRef.Deck, 0); // 第 1 张抽到：中立
        state.CreateEntity(9117, ZoneRef.Deck, 0); // 第 2 张抽到：非中立
        state.CreateEntity(9116, ZoneRef.Deck, 0); // 未抽到：中立干扰
        state.CreateEntity(9116, ZoneRef.Deck, 0); // 未抽到：中立干扰

        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        int startOppHp = state.Players[1].Leader.Life;
        var eCat = state.CreateEntity(9115, ZoneRef.Hand, 0);
        turns.PlayCard(0, eCat, vm);

        int dealt = startOppHp - state.Players[1].Leader.Life;
        check("G06 draw 后 $created 精确记录本次抽到的牌（1中立→打2伤，不受手牌与牌库余牌干扰）",
            parser.Errors.Count == 0 && dealt == 2,
            $"errs={parser.Errors.Count} dealt={dealt}(应2)");
    }

    private static void G07_PlayedHistoryAndOtherSelf(Action<string, bool, string> check)
    {
        var state = CoreState(2407, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var hanna = parser.ParseCard("""
            card 9118 "汉纳测试" (Follower, clan=巫师, cost=2, atk=4, life=4):
                traits: [马纳历亚]
                turn_end turn=Self:
                    if count(self:hand<Card> history=PlayedThisTurn All where (has trait 马纳历亚 and other than $self)) > 0:
                        add_to_hand 1 #9120
                    else:
                        add_to_hand 1 #9121
            """);
        var otherManaria = parser.ParseCard("""
            card 9119 "其他马纳历亚卡" (Spell, clan=巫师, cost=1):
                traits: [马纳历亚]
            """);
        var plainSpell = parser.ParseCard("card 9122 \"普通法术\" (Spell, clan=巫师, cost=1):");
        state.RegisterCard(hanna);
        state.RegisterCard(otherManaria);
        state.RegisterCard(plainSpell);
        state.RegisterCard(CoreCard(9120, "大奖token", CardKind.Spell, 0, 0));
        state.RegisterCard(CoreCard(9121, "普通token", CardKind.Spell, 0, 0));

        // 场景 A：只打出汉纳 + 普通法术（非马纳历亚）→ 走 else，得 9121
        state.ActivePlayer = 0;
        vm.CurrentTurnOwner = 0;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(9118, ZoneRef.Hand, 0), vm);
        turns.PlayCard(0, state.CreateEntity(9122, ZoneRef.Hand, 0), vm);
        turns.EndTurn(0, vm);
        bool turn1Else = state.Players[0].Hand.Any(c => c.Def?.CardId == 9121)
            && !state.Players[0].Hand.Any(c => c.Def?.CardId == 9120);

        // 场景 B：下一回合打出另一张马纳历亚卡 → 走 then，得 9120
        state.CreateEntity(9122, ZoneRef.Deck, 0);
        turns.StartTurn(0, vm);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(9119, ZoneRef.Hand, 0), vm);
        turns.EndTurn(0, vm);
        bool turn2Then = state.Players[0].Hand.Any(c => c.Def?.CardId == 9120);

        check("G07 PlayedThisTurn 按兵种精准判定且排除自身",
            parser.Errors.Count == 0 && turn1Else && turn2Then,
            $"errs={parser.Errors.Count} turn1Else={turn1Else} turn2Then={turn2Then}");
    }

    /// <summary>
    /// 《术式的教师·吉尔》谢幕曲：卡面「本回合如果为自己的回合，并已经使用其他的马纳历亚卡片」。
    /// 两个条件缺一不可 —— 少了 turn=Self 会在敌方回合死亡时也发牌。
    /// </summary>
    private static void G07b_GillOwnTurnLastWords(Action<string, bool, string> check)
    {
        bool OwnTurn(bool withTurnGuard)
        {
            var state = CoreState(withTurnGuard ? 2408 : 2409, out var turns, out var vm);
            var parser = new AstCanonicalParser(state.Schema);
            var guard = withTurnGuard ? " last_words turn=Self:" : " last_words:";
            var gill = parser.ParseCard("""
                card 9150 "吉尔测试" (Follower, clan=巫师, cost=2, atk=2, life=2):
                    traits: [马纳历亚]
                """ + guard + """

                        if count(self:hand<Card> history=PlayedThisTurn All where (has trait 马纳历亚 and other than $self)) > 0:
                            add_to_hand 1 #9152
                """);
            var otherManaria = parser.ParseCard("""
                card 9151 "其他马纳历亚卡" (Spell, clan=巫师, cost=1):
                    traits: [马纳历亚]
                """);
            state.RegisterCard(gill);
            state.RegisterCard(otherManaria);
            state.RegisterCard(CoreCard(9152, "奖励token", CardKind.Spell, 0, 0));

            // 己方回合打出马纳历亚卡，然后让敌方回合里吉尔死亡 —— 只有带 turn=Self 才不该发牌。
            state.ActivePlayer = 0;
            vm.CurrentTurnOwner = 0;
            state.WriteCounter(0, state.Schema.Counter("pp"), 10);
            var gillEntity = state.CreateEntity(9150, ZoneRef.Board, 0);
            turns.PlayCard(0, state.CreateEntity(9151, ZoneRef.Hand, 0), vm);
            int handBefore = state.Players[0].Hand.Count;

            state.ActivePlayer = 1;
            vm.CurrentTurnOwner = 1;
            state.DestroyEntity(gillEntity);
            vm.StepUntilBlocked();
            return state.Players[0].Hand.Count > handBefore;
        }

        bool firedInOpponentTurn = OwnTurn(true);

        check("G07b 吉尔谢幕曲带 turn=Self：敌方回合死亡不发动",
            !firedInOpponentTurn,
            $"带 turn=Self 却在敌方回合发牌 fired={firedInOpponentTurn}");
    }

    private static void G08_LastLifeBeforeDestruction(Action<string, bool, string> check)
    {
        var state = CoreState(2408, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var tut = parser.ParseCard("""
            card 9123 "图坦卡门测试" (Follower, clan=主教, cost=6, atk=6, life=4):
                last_words:
                    if prop:LastLife($self) >= 2:
                        summon 1 #9123
                        set_stats $created to _/1
            """);
        state.RegisterCard(tut);
        var combat = new CombatResolver(state, state.Schema);

        // 1) 6/4 吃 4 伤致死：破坏前生命=4 >= 2 → 复活为 6/1
        var t1 = state.CreateEntity(9123, ZoneRef.Board, 0);
        combat.ApplyDamage(t1, 4, 1, vm);
        state.ProcessStateBasedActions();
        vm.StepUntilBlocked();
        var revived = state.Players[0].Board.FirstOrDefault(e => e.Def?.CardId == 9123);
        bool firstRevive = revived != null && revived.Life == 1 && revived.Attack == 6;

        // 2) 复活后的 6/1 吃 1 伤致死：破坏前生命=1 < 2 → 不再复活
        if (revived != null)
        {
            combat.ApplyDamage(revived, 1, 1, vm);
            state.ProcessStateBasedActions();
            vm.StepUntilBlocked();
        }
        bool secondNoRevive = state.Players[0].Board.Count(e => e.Def?.CardId == 9123) == 0;

        // 3) 6/4 先吃 3 伤剩 1 血，再吃 1 伤致死：破坏前生命=1 < 2 → 不复活
        var t2 = state.CreateEntity(9123, ZoneRef.Board, 0);
        combat.ApplyDamage(t2, 3, 1, vm);
        state.ProcessStateBasedActions();
        vm.StepUntilBlocked();
        combat.ApplyDamage(t2, 1, 1, vm);
        state.ProcessStateBasedActions();
        vm.StepUntilBlocked();
        bool chipThenDieNoRevive = state.Players[0].Board.Count(e => e.Def?.CardId == 9123) == 0;

        check("G08 prop:LastLife 记录致死前真实生命值，图坦卡门首次复活为6/1、残1血死不复活",
            parser.Errors.Count == 0 && firstRevive && secondNoRevive && chipThenDieNoRevive,
            $"errs={parser.Errors.Count} revive1={firstRevive} noRev2={secondNoRevive} chipNoRev={chipThenDieNoRevive}");
    }

    private static void G09_SplitEntityCounter(Action<string, bool, string> check)
    {
        var state = CoreState(2409, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var decree = parser.ParseCard("""
            card 9124 "真理的宣告测试" (Spell, clan=巫师, cost=6):
                on_play:
                    summon 1 #9125
                    buff $created +(split:spellboost#0)/+(split:spellboost#0)
                    deal split:spellboost#1 damage to opponent:leader
                    restore split:spellboost#2 life to self:leader
            """);
        var golem = CoreCard(9125, "守护者巨像测试", CardKind.Follower, 3, 3);
        state.RegisterCard(decree);
        state.RegisterCard(golem);

        state.Players[0].Leader.Life = 10;
        int startOppHp = state.Players[1].Leader.Life;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var sp = state.CreateEntity(9124, ZoneRef.Hand, 0);
        sp.Counters[state.Schema.Counter("spellboost")] = 9;
        turns.PlayCard(0, sp, vm);

        var summoned = state.Players[0].Board.FirstOrDefault(e => e.Def?.CardId == 9125);
        int x = summoned != null ? summoned.Attack - 3 : -1;
        int y = startOppHp - state.Players[1].Leader.Life;
        int z = state.Players[0].Leader.Life - 10;
        bool sumExact = summoned != null && x >= 0 && y >= 0 && z >= 0 && (x + y + z) == 9;

        check("G09 split:spellboost#0/#1/#2 读取实体魔力增幅且三份之和恒等于增幅次数",
            parser.Errors.Count == 0 && sumExact,
            $"errs={parser.Errors.Count} X={x} Y={y} Z={z} sum={x + y + z}(应9)");
    }

    private static void G10_LastHealedAmount(Action<string, bool, string> check)
    {
        var state = CoreState(2410, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var radiance = parser.ParseCard("""
            card 9126 "惩戒的光辉测试" (Spell, clan=主教, cost=4):
                on_play:
                    fully_restore self:board<Follower> All where has state Damaged
                    if ctr:last_healed_amount > 0:
                        deal ctr:last_healed_amount damage to opponent:board<Follower> All
            """);
        state.RegisterCard(radiance);
        state.RegisterCard(CoreCard(9127, "己方随从", CardKind.Follower, 2, 6));
        state.RegisterCard(CoreCard(9128, "敌方随从", CardKind.Follower, 2, 10));

        var a1 = state.CreateEntity(9127, ZoneRef.Board, 0); a1.Life = 4; // 缺 2 血
        var a2 = state.CreateEntity(9127, ZoneRef.Board, 0); a2.Life = 3; // 缺 3 血
        var a3 = state.CreateEntity(9127, ZoneRef.Board, 0);              // 满血干扰项
        var enemy = state.CreateEntity(9128, ZoneRef.Board, 1);

        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(9126, ZoneRef.Hand, 0), vm);

        bool healedOk = a1.Life == 6 && a2.Life == 6 && a3.Life == 6
            && state.ReadCounter(0, state.Schema.Counter("last_healed_amount")) == 5
            && enemy.Life == 5;

        check("G10 last_healed_amount 统计本次回复合计（2+3=5）并打敌方全体 5 伤",
            parser.Errors.Count == 0 && healedOk,
            $"errs={parser.Errors.Count} healed={state.ReadCounter(0, state.Schema.Counter("last_healed_amount"))} enemyHp={enemy.Life}");
    }

    private static void G11_EvolveUnlocked(Action<string, bool, string> check)
    {
        var state = CoreState(2411, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var card = parser.ParseCard("""
            card 9129 "解禁判定法术" (Spell, cost=1):
                on_play:
                    if evolve_unlocked:
                        deal 3 damage to opponent:leader
            """);
        state.RegisterCard(card);

        // 先手第 2 回合（未解禁）→ 不打脸
        int startOppHp = state.Players[1].Leader.Life;
        state.TurnNumber = 3; // player 0 turn 2
        state.ActivePlayer = 0;
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, state.CreateEntity(9129, ZoneRef.Hand, 0), vm);
        bool lockedNoFire = state.Players[1].Leader.Life == startOppHp;

        // 先手第 5 回合（已解禁），即使 EP 被清成 0，evolve_unlocked 依然为真
        state.TurnNumber = 9; // player 0 turn 5
        state.CheckAndUnlockEvolution(0);
        state.WriteCounter(0, state.Schema.Counter("ep"), 0);
        turns.PlayCard(0, state.CreateEntity(9129, ZoneRef.Hand, 0), vm);
        bool unlockedEvenZeroEp = state.Players[1].Leader.Life == startOppHp - 3;

        check("G11 evolve_unlocked 严格按进化解禁回合判定且独立于剩余 EP",
            parser.Errors.Count == 0 && lockedNoFire && unlockedEvenZeroEp,
            $"errs={parser.Errors.Count} locked={lockedNoFire} unlocked0Ep={unlockedEvenZeroEp} oppHp={state.Players[1].Leader.Life}");
    }

    private static void G12_BuffedUnitState(Action<string, bool, string> check)
    {
        var state = CoreState(2412, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var checker = parser.ParseCard("""
            card 9130 "增益检定法术" (Spell, cost=1):
                on_play:
                    deal 1 damage to opponent:board<Follower> All where has state Buffed
            """);
        var tempBuff = parser.ParseCard("""
            card 9131 "临时增益" (Spell, cost=1):
                on_play:
                    buff opponent:board<Follower> First(1) +1/+0 [dur=ThisTurn]
            """);
        var permBuff = parser.ParseCard("""
            card 9132 "永久增益" (Spell, cost=1):
                on_play:
                    buff opponent:board<Follower> Last(1) +0/+1
            """);
        state.RegisterCard(checker);
        state.RegisterCard(tempBuff);
        state.RegisterCard(permBuff);
        state.RegisterCard(CoreCard(9133, "测试随从", CardKind.Follower, 2, 5));

        var tempTarget = state.CreateEntity(9133, ZoneRef.Board, 1);
        var plainDistractor = state.CreateEntity(9133, ZoneRef.Board, 1);
        var damagedDistractor = state.CreateEntity(9133, ZoneRef.Board, 1); damagedDistractor.Life = 3;
        var evolvedDistractor = state.CreateEntity(9133, ZoneRef.Board, 1); evolvedDistractor.ApplyEvolution(state.Rules, false);
        var permTarget = state.CreateEntity(9133, ZoneRef.Board, 1);

        state.ActivePlayer = 0;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(9131, ZoneRef.Hand, 0), vm); // tempTarget +1/+0 ThisTurn
        turns.PlayCard(0, state.CreateEntity(9132, ZoneRef.Hand, 0), vm); // permTarget +0/+1 perm

        // 检定 1：只命中 tempTarget 与 permTarget，不命中白板/受伤/纯进化
        turns.PlayCard(0, state.CreateEntity(9130, ZoneRef.Hand, 0), vm);
        bool hitRight = tempTarget.Life == 4 && permTarget.Life == 5
            && plainDistractor.Life == 5 && damagedDistractor.Life == 3 && evolvedDistractor.Life == 7;

        // 回合结束后临时增益失效：再次检定只命中 permTarget
        turns.EndTurn(0, vm);
        state.CreateEntity(9133, ZoneRef.Deck, 0);
        turns.StartTurn(0, vm);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(9130, ZoneRef.Hand, 0), vm);
        bool afterExpire = tempTarget.Life == 4 && permTarget.Life == 4;

        check("G12 UnitState.Buffed 精确区分能力增益与白板/受伤/纯进化，限时增益到期同步失效",
            parser.Errors.Count == 0 && hitRight && afterExpire,
            $"errs={parser.Errors.Count} hitRight={hitRight} afterExpire={afterExpire}");
    }

    private static void G13_SharesTraitWithDiscarded(Action<string, bool, string> check)
    {
        var state = CoreState(2413, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var explorer = parser.ParseCard("""
            card 9134 "浪漫寻宝家测试" (Follower, clan=中立, cost=3, atk=2, life=3):
                fanfare:
                    if count(self:hand<Card> other All where (has trait 机械 or has trait 自然)) > 0:
                        select self:hand<Card> other Choose(1) where (has trait 机械 or has trait 自然)
                        discard $selected
                        if count($selected) > 0:
                            tutor self:deck<Card> Random(2) where same trait as $selected
            """);
        var machina = parser.ParseCard("card 9135 \"机械卡\" (Spell, cost=1):\n    traits: [机械]");
        var natura = parser.ParseCard("card 9136 \"自然卡\" (Amulet, cost=1):\n    traits: [自然]");
        state.RegisterCard(explorer);
        state.RegisterCard(machina);
        state.RegisterCard(natura);

        var handMachina = state.CreateEntity(9135, ZoneRef.Hand, 0);
        state.CreateEntity(9135, ZoneRef.Deck, 0); // 1 张机械在牌库
        state.CreateEntity(9136, ZoneRef.Deck, 0); // 2 张自然干扰项在牌库
        state.CreateEntity(9136, ZoneRef.Deck, 0);

        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        var exp = state.CreateEntity(9134, ZoneRef.Hand, 0);
        turns.PlayCard(0, exp, vm);
        if (vm.Pending is { } choice)
            vm.SubmitChoice(choice.ChoiceId, new[] { handMachina.EntityId });
        vm.StepUntilBlocked();

        // 舍弃机械法术后，只应检索出机械卡，绝不混入自然干扰项
        bool tutoredOnlyMachina = handMachina.Zone == ZoneRef.Cemetery
            && state.Players[0].Hand.Count == 1
            && state.Players[0].Hand[0].Def?.CardId == 9135
            && state.Players[0].Deck.Count == 2;

        check("G13 same trait as $selected 按舍弃卡真实兵种检索，不混入另一兵种",
            parser.Errors.Count == 0 && tutoredOnlyMachina,
            $"errs={parser.Errors.Count} handCount={state.Players[0].Hand.Count} deckCount={state.Players[0].Deck.Count}");
    }

    private static void G14_TurnDamageAndCounters(Action<string, bool, string> check)
    {
        var state = CoreState(2414, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var flauros = parser.ParseCard("""
            card 9137 "佛劳洛斯测试" (Follower, clan=吸血鬼, cost=4, atk=5, life=3):
                on_damaged zone=Deck turn=Self on(self:leader):
                    if ctr:leader_damaged_this_turn == 4:
                        invoke_self
            """);
        var illya = parser.ParseCard("""
            card 9138 "伊莉亚测试" (Follower, clan=吸血鬼, cost=3, atk=3, life=2):
                turn_start turn=Opponent:
                    if ctr:leader_damaged_last_turn > 0:
                        buff $self +1/+1
            """);
        var nephthys = parser.ParseCard("""
            card 9139 "奈芙蒂斯测试" (Follower, cost=1, atk=1, life=1):
                fanfare:
                    if distinct:BaseCost(self:cemetery<Follower> history=DestroyedThisMatch All) >= 2:
                        deal 5 damage to opponent:leader
            """);
        state.RegisterCard(flauros);
        state.RegisterCard(illya);
        state.RegisterCard(nephthys);
        state.RegisterCard(parser.ParseCard("card 9140 \"1费随从\" (Follower, cost=1, atk=1, life=1):"));
        state.RegisterCard(parser.ParseCard("card 9141 \"2费随从\" (Follower, cost=2, atk=2, life=2):"));

        state.ActivePlayer = 0;
        vm.CurrentTurnOwner = 0;
        var fl = state.CreateEntity(9137, ZoneRef.Deck, 0);
        var il = state.CreateEntity(9138, ZoneRef.Board, 0);
        var combat = new CombatResolver(state, state.Schema);

        // 本回合受伤 3 次：佛劳洛斯不出场
        for (int i = 0; i < 3; i++) { combat.ApplyDamage(state.Players[0].Leader, 1, 0, vm); vm.StepUntilBlocked(); }
        bool threeNotYet = fl.Zone == ZoneRef.Deck && state.ReadCounter(0, state.Schema.Counter("leader_damaged_this_turn")) == 3;

        // 第 4 次受伤：佛劳洛斯瞬念召唤上场
        combat.ApplyDamage(state.Players[0].Leader, 1, 0, vm);
        vm.StepUntilBlocked();
        bool fourInvoked = fl.Zone == ZoneRef.Board;

        // 己方回合结束 → 对手回合开始：伊莉亚通过 leader_damaged_last_turn 立即 +1/+1
        turns.EndTurn(0, vm);
        state.CreateEntity(9140, ZoneRef.Deck, 1);
        turns.StartTurn(1, vm);
        bool illyaBuffed = il.Attack == 4 && il.Life == 3;

        // distinct:BaseCost 测 2 张同费（1种）不触发 vs 2 种不同费触发
        int oppStartHp = state.Players[1].Leader.Life;
        var d1a = state.CreateEntity(9140, ZoneRef.Board, 0); state.DestroyEntity(d1a);
        var d1b = state.CreateEntity(9140, ZoneRef.Board, 0); state.DestroyEntity(d1b);
        state.ActivePlayer = 0;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(9139, ZoneRef.Hand, 0), vm);
        bool oneCostNoFire = state.Players[1].Leader.Life == oppStartHp;

        var d2 = state.CreateEntity(9141, ZoneRef.Board, 0); state.DestroyEntity(d2);
        turns.PlayCard(0, state.CreateEntity(9139, ZoneRef.Hand, 0), vm);
        bool twoCostsFired = state.Players[1].Leader.Life == oppStartHp - 5;

        check("G14 本回合受伤4次瞬念召唤 + 上回合受伤敌方回合初生效 + distinct:BaseCost 破坏费用去重",
            parser.Errors.Count == 0 && threeNotYet && fourInvoked && illyaBuffed && oneCostNoFire && twoCostsFired,
            $"errs={parser.Errors.Count} 3no={threeNotYet} 4inv={fourInvoked} illya={illyaBuffed} 1cost={oneCostNoFire} 2cost={twoCostsFired}");
    }

    private static void G15_CardAngleBracketAndMemoryWorld(Action<string, bool, string> check)
    {
        // 验证 <Card> 不过滤掉法术和护符 + MemoryWorld.HasEffectiveKeyword / cannot_reduce_pp 正常
        var mw = new MemoryWorld();
        var parser = new AstCanonicalParser(mw.Schema);
        var leader = mw.Create(0, ZoneRef.Leader, 0);
        leader.Keywords.Add(mw.Schema.Keyword("cannot_reduce_pp"));
        mw.WriteCounter(0, mw.Schema.Counter("max_pp"), 5);
        mw.WriteCounter(0, mw.Schema.Counter("max_pp"), 3); // 应被拦住
        bool cannotReduceOk = mw.ReadCounter(0, mw.Schema.Counter("max_pp")) == 5
            && mw.HasEffectiveKeyword(leader, mw.Schema.Keyword("cannot_reduce_pp"));

        var state = CoreState(2415, out var turns, out var vm);
        var p2 = new AstCanonicalParser(state.Schema);
        var counterCard = p2.ParseCard("""
            card 9142 "全卡种计数法术" (Spell, cost=1):
                on_play:
                    deal count(self:hand<Card> All) damage to opponent:leader
            """);
        state.RegisterCard(counterCard);
        state.RegisterCard(CoreCard(9143, "随从", CardKind.Follower, 1, 1));
        state.RegisterCard(CoreCard(9144, "法术", CardKind.Spell, 0, 0));
        state.RegisterCard(CoreCard(9145, "护符", CardKind.Amulet, 0, 0));
        state.CreateEntity(9143, ZoneRef.Hand, 0);
        state.CreateEntity(9144, ZoneRef.Hand, 0);
        state.CreateEntity(9145, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        int startOppHp = state.Players[1].Leader.Life;
        // 打出 9142 时它自身仍在手牌里（共 4 张：1 随从 + 2 法术 + 1 护符）
        turns.PlayCard(0, state.CreateEntity(9142, ZoneRef.Hand, 0), vm);
        int dealt = startOppHp - state.Players[1].Leader.Life;
        bool cardWildcardOk = dealt == 4;

        check("引擎修补：MemoryWorld cannot_reduce_pp 与 <Card> 匹配全卡种",
            parser.Errors.Count == 0 && p2.Errors.Count == 0 && cannotReduceOk && cardWildcardOk,
            $"cannotReduce={cannotReduceOk} dealt={dealt}(应4)");
    }

    private static void G16_SlaughterDemonAccelerateCostReduction(Action<string, bool, string> check)
    {
        var state = CoreState(2416, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var demon = parser.ParseCard("""
            card 118641030 "屠杀的大恶魔" (Follower, clan=吸血鬼, cost=11, atk=11, life=11, rarity=4):
                accelerate #118641030 (cost=1):
                    on_play:
                        draw 1
                        spawn 1 #118641030 to Deck
                keywords: [rush]
                on_deck_to_hand zone=Hand on($self):
                    reduce_cost $self by (count(self:hand<Spell> history=PlayedThisMatch All where prop:BaseCardId == 118641030) * 2)
                clash:
                    if prop:Life($opposing) > 0:
                        fully_restore $opposing
                        deal 5 damage to opponent:leader
            """);
        var probe = parser.ParseCard("""
            card 9146 "手牌计数探针" (Spell, cost=1):
                on_play:
                    counter c on $self = count(self:hand<Card> All)
            """);
        var tutorSpell = parser.ParseCard("""
            card 9148 "检索大恶魔法术" (Spell, cost=1):
                on_play:
                    tutor self:deck<Follower> Random(1) where prop:BaseCardId == 118641030
            """);
        var filler = CoreCard(9147, "牌库垫牌", CardKind.Follower, 1, 1);
        state.RegisterCard(demon);
        state.RegisterCard(probe);
        state.RegisterCard(tutorSpell);
        state.RegisterCard(filler);

        // 保证牌库非空（若牌库为空，激奏内 draw 1 会触发 LostByDeckOut 导致对局直接 GameOver！）
        state.TurnNumber = 2;
        state.CreateEntity(9147, ZoneRef.Deck, 0);
        state.CreateEntity(9147, ZoneRef.Deck, 0);
        state.CreateEntity(9147, ZoneRef.Deck, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);

        // 1) 连续打出 2 次激奏（每次 1 费，共 2 次激奏）
        var d1 = state.CreateEntity(118641030, ZoneRef.Hand, 0);
        var d2 = state.CreateEntity(118641030, ZoneRef.Hand, 0);
        bool play1 = turns.PlayCard(0, d1, vm);
        bool play2 = turns.PlayCard(0, d2, vm);

        // 2) 验证激奏之后 count(self:hand<Card> All) 依然准确（不因激奏归 0）
        int handBeforeProbe = state.Players[0].Hand.Count;
        var pEnt = state.CreateEntity(9146, ZoneRef.Hand, 0);
        turns.PlayCard(0, pEnt, vm);
        int countedHand = pEnt.Counters.TryGetValue(state.Schema.Counter("c"), out var cv) ? cv : -1;
        bool handCountOk = countedHand == handBeforeProbe + 1;

        // 3) 正常抽牌把屠杀的大恶魔抽入手牌 → 应减费 2*2 = 4（11 → 7）
        var d3 = state.CreateEntity(118641030, ZoneRef.Deck, 0);
        state.Players[0].Deck.Remove(d3);
        state.Players[0].Deck.Insert(0, d3);
        state.DrawCards(0, 1);
        vm.StepUntilBlocked();
        bool drawnReduced = d3.Zone == ZoneRef.Hand && d3.Cost == 7;

        // 4) 打出本体随从（非激奏）不应计入激奏次数；随后定向检索（tutor）另一张仍减 4（11 → 7）
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        bool playBody = turns.PlayCard(0, d3, vm);
        // 清空牌库只留 1 张新的 118641030，确认 tutor 也触发 on_deck_to_hand
        state.Players[0].Deck.Clear();
        var d4 = state.CreateEntity(118641030, ZoneRef.Deck, 0);
        turns.PlayCard(0, state.CreateEntity(9148, ZoneRef.Hand, 0), vm);
        bool tutoredReduced = d4.Zone == ZoneRef.Hand && d4.Cost == 7;

        check("屠杀的大恶魔：激奏2次后手牌计数正常、抽牌与检索均减4费(11->7)、打出本体不计入激奏次数",
            parser.Errors.Count == 0 && play1 && play2 && handCountOk && drawnReduced && playBody && tutoredReduced,
            $"errs={parser.Errors.Count} winner={state.Winner()} handCount={countedHand}/{handBeforeProbe + 1} d3Cost={d3.Cost}(应7) playBody={playBody} d4Cost={d4.Cost}(应7)");
    }

    private static void G17_ResonanceCountAndMagnaZero(Action<string, bool, string> check)
    {
        var state = CoreState(2417, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var magnaZero = parser.ParseCard("""
            card 120841020 "神伟之始" (Follower, clan=复仇者, cost=7, atk=5, life=5, rarity=4):
                fanfare:
                    if ctr:resonance_count >= 20:
                        deal 20 damage to opponent:board<Follower> All
                        deal 20 damage to opponent:leader
                    else:
                        if ctr:resonance_count >= 10:
                            deal 10 damage to opponent:board<Follower> All
                            deal 10 damage to opponent:leader
                        else:
                            deal 3 damage to opponent:board<Follower> All
                            deal 3 damage to opponent:leader
            """);
        var striker = parser.ParseCard("""
            card 120811030 "强袭的小型兵器" (Follower, clan=复仇者, cost=1, atk=1, life=1, rarity=3):
                keywords: [rush]
                on_resonance:
                    grant_keyword bane to $self
                fanfare [enhance(3)]:
                    if ctr:pp_at_play >= 3:
                        draw 1
            """);
        var eye = parser.ParseCard("""
            card 109841030 "邪恶之眼" (Follower, clan=复仇者, cost=3, atk=2, life=2, rarity=4):
                on_resonance:
                    buff $self +2/+2
            """);
        var spawnTwoSpell = parser.ParseCard("""
            card 9150 "洗入两张测试" (Spell, cost=1):
                on_play:
                    spawn 2 #9152 to Deck
            """);
        var spawnOneSpell = parser.ParseCard("""
            card 9151 "洗入一张测试" (Spell, cost=1):
                on_play:
                    spawn 1 #9152 to Deck
            """);
        var filler = CoreCard(9152, "共鸣垫牌", CardKind.Follower, 1, 1);
        var tank = CoreCard(9153, "敌方大墙", CardKind.Follower, 1, 25);

        state.RegisterCard(magnaZero);
        state.RegisterCard(striker);
        state.RegisterCard(eye);
        state.RegisterCard(spawnTwoSpell);
        state.RegisterCard(spawnOneSpell);
        state.RegisterCard(filler);
        state.RegisterCard(tank);

        var resKey = state.Schema.Counter("resonance_count");
        var baneKw = state.Schema.Keyword("bane");

        // 1) 开局前（TurnNumber == 0）构筑牌库（5 张，奇数）不计入 resonance_count
        state.TurnNumber = 0;
        for (int i = 0; i < 5; i++) state.SpawnCard(9152, ZoneRef.Deck, 0);
        for (int i = 0; i < 5; i++) state.SpawnCard(9152, ZoneRef.Deck, 1);
        int c0 = state.ReadCounter(0, resKey);
        bool zeroBeforeMatch = c0 == 0;

        // 2) Turn 1 开始：5 -> 4（奇→偶），resonance_count 变 1
        turns.StartTurn(0, vm);
        int c1 = state.ReadCounter(0, resKey);
        bool turn1Res = c1 == 1 && state.Players[0].Deck.Count == 4;

        // 放上强袭的小型兵器 & 邪恶之眼（此时处于偶数共鸣态，改 PP 等主战者计数器不得误触 on_resonance）
        var sEnt = state.CreateEntity(120811030, ZoneRef.Board, 0);
        var eEnt = state.CreateEntity(109841030, ZoneRef.Board, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        vm.StepUntilBlocked();
        bool noFalseOnCounter = !sEnt.Keywords.Contains(baneKw) && eEnt.Attack == 2;

        // 3) 4 -> 3（偶→奇）：不计共鸣，不触发 on_resonance
        state.DrawCards(0, 1);
        vm.StepUntilBlocked();
        bool evenToOddNoTrigger = state.ReadCounter(0, resKey) == 1 && !sEnt.Keywords.Contains(baneKw) && eEnt.Attack == 2;

        // 4) 批量原子性：当前 3 张（奇），一次性洗入 2 张（3 -> 5，奇→奇）与 draw 2（5 -> 3，奇→奇）均不触发
        turns.PlayCard(0, state.CreateEntity(9150, ZoneRef.Hand, 0), vm);
        bool spawn2NoTrigger = state.Players[0].Deck.Count == 5 && state.ReadCounter(0, resKey) == 1 && !sEnt.Keywords.Contains(baneKw);
        state.DrawCards(0, 2);
        vm.StepUntilBlocked();
        bool draw2NoTrigger = state.Players[0].Deck.Count == 3 && state.ReadCounter(0, resKey) == 1 && !sEnt.Keywords.Contains(baneKw);

        // 对手 5 -> 4 进入共鸣不应触发我方监听与我方计数
        state.DrawCards(1, 1);
        vm.StepUntilBlocked();
        bool oppNoTrigger = state.ReadCounter(0, resKey) == 1 && state.ReadCounter(1, resKey) == 1
            && !sEnt.Keywords.Contains(baneKw) && eEnt.Attack == 2;

        // 5) 我方 3 -> 4（洗入 1 张，奇→偶）：resonance_count 变 2，强袭的小型兵器得必杀，邪恶之眼 +2/+2 -> 4/4
        turns.PlayCard(0, state.CreateEntity(9151, ZoneRef.Hand, 0), vm);
        bool oddToEvenTriggered = state.ReadCounter(0, resKey) == 2 && sEnt.Keywords.Contains(baneKw) && eEnt.Attack == 4 && eEnt.Life == 4;

        // 6) ReplaceDeck：先抽 1 张回奇数（4 -> 3），换为 4 张偶数牌库 -> 触发第 3 次共鸣（邪恶之眼 6/6）；
        //    再换为 2 张偶数牌库（偶→偶）不触发
        state.DrawCards(0, 1);
        vm.StepUntilBlocked();
        state.ReplaceDeck(0, "test_even4", new[] { 9152, 9152, 9152, 9152 });
        vm.StepUntilBlocked();
        bool replaceOddToEven = state.ReadCounter(0, resKey) == 3 && eEnt.Attack == 6;
        state.ReplaceDeck(0, "test_even2", new[] { 9152, 9152 });
        vm.StepUntilBlocked();
        bool replaceEvenToEven = state.ReadCounter(0, resKey) == 3 && eEnt.Attack == 6;

        // 7) 神伟之始三档伤害验证（<10 打 3 / >=10 打 10 / >=20 打 20）
        var oppTank = state.CreateEntity(9153, ZoneRef.Board, 1);
        state.Players[1].Leader.Life = 50;
        state.Players[1].Leader.MaxLife = 50;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(120841020, ZoneRef.Hand, 0), vm);
        bool tier3Ok = state.Players[1].Leader.Life == 47 && oppTank.Life == 22;

        // 补足到 10 次共鸣（3 -> 10）
        state.WriteCounter(0, resKey, 10);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(120841020, ZoneRef.Hand, 0), vm);
        bool tier10Ok = state.Players[1].Leader.Life == 37 && oppTank.Life == 12;

        // 补足到 20 次共鸣（10 -> 20）
        state.WriteCounter(0, resKey, 20);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(120841020, ZoneRef.Hand, 0), vm);
        bool tier20Ok = state.Players[1].Leader.Life == 17 && oppTank.Zone == ZoneRef.Cemetery;

        check("DOV-V1 共鸣转变计数与 on_resonance：批量原子判奇偶、反面不误触、神伟之始 3/10/20 三档伤害",
            parser.Errors.Count == 0 && zeroBeforeMatch && turn1Res && noFalseOnCounter && evenToOddNoTrigger
            && spawn2NoTrigger && draw2NoTrigger && oppNoTrigger && oddToEvenTriggered
            && replaceOddToEven && replaceEvenToEven && tier3Ok && tier10Ok && tier20Ok,
            $"errs={parser.Errors.Count} pre={zeroBeforeMatch} t1={turn1Res} noFalse={noFalseOnCounter} e2o={evenToOddNoTrigger} sp2={spawn2NoTrigger} dr2={draw2NoTrigger} opp={oppNoTrigger} o2e={oddToEvenTriggered} rep={replaceOddToEven}/{replaceEvenToEven} tiers={tier3Ok}/{tier10Ok}/{tier20Ok}");
    }

    private static void G18_DovHandTriggers(Action<string, bool, string> check)
    {
        var state = CoreState(2418, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var angel = parser.ParseCard("""
            card 120011010 "伴奏天使" (Follower, clan=中立, cost=7, atk=6, life=6, rarity=1):
                on_accelerate zone=Hand turn=Self on(self:leader):
                    reduce_cost $self by 1
                on_crystallize zone=Hand turn=Self on(self:leader):
                    reduce_cost $self by 1
                keywords: [ward]
            """);
        var tolerance = parser.ParseCard("""
            card 120841030 "绝高无上·宽容" (Follower, clan=复仇者, cost=30, atk=9, life=9, rarity=4):
                keywords: [storm]
                turn_start zone=Hand turn=Opponent:
                    reduce_cost $self by ctr:damage_dealt_this_turn
                fanfare:
                    select opponent:board<Follower> Choose(1)
                    destroy $selected
            """);
        var accelCard = parser.ParseCard("""
            card 9154 "激奏测试卡" (Follower, cost=8, atk=5, life=5):
                accelerate #9154 (cost=1):
                    on_play:
                        deal 4 damage to opponent:leader
            """);
        var crystCard = parser.ParseCard("""
            card 9155 "结晶测试卡" (Follower, cost=8, atk=5, life=5):
                crystallize #9155 (cost=1):
                    countdown(2)
            """);
        var filler = CoreCard(9156, "牌库垫牌", CardKind.Follower, 1, 1);

        state.RegisterCard(angel);
        state.RegisterCard(tolerance);
        state.RegisterCard(accelCard);
        state.RegisterCard(crystCard);
        state.RegisterCard(filler);

        for (int i = 0; i < 6; i++)
        {
            state.CreateEntity(9156, ZoneRef.Deck, 0);
            state.CreateEntity(9156, ZoneRef.Deck, 1);
        }
        turns.StartTurn(0, vm);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);

        var aHand = state.CreateEntity(120011010, ZoneRef.Hand, 0);
        var tHand = state.CreateEntity(120841030, ZoneRef.Hand, 0);

        // 己方激奏（打 4 伤）+ 结晶：伴奏天使在手牌中 7 -> 6 -> 5
        turns.PlayCard(0, state.CreateEntity(9154, ZoneRef.Hand, 0), vm);
        int costAfterAccel = aHand.Cost;
        turns.PlayCard(0, state.CreateEntity(9155, ZoneRef.Hand, 0), vm);
        int costAfterCryst = aHand.Cost;

        // 结束我方回合进入对手回合初：绝高无上·宽容在手牌中按本回合伤害(4)减费 30 -> 26
        turns.EndTurn(0, vm);
        turns.StartTurn(1, vm);
        int tolCost = tHand.Cost;

        // 对手激奏不应触发我方伴奏天使减费
        state.WriteCounter(1, state.Schema.Counter("pp"), 5);
        turns.PlayCard(1, state.CreateEntity(9154, ZoneRef.Hand, 1), vm);
        int costAfterOppAccel = aHand.Cost;

        check("DOV 手牌监听修正：伴奏天使激奏/结晶在手减费且不响应对手、绝高无上·宽容在手按回合伤害减费",
            parser.Errors.Count == 0 && costAfterAccel == 6 && costAfterCryst == 5 && costAfterOppAccel == 5 && tolCost == 26,
            $"errs={parser.Errors.Count} angel={costAfterAccel}/{costAfterCryst}/opp={costAfterOppAccel}(应6/5/5) tol={tolCost}(应26)");
    }

    private static void G19_EopSuppressInvokeAndShion(Action<string, bool, string> check)
    {
        var state = CoreState(2419, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var angel = parser.ParseCard("""
            card 124031020 "闪耀天使" (Follower, clan=中立, cost=2, atk=2, life=2, rarity=3):
                keywords: [ward]
                fanfare:
                    grant_keyword suppress_invoke to opponent:leader [dur=UntilEndOfOpponentTurn]
            """);
        var paracelise = parser.ParseCard("""
            card 124641020 "贪婪的大恶魔·帕拉瑟丽婕" (Follower, clan=吸血鬼, cost=4, atk=3, life=3, rarity=4):
                turn_start zone=Deck turn=Self if count(self:hand<Card> All) == 0:
                    invoke_self
                on_enter on($self):
                    deal 2 damage to opponent:leader
            """);
        var lakandula = parser.ParseCard("""
            card 124541020 "幽魂的歧路·拉卡德勒" (Follower, clan=死灵术士, cost=7, atk=5, life=7, rarity=4):
                turn_end zone=Deck turn=Self:
                    if ctr:burial_rite_this_turn >= 2:
                        invoke_self
                        bounce $created
                keywords: [ward]
            """);
        var shion = parser.ParseCard("""
            card 124841030 "永久之盾·席翁" (Follower, clan=复仇者, cost=6, atk=4, life=8, rarity=4):
                keywords: [ward, cannot_destroy, destroy_instead_of_banish]
            """);
        var filler = CoreCard(9160, "牌库垫牌", CardKind.Follower, 1, 1);

        state.RegisterCard(angel);
        state.RegisterCard(paracelise);
        state.RegisterCard(lakandula);
        state.RegisterCard(shion);
        state.RegisterCard(filler);

        for (int i = 0; i < 6; i++)
        {
            state.CreateEntity(9160, ZoneRef.Deck, 0);
            state.CreateEntity(9160, ZoneRef.Deck, 1);
        }
        var para = state.CreateEntity(124641020, ZoneRef.Deck, 1);
        var laka = state.CreateEntity(124541020, ZoneRef.Deck, 1);

        // 1) 玩家 0 打出闪耀天使：给玩家 1 主战者挂 suppress_invoke [dur=UntilEndOfOpponentTurn]
        turns.StartTurn(0, vm);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        int p0HpBefore = state.Players[0].Leader.Life;
        turns.PlayCard(0, state.CreateEntity(124031020, ZoneRef.Hand, 0), vm);
        bool granted = state.HasEffectiveKeyword(state.Players[1].Leader, state.Schema.Keyword("suppress_invoke"));

        // 玩家 0 回合结束，debuff 仍须保持至对手回合末
        turns.EndTurn(0, vm);
        bool keptAfterCasterEnd = state.HasEffectiveKeyword(state.Players[1].Leader, state.Schema.Keyword("suppress_invoke"));

        // 2) 玩家 1 回合开始（空手）：帕拉瑟丽婕瞬念召唤应被拦截，不跳场、不打 2
        state.Players[1].Hand.Clear();
        turns.StartTurn(1, vm);
        bool paraBlocked = para.Zone == ZoneRef.Deck && state.Players[0].Leader.Life == p0HpBefore;

        // 玩家 1 回合结束（葬送 2 次）：拉卡德勒瞬念召唤也应被拦截；且随后 UntilEndOfOpponentTurn 到期
        state.WriteCounter(1, state.Schema.Counter("burial_rite_this_turn"), 2);
        turns.EndTurn(1, vm);
        bool lakaBlocked = laka.Zone == ZoneRef.Deck;
        bool expiredAfterOppEnd = !state.HasEffectiveKeyword(state.Players[1].Leader, state.Schema.Keyword("suppress_invoke"));

        // 3) 到期后的下一个玩家 1 回合：帕拉瑟丽婕与拉卡德勒均可正常发动瞬念召唤
        turns.StartTurn(0, vm);
        turns.EndTurn(0, vm);
        state.Players[1].Hand.Clear();
        turns.StartTurn(1, vm);
        bool paraInvokedAfterExpire = para.Zone == ZoneRef.Board && state.Players[0].Leader.Life == p0HpBefore - 2;
        state.WriteCounter(1, state.Schema.Counter("burial_rite_this_turn"), 2);
        turns.EndTurn(1, vm);
        bool lakaInvokedAndBounced = laka.Zone == ZoneRef.Hand;

        // 4) 永久之盾·席翁：能力破坏与能力消失均无效
        var shionEnt = state.CreateEntity(124841030, ZoneRef.Board, 0);
        state.DestroyEntity(shionEnt);
        bool survivedDestroy = shionEnt.Zone == ZoneRef.Board;
        state.BanishEntity(shionEnt);
        bool survivedBanish = shionEnt.Zone == ZoneRef.Board;

        check("EOP-E1 闪耀天使禁止瞬念召唤(含到期恢复) + 拉卡德勒跳场回手 + 永久之盾·席翁双免疫",
            parser.Errors.Count == 0 && granted && keptAfterCasterEnd && paraBlocked && lakaBlocked
            && expiredAfterOppEnd && paraInvokedAfterExpire && lakaInvokedAndBounced
            && survivedDestroy && survivedBanish,
            $"errs={parser.Errors.Count} grant={granted} kept={keptAfterCasterEnd} blk={paraBlocked}/{lakaBlocked} exp={expiredAfterOppEnd} post={paraInvokedAfterExpire}/{lakaInvokedAndBounced} shion={survivedDestroy}/{survivedBanish}");
    }

    private static void G20_EopHozumiDynamicDistinctCostAndDiscover(Action<string, bool, string> check)
    {
        var state = CoreState(2420, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var hozumi = parser.ParseCard("""
            card 124141010 "狸惑的女将·穗澄" (Follower, clan=精灵, cost=3, atk=3, life=3, rarity=4):
                fanfare:
                    if ctr:combo >= 5:
                        banish self:board<Follower> other All
                        move self:deck<Follower> RandomDistinctCost(ctr:cards_banished_by_ability) where (has clan 精灵 and base_card_id != 124141010) to Board
            """);
        var dynDiscover = parser.ParseCard("""
            card 9165 "动态发现测试" (Spell, cost=1):
                on_play:
                    discover ctr:X offer=ctr:X
            """);
        var magnaSaber = parser.ParseCard("""
            card 124841010 "神伟的剑士" (Follower, clan=复仇者, cost=5, atk=6, life=6, rarity=4):
                keywords: [maneuver]
                on_enter on(self:board<Follower> other All where (prop:BaseCost <= 4 and (has trait 机械 or has trait 宴乐))):
                    mount_pilot $trigger
                on_maneuver:
                    deal 6 damage to opponent:board<Follower> All
                    deal 3 damage to opponent:leader
            """);
        var elf5a = parser.ParseCard("card 9161 \"精灵五费甲\" (Follower, clan=精灵, cost=5, atk=4, life=4, rarity=2):");
        var elf5b = parser.ParseCard("card 9162 \"精灵五费乙\" (Follower, clan=精灵, cost=5, atk=5, life=5, rarity=2):");
        var elf7 = parser.ParseCard("card 9163 \"精灵七费\" (Follower, clan=精灵, cost=7, atk=6, life=6, rarity=3):");
        var neutral4 = parser.ParseCard("card 9164 \"中立四费\" (Follower, clan=中立, cost=4, atk=3, life=3, rarity=1):");
        var mech4 = parser.ParseCard("""
            card 9166 "四费机械驾驶" (Follower, clan=复仇者, cost=4, atk=3, life=3, rarity=1):
                traits: [机械]
            """);
        var mech5 = parser.ParseCard("""
            card 9167 "五费机械干扰" (Follower, clan=复仇者, cost=5, atk=4, life=4, rarity=1):
                traits: [机械]
            """);
        var dummy = CoreCard(9168, "妖精垫子", CardKind.Follower, 1, 1);

        foreach (var d in new[] { hozumi, dynDiscover, magnaSaber, elf5a, elf5b, elf7, neutral4, mech4, mech5, dummy })
            state.RegisterCard(d);
        var discoverCatalog = new Packs.GlobalCatalog();
        foreach (var d in new[] { elf5a, elf5b, elf7, neutral4 })
            discoverCatalog.RegisterCompiledCard(d);
        state.Pool = new Packs.CardPool
        {
            PoolId = "eop-test",
            Name = "eop-test",
            Catalog = discoverCatalog,
            EnabledPackIds = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" },
        };

        // 1) 穗澄：连击不足 5 时不触发
        state.TurnNumber = 5;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        state.WriteCounter(0, state.Schema.Counter("combo"), 0);
        var ally0 = state.CreateEntity(9168, ZoneRef.Board, 0);
        var hLow = state.CreateEntity(124141010, ZoneRef.Hand, 0);
        turns.PlayCard(0, hLow, vm);
        bool lowComboNoOp = ally0.Zone == ZoneRef.Board && state.Players[0].Board.Count == 2;

        // 2) 穗澄：场上除穗澄外有 2 个随从，连击达到 5 -> 消失 2 个 -> 从牌库拉 2 个消费各异且非自身的精灵随从（5费与7费各1，留1张5费、中立、穗澄本体在牌库）
        state.Players[0].Deck.Clear();
        var dSelf = state.CreateEntity(124141010, ZoneRef.Deck, 0);
        var dNeu = state.CreateEntity(9164, ZoneRef.Deck, 0);
        var d5a = state.CreateEntity(9161, ZoneRef.Deck, 0);
        var d5b = state.CreateEntity(9162, ZoneRef.Deck, 0);
        var d7 = state.CreateEntity(9163, ZoneRef.Deck, 0);
        state.WriteCounter(0, state.Schema.Counter("combo"), 4); // 打出穗澄后为 5
        var hHigh = state.CreateEntity(124141010, ZoneRef.Hand, 0);
        turns.PlayCard(0, hHigh, vm);

        int banishedCnt = state.ReadCounter(0, state.Schema.Counter("cards_banished_by_ability"));
        var pulled = state.Players[0].Board.Where(e => e.EntityId != hHigh.EntityId).ToList();
        var pulledCosts = pulled.Select(e => e.Cost).OrderBy(x => x).ToArray();
        bool hozumiOk = banishedCnt == 2 && ally0.Zone == ZoneRef.Banished && hLow.Zone == ZoneRef.Banished
            && pulled.Count == 2 && pulledCosts.SequenceEqual(new[] { 5, 7 })
            && dSelf.Zone == ZoneRef.Deck && dNeu.Zone == ZoneRef.Deck
            && (d5a.Zone == ZoneRef.Deck ^ d5b.Zone == ZoneRef.Deck) && d7.Zone == ZoneRef.Board;

        // 3) 动态 discover ctr:X offer=ctr:X：往返 + 中文打印 + 运行时弹出 2 选 2
        string printed = AstCanonicalPrinter.PrintCard(dynDiscover);
        var reparsed = parser.ParseCard(printed);
        string zh = new ChineseCardPrinter().PrintCard(dynDiscover);
        bool dynRoundTrip = parser.Errors.Count == 0 && AstCanonicalPrinter.PrintCard(reparsed) == printed
            && zh.Contains("【发现】") && !zh.Contains("ctr:");
        state.WriteCounter(0, state.Schema.Counter("X"), 2);
        turns.PlayCard(0, state.CreateEntity(9165, ZoneRef.Hand, 0), vm);
        bool dynPendingOk = vm.Pending is { Kind: ChoiceKind.DiscoverCard, MinSelect: 2, MaxSelect: 2 }
            && vm.Pending.Candidates.Count == 2;
        if (vm.Pending != null)
        {
            vm.SubmitChoice(vm.Pending.ChoiceId, vm.Pending.Candidates.Take(2).ToArray());
            vm.StepUntilBlocked();
        }

        // 4) 神伟的剑士：未操控不可攻击；5 费机械不触发操控；4 费机械入场自动操控并打 6 扫场 + 打 3 脸
        state.Players[0].Board.Clear();
        var saber = state.CreateEntity(124841010, ZoneRef.Board, 0);
        saber.EnteredTurn = 0;
        var enemyF = state.CreateEntity(9163, ZoneRef.Board, 1); // 6/6
        int oppHp0 = state.Players[1].Leader.Life;
        var combat = new CombatResolver(state, state.Schema);
        bool blockedBeforePilot = !combat.CanAttack(saber, state.Players[1].Leader, out _);
        state.SpawnCard(9167, ZoneRef.Board, 0); // 5 费机械（干扰项）
        vm.StepUntilBlocked();
        bool ignoredCost5 = !saber.IsManeuvering && enemyF.Life == 6;
        state.SpawnCard(9166, ZoneRef.Board, 0); // 4 费机械（合格驾驶）
        vm.StepUntilBlocked();
        bool mountedAndBlasted = saber.IsManeuvering && combat.CanAttack(saber, state.Players[1].Leader, out _)
            && enemyF.Zone == ZoneRef.Cemetery && state.Players[1].Leader.Life == oppHp0 - 3;

        check("EOP-E2 穗澄按消失数动态拉牌库异费精灵随从 + 动态discover(offer=ctr:X) + 神伟的剑士操控生效",
            parser.Errors.Count == 0 && lowComboNoOp && hozumiOk && dynRoundTrip && dynPendingOk
            && blockedBeforePilot && ignoredCost5 && mountedAndBlasted,
            $"errs={parser.Errors.Count} low={lowComboNoOp} hozumi={hozumiOk}(ban={banishedCnt},costs={string.Join(",", pulledCosts)}) dyn={dynRoundTrip}/{dynPendingOk} saber={blockedBeforePilot}/{ignoredCost5}/{mountedAndBlasted}");
    }

    private static void G21_CdbBounceCounters(Action<string, bool, string> check)
    {
        var state = CoreState(2421, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var bear = parser.ParseCard("""
            card 126131020 "千日菊小熊" (Follower, clan=精灵, cost=1, atk=1, life=1, rarity=3):
                fanfare:
                    if ctr:bounce_count >= 5:
                        grant_keyword storm to $self
                last_words:
                    add_to_hand 1 #126114010
            """);
        var cosmos = parser.ParseCard("""
            card 126141010 "波斯菊之牙" (Follower, clan=精灵, cost=6, atk=5, life=6, rarity=4):
                turn_end turn=Self:
                    bounce self:board<Follower> other All
                    restore ctr:bounce_this_turn life to self:leader
                fanfare:
                    grant_keyword ambush to $self [dur=UntilEndOfOpponentTurn]
            """);
        var breeze = parser.ParseCard("""
            card 126114010 "花舞微风" (Spell, clan=精灵, cost=1, rarity=1):
                on_play:
                    bounce self:board<Follower> Random(1)
            """);
        var fairy = CoreCard(9170, "测试妖精", CardKind.Follower, 1, 1);

        foreach (var d in new[] { bear, cosmos, breeze, fairy }) state.RegisterCard(d);
        for (int i = 0; i < 6; i++)
        {
            state.CreateEntity(9170, ZoneRef.Deck, 0);
            state.CreateEntity(9170, ZoneRef.Deck, 1);
        }

        var bcKey = state.Schema.Counter("bounce_count");
        var btKey = state.Schema.Counter("bounce_this_turn");
        var stormKw = state.Schema.Keyword("storm");

        // Turn 1: 4 次单体回手 -> bounce_count = 4, bounce_this_turn = 4 -> 小熊不得疾驰
        turns.StartTurn(0, vm);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        for (int i = 0; i < 4; i++)
        {
            state.CreateEntity(9170, ZoneRef.Board, 0);
            turns.PlayCard(0, state.CreateEntity(126114010, ZoneRef.Hand, 0), vm);
            state.Players[0].Hand.Clear();
        }
        int bc4 = state.ReadCounter(0, bcKey);
        int bt4 = state.ReadCounter(0, btKey);
        var bearNoStorm = state.CreateEntity(126131020, ZoneRef.Hand, 0);
        turns.PlayCard(0, bearNoStorm, vm);
        bool fourNoStorm = bc4 == 4 && bt4 == 4 && !bearNoStorm.Keywords.Contains(stormKw);

        // 切回玩家 0 新回合：bounce_this_turn 应归零，bounce_count 保留 4
        turns.EndTurn(0, vm);
        turns.StartTurn(1, vm);
        turns.EndTurn(1, vm);
        turns.StartTurn(0, vm);
        state.Players[0].Board.Clear();
        state.Players[0].Hand.Clear();
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        bool resetTurnBounce = state.ReadCounter(0, btKey) == 0 && state.ReadCounter(0, bcKey) == 4;

        // Turn 2: 先回手 1 只（bounce_count=5, bounce_this_turn=1），再放 2 只妖精与波斯菊之牙结束回合
        // 波斯菊之牙一次回手 2 只 -> bounce_count=6（能力次数+1）, bounce_this_turn=3（离场张数+2），主战者回复 3 血
        state.CreateEntity(9170, ZoneRef.Board, 0);
        turns.PlayCard(0, state.CreateEntity(126114010, ZoneRef.Hand, 0), vm);
        state.Players[0].Hand.Clear();
        var bearStorm = state.CreateEntity(126131020, ZoneRef.Hand, 0);
        turns.PlayCard(0, bearStorm, vm);
        bool fiveGetsStorm = state.ReadCounter(0, bcKey) == 5 && bearStorm.Keywords.Contains(stormKw);

        state.CreateEntity(9170, ZoneRef.Board, 0);
        state.CreateEntity(126141010, ZoneRef.Board, 0);
        state.Players[0].Leader.Life = 10;
        turns.EndTurn(0, vm);
        bool cosmosHealed3 = state.ReadCounter(0, bcKey) == 6 && state.ReadCounter(0, btKey) == 3
            && state.Players[0].Leader.Life == 13;

        check("CDB-C1 回手计数(bounce_count/bounce_this_turn)：千日菊小熊5次疾驰与波斯菊之牙按离场张数回复",
            parser.Errors.Count == 0 && fourNoStorm && resetTurnBounce && fiveGetsStorm && cosmosHealed3,
            $"errs={parser.Errors.Count} four={fourNoStorm} reset={resetTurnBounce} five={fiveGetsStorm} cosmos={cosmosHealed3}(bc={state.ReadCounter(0, bcKey)},bt={state.ReadCounter(0, btKey)},hp={state.Players[0].Leader.Life})");
    }

    private static void G22_CdbReanimateThisTurnAndDrawTo(Action<string, bool, string> check)
    {
        var state = CoreState(2422, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var ceridwen = parser.ParseCard("""
            card 126541020 "高贵的灵使·忒露雪菈" (Follower, clan=死灵术士, cost=5, atk=3, life=3, rarity=4):
                on_reanimate turn=Self on(self:board<Follower> All):
                    buff $trigger +1/+1
                    if ctr:reanimate_this_turn >= 3:
                        grant_keyword storm to $trigger
                    else:
                        grant_keyword ward to $trigger
                fanfare:
                    reanimate(1)
                    reanimate(2)
            """);
        var rean3Spell = parser.ParseCard("""
            card 9171 "亡者召还三测试" (Spell, clan=死灵术士, cost=1):
                on_play:
                    reanimate(3)
            """);
        var valiant = parser.ParseCard("""
            card 126241010 "骁勇剑士" (Follower, clan=皇室护卫, cost=4, atk=3, life=5, rarity=4):
                aura:
                    damage_modifier TakenCap amount=3 mask=All reduce on $self
                fanfare [enhance(7)]:
                    if ctr:pp_at_play >= 7:
                        draw_to 7
                        set_cost self:hand<Follower> All where has trait 英雄 to 0 [dur=ThisTurn]
            """);
        var grace = parser.ParseCard("""
            card 126734010 "均衡的天恩" (Spell, clan=主教, cost=2, rarity=3):
                on_play:
                    draw 1
                    if count(self:board<Follower> All where has clan 主教) >= 2:
                        select self:board<Follower> Choose(2) where has clan 主教
                        grant_keyword combat_damage_by_life to $selected
            """);
        var f1 = parser.ParseCard("card 9172 \"一费亡灵\" (Follower, clan=死灵术士, cost=1, atk=1, life=1, rarity=1):");
        var f2 = parser.ParseCard("card 9173 \"二费亡灵\" (Follower, clan=死灵术士, cost=2, atk=2, life=2, rarity=1):");
        var f3 = parser.ParseCard("card 9174 \"三费亡灵\" (Follower, clan=死灵术士, cost=3, atk=3, life=3, rarity=1):");
        var bishop = parser.ParseCard("card 9175 \"一攻五血主教\" (Follower, clan=主教, cost=2, atk=1, life=5, rarity=1):");
        var enemyBig = CoreCard(9176, "六六靶子", CardKind.Follower, 6, 6);

        foreach (var d in new[] { ceridwen, rean3Spell, valiant, grace, f1, f2, f3, bishop, enemyBig })
            state.RegisterCard(d);
        for (int i = 0; i < 12; i++)
        {
            state.CreateEntity(9172, ZoneRef.Deck, 0);
            state.CreateEntity(9172, ZoneRef.Deck, 1);
        }

        // 1) C2：准备 1/2/3 费破坏记录
        turns.StartTurn(0, vm);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        foreach (int cid in new[] { 9172, 9173, 9174 })
        {
            var tmp = state.CreateEntity(cid, ZoneRef.Board, 0);
            state.DestroyEntity(tmp);
        }
        vm.StepUntilBlocked();

        var wardKw = state.Schema.Keyword("ward");
        var stormKw = state.Schema.Keyword("storm");
        var reanKey = state.Schema.Counter("reanimate_this_turn");

        // 打出忒露雪菈：reanimate(1) & reanimate(2) 为本回合第 1、2 个 -> 均获得 +1/+1 与守护，无疾驰
        turns.PlayCard(0, state.CreateEntity(126541020, ZoneRef.Hand, 0), vm);
        var r1 = state.Players[0].Board.FirstOrDefault(e => e.Def?.CardId == 9172);
        var r2 = state.Players[0].Board.FirstOrDefault(e => e.Def?.CardId == 9173);
        bool firstTwoWard = state.ReadCounter(0, reanKey) == 2
            && r1 != null && r1.Attack == 2 && r1.Life == 2 && r1.Keywords.Contains(wardKw) && !r1.Keywords.Contains(stormKw)
            && r2 != null && r2.Attack == 3 && r2.Life == 3 && r2.Keywords.Contains(wardKw) && !r2.Keywords.Contains(stormKw);

        // 本回合第 3 个亡者召还 -> +1/+1 与疾驰（无守护）
        turns.PlayCard(0, state.CreateEntity(9171, ZoneRef.Hand, 0), vm);
        var r3 = state.Players[0].Board.FirstOrDefault(e => e.Def?.CardId == 9174);
        bool thirdStorm = state.ReadCounter(0, reanKey) == 3
            && r3 != null && r3.Attack == 4 && r3.Life == 4 && r3.Keywords.Contains(stormKw) && !r3.Keywords.Contains(wardKw);

        // 2) C3：draw_to 7 往返 + 中文打印 + 手牌不足时抽满 7 / 已超 7 时不抽
        string vPrinted = AstCanonicalPrinter.PrintCard(valiant);
        var vReparsed = parser.ParseCard(vPrinted);
        string vZh = new ChineseCardPrinter().PrintCard(valiant);
        bool drawToSyntax = parser.Errors.Count == 0 && vPrinted.Contains("draw_to 7")
            && AstCanonicalPrinter.PrintCard(vReparsed) == vPrinted && vZh.Contains("直至手牌数为7张");

        state.Players[0].Board.Clear();
        state.Players[0].Hand.Clear();
        state.CreateEntity(9172, ZoneRef.Hand, 0);
        state.CreateEntity(9172, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 7);
        turns.PlayCard(0, state.CreateEntity(126241010, ZoneRef.Hand, 0), vm);
        bool drewToSeven = state.Players[0].Hand.Count == 7;

        // 手牌已有 8 张（加骁勇剑士共 9 张，打出后剩 8 张 >= 7）：不应再抽牌
        state.CreateEntity(9172, ZoneRef.Hand, 0);
        int deckBeforeOver = state.Players[0].Deck.Count;
        state.WriteCounter(0, state.Schema.Counter("pp"), 7);
        turns.PlayCard(0, state.CreateEntity(126241010, ZoneRef.Hand, 0), vm);
        bool noOverdraw = state.Players[0].Hand.Count == 8 && state.Players[0].Deck.Count == deckBeforeOver;

        // 3) 均衡的天恩：2 个 1/5 主教随从获得 combat_damage_by_life，攻击 6/6 应打 5 血（剩 1 血）而非 1 血
        state.Players[0].Board.Clear();
        state.Players[0].Hand.Clear();
        var b1 = state.CreateEntity(9175, ZoneRef.Board, 0); b1.EnteredTurn = 0;
        var b2 = state.CreateEntity(9175, ZoneRef.Board, 0); b2.EnteredTurn = 0;
        var targetBig = state.CreateEntity(9176, ZoneRef.Board, 1);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, state.CreateEntity(126734010, ZoneRef.Hand, 0), vm);
        if (vm.Pending != null)
        {
            vm.SubmitChoice(vm.Pending.ChoiceId, new[] { b1.EntityId, b2.EntityId });
            vm.StepUntilBlocked();
        }
        bool hasLifeDmg = b1.Keywords.Contains(state.Schema.Keyword("combat_damage_by_life"))
            && b2.Keywords.Contains(state.Schema.Keyword("combat_damage_by_life"));
        new CombatResolver(state, state.Schema).ExecuteCombat(b1, targetBig, vm);
        bool dealtByLife = targetBig.Life == 1;

        check("CDB-C2/C3 亡者召还本回合计数(1-2守护/3+疾驰) + draw_to 7 + 均衡的天恩以血量交战",
            parser.Errors.Count == 0 && firstTwoWard && thirdStorm && drawToSyntax && drewToSeven && noOverdraw && hasLifeDmg && dealtByLife,
            $"errs={parser.Errors.Count} r12={firstTwoWard} r3={thirdStorm} syn={drawToSyntax} d7={drewToSeven} over={noOverdraw} grace={hasLifeDmg}/{dealtByLife}(life={targetBig.Life})");
    }

    private static void G23_EaaLootFusedAndPlayedLastOwnTurn(Action<string, bool, string> check)
    {
        var state = CoreState(2423, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var scout = parser.ParseCard("""
            card 127211010 "大洋斥候" (Follower, clan=皇室护卫, cost=1, atk=1, life=1, rarity=2):
                fanfare:
                    if (count(self:hand<Card> history=PlayedThisMatch All where has trait 财宝) + count(self:hand<Card> history=FusedThisMatch All where has trait 财宝)) >= 7:
                        add_to_hand 1 #900211370
                    else:
                        add_to_hand 1 #900211060
            """);
        var barbaros = parser.ParseCard("""
            card 127241010 "出航的罪人·芭芭萝丝" (Follower, clan=皇室护卫, cost=4, atk=5, life=3, rarity=4):
                fuse: any:board All where has trait 财宝
                on_fuse:
                    grant_keyword free_evolve to $self
                fanfare:
                    add_to_hand 1 #900211370
                    if (count(self:hand<Card> history=PlayedThisMatch All where has trait 财宝) + count(self:hand<Card> history=FusedThisMatch All where has trait 财宝)) >= 7:
                        counter pp by 3
                fanfare [enhance(7)]:
                    if ctr:pp_at_play >= 7:
                        grant_keyword storm to $self
            """);
        var raider = parser.ParseCard("""
            card 127421010 "毁坏的袭击者" (Follower, clan=龙, cost=3, atk=3, life=2, rarity=2):
                fanfare:
                    if count(self:hand<Card> history=PlayedLastOwnTurn All where has trait 八狱) > 0:
                        grant_keyword rush to $self
                        gain_max_pp 1
            """);
        var antemaria = parser.ParseCard("""
            card 127441010 "游猎的罪人·安媞马丽亚" (Follower, clan=龙, cost=7, atk=8, life=5, rarity=4):
                keywords: [rush]
                fanfare:
                    if count(self:hand<Card> history=PlayedLastOwnTurn All where has trait 八狱) > 0:
                        grant_keyword storm to $self
                        grant_keyword drain to $self
            """);
        var lootSpell = parser.ParseCard("""
            card 9180 "财宝测试法术" (Spell, clan=皇室护卫, cost=1, rarity=1):
                traits: [财宝]
                on_play:
                    restore 1 life to self:leader
            """);
        var plainSpell = parser.ParseCard("""
            card 9181 "普通干扰法术" (Spell, clan=皇室护卫, cost=1, rarity=1):
                on_play:
                    restore 1 life to self:leader
            """);
        var condemnedSpell = parser.ParseCard("""
            card 9182 "八狱测试法术" (Spell, clan=龙, cost=1, rarity=1):
                traits: [八狱]
                on_play:
                    restore 1 life to self:leader
            """);
        var boots = CoreCard(900211060, "黄金之靴", CardKind.Spell, 0, 0);
        var flag = CoreCard(900211370, "战栗的海贼旗", CardKind.Spell, 0, 0);
        var filler = CoreCard(9183, "牌库垫牌", CardKind.Follower, 1, 1);

        foreach (var d in new[] { scout, barbaros, raider, antemaria, lootSpell, plainSpell, condemnedSpell, boots, flag, filler })
            state.RegisterCard(d);
        for (int i = 0; i < 12; i++)
        {
            state.CreateEntity(9183, ZoneRef.Deck, 0);
            state.CreateEntity(9183, ZoneRef.Deck, 1);
        }

        // === A1：PlayedThisMatch + FusedThisMatch ===
        turns.StartTurn(0, vm);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var barbHand = state.CreateEntity(127241010, ZoneRef.Hand, 0);
        // 融合 3 张财宝卡进芭芭萝丝 + 打出 3 张财宝法术 + 1 张非财宝干扰法术 -> 合计 6 张 (< 7)
        var mats = new[]
        {
            state.CreateEntity(9180, ZoneRef.Hand, 0),
            state.CreateEntity(9180, ZoneRef.Hand, 0),
            state.CreateEntity(9180, ZoneRef.Hand, 0),
        };
        bool fused3 = turns.FuseCards(0, barbHand, mats, vm);
        for (int i = 0; i < 3; i++) turns.PlayCard(0, state.CreateEntity(9180, ZoneRef.Hand, 0), vm);
        turns.PlayCard(0, state.CreateEntity(9181, ZoneRef.Hand, 0), vm);
        state.Players[0].Hand.RemoveAll(e => e.EntityId != barbHand.EntityId);
        turns.PlayCard(0, state.CreateEntity(127211010, ZoneRef.Hand, 0), vm);
        bool sixGivesBoots = state.Players[0].Hand.Any(e => e.Def?.CardId == 900211060)
            && !state.Players[0].Hand.Any(e => e.Def?.CardId == 900211370);

        // 再打出 1 张财宝法术 -> 合计 4 打出 + 3 融合 = 7 张 (>= 7) -> 大洋斥候给海贼旗，芭芭萝丝回 3 PP
        turns.PlayCard(0, state.CreateEntity(9180, ZoneRef.Hand, 0), vm);
        state.Players[0].Hand.RemoveAll(e => e.EntityId != barbHand.EntityId);
        turns.PlayCard(0, state.CreateEntity(127211010, ZoneRef.Hand, 0), vm);
        bool sevenGivesFlag = state.Players[0].Hand.Any(e => e.Def?.CardId == 900211370);
        state.WriteCounter(0, state.Schema.Counter("max_pp"), 10);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, barbHand, vm); // 花 4 费剩 1 费，满足 >=7 回 3 费 -> 4 费
        bool barbRecovered3 = state.ReadCounter(0, state.Schema.Counter("pp")) == 4;

        // === A2：PlayedLastOwnTurn ===
        // Turn 1 没打过八狱卡 -> Turn 2 打出毁坏的袭击者不得突进、不涨费
        turns.EndTurn(0, vm);
        turns.StartTurn(1, vm);
        turns.EndTurn(1, vm);
        turns.StartTurn(0, vm);
        state.Players[0].Board.Clear();
        state.Players[0].Hand.Clear();
        state.WriteCounter(0, state.Schema.Counter("max_pp"), 5);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var raiderMiss = state.CreateEntity(127421010, ZoneRef.Hand, 0);
        turns.PlayCard(0, raiderMiss, vm);
        bool noCondemnedLastTurn = !raiderMiss.Keywords.Contains(state.Schema.Keyword("rush"))
            && state.ReadCounter(0, state.Schema.Counter("max_pp")) == 5;

        // Turn 2 打出 1 张八狱法术，然后切到 Turn 3（空场）-> 毁坏的袭击者得突进+涨费，安媞马丽亚得疾驰+吸血
        turns.PlayCard(0, state.CreateEntity(9182, ZoneRef.Hand, 0), vm);
        turns.EndTurn(0, vm);
        turns.StartTurn(1, vm);
        turns.EndTurn(1, vm);
        turns.StartTurn(0, vm);
        state.Players[0].Board.Clear();
        state.Players[0].Hand.Clear();
        state.WriteCounter(0, state.Schema.Counter("max_pp"), 5);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var raiderHit = state.CreateEntity(127421010, ZoneRef.Hand, 0);
        turns.PlayCard(0, raiderHit, vm);
        bool hitCondemnedLastTurn = raiderHit.Keywords.Contains(state.Schema.Keyword("rush"))
            && state.ReadCounter(0, state.Schema.Counter("max_pp")) == 6;

        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var anteHit = state.CreateEntity(127441010, ZoneRef.Hand, 0);
        turns.PlayCard(0, anteHit, vm);
        bool anteStormDrain = anteHit.Keywords.Contains(state.Schema.Keyword("storm"))
            && anteHit.Keywords.Contains(state.Schema.Keyword("drain"));

        // Turn 3 没打八狱卡 -> Turn 4 再次失效
        turns.EndTurn(0, vm);
        turns.StartTurn(1, vm);
        turns.EndTurn(1, vm);
        turns.StartTurn(0, vm);
        state.Players[0].Board.Clear();
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var raiderExpired = state.CreateEntity(127421010, ZoneRef.Hand, 0);
        turns.PlayCard(0, raiderExpired, vm);
        bool expiredNextTurn = !raiderExpired.Keywords.Contains(state.Schema.Keyword("rush"));

        check("EAA-A1/A2 财宝融合+使用合计7张(FusedThisMatch+PlayedThisMatch) + 上回合八狱(PlayedLastOwnTurn)",
            parser.Errors.Count == 0 && fused3 && sixGivesBoots && sevenGivesFlag && barbRecovered3
            && noCondemnedLastTurn && hitCondemnedLastTurn && anteStormDrain && expiredNextTurn,
            $"errs={parser.Errors.Count} fuse={fused3} loot6={sixGivesBoots} loot7={sevenGivesFlag}/{barbRecovered3} lastTurn={noCondemnedLastTurn}/{hitCondemnedLastTurn}/{anteStormDrain}/{expiredNextTurn}");
    }

    private static void G24_EaaTransformCountWimaelAndDeckRule(Action<string, bool, string> check)
    {
        var state = CoreState(2424, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var chaosAngel = parser.ParseCard("""
            card 127041020 "混沌天使" (Follower, clan=中立, cost=6, atk=5, life=5, rarity=4):
                keywords: [ward]
                fanfare:
                    if ctr:transform_count > 0:
                        transform opponent:board<Follower> All into #900141210
                    else:
                        select opponent:board<Follower> Choose(1)
                        transform $selected into #900141210
            """);
        var wimael = parser.ParseCard("""
            card 127141020 "香风执行者·威默尔" (Follower, clan=精灵, cost=8, atk=4, life=4, rarity=4):
                on_return_to_hand zone=Hand turn=Self on(any:hand<Card> All):
                    reduce_cost $self by 1
            """);
        var bounceSpell = parser.ParseCard("""
            card 9184 "回手测试法术" (Spell, clan=精灵, cost=1):
                on_play:
                    bounce self:board<Follower> Random(1)
            """);
        var ironforged = parser.ParseCard("""
            card 127831010 "熔铁亲信" (Follower, clan=复仇者, cost=2, atk=2, life=1, rarity=3):
                keywords: [rush]
                fanfare:
                    if distinct(self:deck<Card> All where not has trait 八狱) == count(self:deck<Card> All where not has trait 八狱):
                        tutor self:deck<Follower> Random(1) where prop:Cost == 1
            """);
        var sheep = CoreCard(900141210, "堕天使羊", CardKind.Follower, 1, 1);
        var enemy1 = CoreCard(9185, "敌方随从甲", CardKind.Follower, 4, 4);
        var enemy2 = CoreCard(9186, "敌方随从乙", CardKind.Follower, 5, 5);
        var condDup = parser.ParseCard("""
            card 9187 "八狱重复卡" (Follower, clan=复仇者, cost=3, atk=3, life=3, rarity=1):
                traits: [八狱]
            """);
        var oneDrop = parser.ParseCard("card 9188 \"一费随从\" (Follower, clan=复仇者, cost=1, atk=1, life=1, rarity=1):");
        var nonCondDup = parser.ParseCard("card 9189 \"非八狱重复卡\" (Follower, clan=复仇者, cost=2, atk=2, life=2, rarity=1):");

        foreach (var d in new[] { chaosAngel, wimael, bounceSpell, ironforged, sheep, enemy1, enemy2, condDup, oneDrop, nonCondDup })
            state.RegisterCard(d);

        // 1) 混沌天使 transform_count：第 1 次单体变身（仅 A 变羊，B 不变），第 2 次敌方全体变身（B 与 C 全变羊）
        state.TurnNumber = 6;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var eA = state.CreateEntity(9185, ZoneRef.Board, 1);
        var eB = state.CreateEntity(9186, ZoneRef.Board, 1);
        turns.PlayCard(0, state.CreateEntity(127041020, ZoneRef.Hand, 0), vm);
        if (vm.Pending != null)
        {
            vm.SubmitChoice(vm.Pending.ChoiceId, new[] { eA.EntityId });
            vm.StepUntilBlocked();
        }
        bool firstSingleTransform = state.ReadCounter(0, state.Schema.Counter("transform_count")) == 1
            && eA.Def?.CardId == 900141210 && eB.Def?.CardId == 9186;

        var eC = state.CreateEntity(9185, ZoneRef.Board, 1);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(127041020, ZoneRef.Hand, 0), vm);
        bool secondAllTransform = state.ReadCounter(0, state.Schema.Counter("transform_count")) == 2
            && eB.Def?.CardId == 900141210 && eC.Def?.CardId == 900141210;

        // 2) 香风执行者·威默尔：在手牌中监听己方回合回手，8 费 -> 7 费
        var wHand = state.CreateEntity(127141020, ZoneRef.Hand, 0);
        state.CreateEntity(9188, ZoneRef.Board, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, state.CreateEntity(9184, ZoneRef.Hand, 0), vm);
        bool wimaelReduced = wHand.Cost == 7;

        // 3) no duplicates in self:deck 冒号语法修复 + 熔铁亲信「除八狱外无重复」双向验证
        var deckRuleAbs = parser.ParseAbilities("on_play:\n    if no duplicates in self:deck:\n        draw 1");
        bool colonRuleOk = parser.Errors.Count == 0 && deckRuleAbs.Count == 1;

        state.Players[0].Deck.Clear();
        state.Players[0].Hand.Clear();
        state.CreateEntity(9187, ZoneRef.Deck, 0);
        state.CreateEntity(9187, ZoneRef.Deck, 0); // 两张同名八狱卡（允许）
        var targetOne = state.CreateEntity(9188, ZoneRef.Deck, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, state.CreateEntity(127831010, ZoneRef.Hand, 0), vm);
        bool ironTutoredWithCondDup = targetOne.Zone == ZoneRef.Hand;

        // 加入两张同名非八狱卡 -> 不满足条件，不检索
        var targetOne2 = state.CreateEntity(9188, ZoneRef.Deck, 0);
        state.CreateEntity(9189, ZoneRef.Deck, 0);
        state.CreateEntity(9189, ZoneRef.Deck, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, state.CreateEntity(127831010, ZoneRef.Hand, 0), vm);
        bool ironBlockedWithNonCondDup = targetOne2.Zone == ZoneRef.Deck;

        check("EAA 混沌天使变身计数(单→全) + 威默尔在手回手减费 + no duplicates in self:deck + 熔铁亲信",
            parser.Errors.Count == 0 && firstSingleTransform && secondAllTransform && wimaelReduced
            && colonRuleOk && ironTutoredWithCondDup && ironBlockedWithNonCondDup,
            $"errs={parser.Errors.Count} tr={firstSingleTransform}/{secondAllTransform} wimael={wimaelReduced}(cost={wHand.Cost}) rule={colonRuleOk} iron={ironTutoredWithCondDup}/{ironBlockedWithNonCondDup}");
    }

    private static void G25_HorHasNecromancyAndHasEarthRite(Action<string, bool, string> check)
    {
        var state = CoreState(2425, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);
        var minthe = parser.ParseCard("""
            card 129541030 "死亡摇篮·命忒" (Follower, clan=死灵术士, cost=2, atk=2, life=2, rarity=4):
                fanfare:
                    burial_rite 1 -> $b
                    if count($b) > 0:
                        tutor self:deck<Follower> Random(1) where is HasNecromancy
            """);
        var pact = parser.ParseCard("""
            card 129314020 "与使魔的契约" (Spell, clan=巫师, cost=1, rarity=1):
                on_play:
                    tutor self:deck<Follower> Random(1) where is HasEarthRite
                    summon 1 #900311120
            """);
        var crystalWitch = parser.ParseCard("""
            card 127321020 "水晶魔女" (Follower, clan=巫师, cost=6, atk=4, life=3, rarity=4):
                fanfare:
                    deal 4 damage to opponent:board<Follower> All
                    if ctr:earth_sigil >= 2:
                        pay earth_sigil(2):
                            reduce_cost self:hand<Follower> Random(2) where is HasEarthRite by 4
            """);
        var necFollower = parser.ParseCard("""
            card 9190 "唤灵随从正例" (Follower, clan=死灵术士, cost=3, atk=3, life=3, rarity=2):
                fanfare:
                    pay shadow(4):
                        evolve $self
            """);
        var shadowGainOnly = parser.ParseCard("""
            card 9191 "纯加墓随从干扰" (Follower, clan=死灵术士, cost=2, atk=2, life=2, rarity=1):
                fanfare:
                    gain_shadows 2
            """);
        var necSpell = parser.ParseCard("""
            card 9192 "唤灵法术干扰" (Spell, clan=死灵术士, cost=2, rarity=1):
                on_play:
                    pay shadow(4):
                        draw 1
            """);
        var erFollower = parser.ParseCard("""
            card 9193 "土秘随从正例" (Follower, clan=巫师, cost=6, atk=4, life=4, rarity=2):
                fanfare:
                    pay earth_sigil(2):
                        draw 1
            """);
        var sigilProducerOnly = parser.ParseCard("""
            card 9194 "纯产土随从干扰" (Follower, clan=巫师, cost=6, atk=4, life=4, rarity=1):
                fanfare:
                    gain_earth_sigil 2
            """);
        var golem = CoreCard(900311120, "小使魔", CardKind.Follower, 1, 1);
        var fodder = CoreCard(9195, "葬送祭品", CardKind.Follower, 1, 1);

        foreach (var d in new[] { minthe, pact, crystalWitch, necFollower, shadowGainOnly, necSpell, erFollower, sigilProducerOnly, golem, fodder })
            state.RegisterCard(d);

        // 1) 语法糖 has necromancy / has earth_rite 与中文打印检查
        var sugarNec = parser.ParseAbilities("on_play:\n    tutor self:deck<Follower> Random(1) where has necromancy");
        var sugarEr = parser.ParseAbilities("on_play:\n    tutor self:deck<Follower> Random(1) where has earth_rite");
        string mintheZh = new ChineseCardPrinter().PrintCard(minthe);
        string pactZh = new ChineseCardPrinter().PrintCard(pact);
        bool syntaxOk = parser.Errors.Count == 0 && sugarNec.Count == 1 && sugarEr.Count == 1
            && mintheZh.Contains("【唤灵】") && pactZh.Contains("【土之秘术】")
            && !mintheZh.Contains("HasNecromancy") && !pactZh.Contains("HasEarthRite");

        // 2) 死亡摇篮·命忒：葬送 1 只，仅从牌库检索出唤灵随从（忽略纯加墓随从与唤灵法术）
        state.TurnNumber = 6;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var dNec = state.CreateEntity(9190, ZoneRef.Deck, 0);
        var dNoNec = state.CreateEntity(9191, ZoneRef.Deck, 0);
        var dNecSpell = state.CreateEntity(9192, ZoneRef.Deck, 0);
        var buryTarget = state.CreateEntity(9195, ZoneRef.Hand, 0);
        turns.PlayCard(0, state.CreateEntity(129541030, ZoneRef.Hand, 0), vm);
        if (vm.Pending != null)
        {
            vm.SubmitChoice(vm.Pending.ChoiceId, new[] { buryTarget.EntityId });
            vm.StepUntilBlocked();
        }
        bool mintheOk = dNec.Zone == ZoneRef.Hand && dNoNec.Zone == ZoneRef.Deck && dNecSpell.Zone == ZoneRef.Deck;

        // 3) 与使魔的契约：仅从牌库检索出土秘随从（忽略纯产土随从）
        state.Players[0].Deck.Clear();
        state.Players[0].Hand.Clear();
        var dEr = state.CreateEntity(9193, ZoneRef.Deck, 0);
        var dSigilOnly = state.CreateEntity(9194, ZoneRef.Deck, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(129314020, ZoneRef.Hand, 0), vm);
        bool pactOk = dEr.Zone == ZoneRef.Hand && dSigilOnly.Zone == ZoneRef.Deck;

        // 4) 水晶魔女：手牌里只有土秘随从减 4 费（6 -> 2），纯产土随从保持 6 费
        var sigilAmulet = parser.ParseCard("""
            card 9196 "测试土之印" (Amulet, clan=巫师, cost=1, rarity=1):
                traits: [土之印]
            """);
        state.RegisterCard(sigilAmulet);
        state.Players[0].Board.Clear();
        state.Players[0].Hand.Clear();
        var sigilEnt = state.CreateEntity(9196, ZoneRef.Board, 0);
        sigilEnt.Counters[state.Schema.Counter("earth_sigil")] = 2;
        var hEr = state.CreateEntity(9193, ZoneRef.Hand, 0);
        var hSigilOnly = state.CreateEntity(9194, ZoneRef.Hand, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(127321020, ZoneRef.Hand, 0), vm);
        bool witchOk = hEr.Cost == 2 && hSigilOnly.Cost == 6;

        check("HOR-H1 HasNecromancy/HasEarthRite：命忒精准检索唤灵随从、使魔契约与水晶魔女精准筛土秘随从",
            parser.Errors.Count == 0 && syntaxOk && mintheOk && pactOk && witchOk,
            $"errs={parser.Errors.Count} syn={syntaxOk} minthe={mintheOk} pact={pactOk} witch={witchOk}(er={hEr.Cost},plain={hSigilOnly.Cost})");
    }

    private static void G26_DamageModifierChargesMaxIncomingAndUniqueGrant(Action<string, bool, string> check)
    {
        var state = CoreState(2426, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);

        // 1) 单次免伤 (charges=1, TakenCap amount=0，如露莉亚/不屈的妖精勇者) + 单次减伤 (charges=1, TakenDelta amount=2，如斯卡塔赫)
        var lyria = parser.ParseCard("""
            card 109031010 "苍蓝少女·露莉亚" (Follower, clan=中立, cost=2, atk=1, life=1, rarity=3):
                fanfare:
                    damage_modifier TakenCap amount=0 charges=1 mask=All reduce on $self
            """);
        var scathacha = parser.ParseCard("""
            card 109431010 "护国真龙·斯卡塔赫" (Follower, clan=龙, cost=5, atk=5, life=5, rarity=3):
                fanfare:
                    damage_modifier TakenDelta amount=2 charges=1 mask=All reduce on self:leader
            """);
        // 2) 阈值免伤 (max_incoming=2, TakenCap amount=0，如神殿的狂鬼「受到2点以下的伤害皆转变为0」)
        var ogre = parser.ParseCard("""
            card 106721030 "神殿的狂鬼" (Follower, clan=主教, cost=3, atk=2, life=3, rarity=2):
                aura:
                    damage_modifier TakenCap amount=0 max_incoming=2 mask=All reduce on $self
            """);
        // 3) 主战者能力不可重复叠加 (unique="book_mage"，如麦哲佩恩/机学魔导书士)
        var bookMage = parser.ParseCard("""
            card 113321020 "机学魔导书士" (Follower, clan=巫师, cost=3, atk=2, life=3, rarity=2):
                fanfare:
                    grant_ability to self:leader unique="book_mage":
                        turn_end turn=Self:
                            deal 2 damage to opponent:leader
            """);

        foreach (var d in new[] { lyria, scathacha, ogre, bookMage }) state.RegisterCard(d);
        var combat = new CombatResolver(state, state.Schema);

        string lyriaPrinted = AstCanonicalPrinter.PrintCard(lyria);
        string ogrePrinted = AstCanonicalPrinter.PrintCard(ogre);
        string magePrinted = AstCanonicalPrinter.PrintCard(bookMage);
        bool roundTripOk = parser.Errors.Count == 0
            && AstCanonicalPrinter.PrintCard(parser.ParseCard(lyriaPrinted)) == lyriaPrinted
            && AstCanonicalPrinter.PrintCard(parser.ParseCard(ogrePrinted)) == ogrePrinted
            && AstCanonicalPrinter.PrintCard(parser.ParseCard(magePrinted)) == magePrinted
            && new ChineseCardPrinter().PrintCard(lyria).Contains("下一次")
            && new ChineseCardPrinter().PrintCard(ogre).Contains("2点以下的")
            && new ChineseCardPrinter().PrintCard(bookMage).Contains("不可重复叠加");

        state.TurnNumber = 4;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var eLyria = state.CreateEntity(109031010, ZoneRef.Hand, 0);
        turns.PlayCard(0, eLyria, vm);

        // 0 点伤害不消耗护盾；第 1 次 5 点伤害变为 0 并消耗护盾；第 2 次 1 点伤害正常击杀
        combat.ApplyDamage(eLyria, 0, 1, vm);
        combat.ApplyDamage(eLyria, 5, 1, vm);
        state.ProcessStateBasedActions();
        bool lyriaSurvivedFirst = eLyria.Zone == ZoneRef.Board && eLyria.Life == 1;
        combat.ApplyDamage(eLyria, 1, 1, vm);
        state.ProcessStateBasedActions();
        bool lyriaDiedSecond = eLyria.Zone == ZoneRef.Cemetery;

        // 斯卡塔赫：主战者下一次受到的伤害 -2（5 伤 -> 3 伤，消耗后再次 5 伤 -> 5 伤）
        int leaderHp0 = state.Players[0].Leader.Life;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(109431010, ZoneRef.Hand, 0), vm);
        combat.ApplyDamage(state.Players[0].Leader, 5, 1, vm);
        bool scathFirst = state.Players[0].Leader.Life == leaderHp0 - 3;
        combat.ApplyDamage(state.Players[0].Leader, 5, 1, vm);
        bool scathSecond = state.Players[0].Leader.Life == leaderHp0 - 8;

        // 神殿的狂鬼：1 伤和 2 伤均变为 0（满血 3），3 伤正常打死
        var eOgre = state.CreateEntity(106721030, ZoneRef.Board, 0);
        combat.ApplyDamage(eOgre, 1, 1, vm);
        combat.ApplyDamage(eOgre, 2, 1, vm);
        state.ProcessStateBasedActions();
        bool ogreIgnoredSmall = eOgre.Zone == ZoneRef.Board && eOgre.Life == 3;
        combat.ApplyDamage(eOgre, 3, 1, vm);
        state.ProcessStateBasedActions();
        bool ogreTookThree = eOgre.Zone == ZoneRef.Cemetery;

        // 机学魔导书士：连续打出 2 张，回合结束时只触发 1 次（打 2 伤而非 4 伤）
        int oppHp0 = state.Players[1].Leader.Life;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(113321020, ZoneRef.Hand, 0), vm);
        turns.PlayCard(0, state.CreateEntity(113321020, ZoneRef.Hand, 0), vm);
        turns.EndTurn(0, vm);
        bool uniqueNoStack = state.Players[1].Leader.Life == oppHp0 - 2;

        check("错误清单引擎支持 G26：单次免伤/减伤(charges=1) + 阈值免伤(max_incoming=2) + 主战者唯一授予(unique)",
            parser.Errors.Count == 0 && roundTripOk && lyriaSurvivedFirst && lyriaDiedSecond
            && scathFirst && scathSecond && ogreIgnoredSmall && ogreTookThree && uniqueNoStack,
            $"errs={parser.Errors.Count} rt={roundTripOk} lyria={lyriaSurvivedFirst}/{lyriaDiedSecond} scath={scathFirst}/{scathSecond} ogre={ogreIgnoredSmall}/{ogreTookThree} uniq={uniqueNoStack}");
    }

    private static void G27_CombatEventsAndReanimateOptions(Action<string, bool, string> check)
    {
        var state = CoreState(2427, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);

        // 1) on_attack_destroy（芬里尔/雪原战士/秘传拔刀者/刀神·欧克托）
        var fenrir = parser.ParseCard("""
            card 106621020 "芬里尔" (Follower, clan=吸血鬼, cost=6, atk=4, life=5, rarity=2):
                on_attack_destroy turn=Self:
                    deal 2 damage to opponent:leader
            """);
        // 2) on_attacked（狮中豪杰「受到攻击时获得+1/+1」）
        var lion = parser.ParseCard("""
            card 105021030 "狮中豪杰" (Follower, clan=中立, cost=2, atk=1, life=2, rarity=2):
                on_attacked:
                    buff $self +1/+1
            """);
        // 3) on_attack_damage（冥守之巅·艾夏「当自己的其他随从对敌方的主战者进行攻击并给予敌方的主战者伤害时」）
        var aisha = parser.ParseCard("""
            card 113541020 "冥守之巅·艾夏" (Follower, clan=死灵术士, cost=4, atk=4, life=3, rarity=4):
                on_attack_damage on(self:board<Follower> other All) vs(opponent:leader):
                    if not is AttackedThisTurn($self) and not is Evolved($self):
                        pay shadow(8):
                            evolve $self
            """);
        // 4) 双方亡者召还 & 条件过滤亡者召还（强制轮回 & 卓异巫妖·黑利欧）
        var reincarnation = parser.ParseCard("""
            card 117534010 "强制轮回" (Spell, clan=死灵术士, cost=2, rarity=3):
                on_play:
                    reanimate(3)
                    reanimate(3) [owner=Opponent]
                    reanimate(4) where base_card_id != 106621020
            """);
        var smallEnemy = CoreCard(9201, "二二步兵", CardKind.Follower, 2, 2);
        var bigEnemy = CoreCard(9202, "五五巨兵", CardKind.Follower, 5, 5);
        var cost4Ally = parser.ParseCard("card 9203 \"四费亡灵\" (Follower, cost=4, atk=4, life=4):");

        foreach (var d in new[] { fenrir, lion, aisha, reincarnation, smallEnemy, bigEnemy, cost4Ally })
            state.RegisterCard(d);

        string reincPrinted = AstCanonicalPrinter.PrintCard(reincarnation);
        bool reincRt = parser.Errors.Count == 0
            && AstCanonicalPrinter.PrintCard(parser.ParseCard(reincPrinted)) == reincPrinted
            && new ChineseCardPrinter().PrintCard(reincarnation).Contains("使敌方发动【亡者召还】3");

        var combat = new CombatResolver(state, state.Schema);
        state.ActivePlayer = 0;
        vm.CurrentTurnOwner = 0;

        // A) 芬里尔攻击 2/2 并存活 -> 触发 on_attack_destroy 打 2 脸；随后与 5/5 同归于尽 -> 不触发！
        int oppHp0 = state.Players[1].Leader.Life;
        var eFenrir = state.CreateEntity(106621020, ZoneRef.Board, 0); eFenrir.EnteredTurn = 0;
        var eSmall = state.CreateEntity(9201, ZoneRef.Board, 1);
        combat.ExecuteCombat(eFenrir, eSmall, vm);
        bool killSurvivedFired = eFenrir.Zone == ZoneRef.Board && eFenrir.Life == 3
            && state.Players[1].Leader.Life == oppHp0 - 2;

        eFenrir.AttacksThisTurn = 0;
        var eBig = state.CreateEntity(9202, ZoneRef.Board, 1); eBig.Life = 4;
        combat.ExecuteCombat(eFenrir, eBig, vm);
        bool mutualDeathNoFire = eFenrir.Zone == ZoneRef.Cemetery && eBig.Zone == ZoneRef.Cemetery
            && state.Players[1].Leader.Life == oppHp0 - 2;

        // B) 狮中豪杰：被 2/2 攻击时先 +1/+1 变 2/3，反杀 2/2 并以 2/1 存活；自己主动攻击时不触发 on_attacked
        var eLion = state.CreateEntity(105021030, ZoneRef.Board, 1); eLion.EnteredTurn = 0;
        var eAttacker = state.CreateEntity(9201, ZoneRef.Board, 0); eAttacker.EnteredTurn = 0;
        combat.ExecuteCombat(eAttacker, eLion, vm);
        bool lionBuffedWhenAttacked = eLion.Zone == ZoneRef.Board && eLion.Attack == 2 && eLion.Life == 1
            && eAttacker.Zone == ZoneRef.Cemetery;
        var eTarget = state.CreateEntity(9202, ZoneRef.Board, 0);
        state.ActivePlayer = 1; vm.CurrentTurnOwner = 1;
        combat.ExecuteCombat(eLion, eTarget, vm);
        bool lionNotBuffedWhenAttacking = eLion.Zone == ZoneRef.Cemetery && eTarget.Life == 3;

        // C) 冥守之巅·艾夏：己方其他随从攻击敌方随从不触发；攻击敌方主战者造成伤害时消耗 8 墓进化
        state.Players[0].Board.Clear();
        state.Players[1].Board.Clear();
        state.ActivePlayer = 0; vm.CurrentTurnOwner = 0;
        state.WriteCounter(0, state.Schema.Counter("shadow"), 8);
        var eAisha = state.CreateEntity(113541020, ZoneRef.Board, 0); eAisha.EnteredTurn = 0;
        var eHelper = state.CreateEntity(9201, ZoneRef.Board, 0); eHelper.EnteredTurn = 0;
        var eEnemyUnit = state.CreateEntity(9201, ZoneRef.Board, 1);
        combat.ExecuteCombat(eHelper, eEnemyUnit, vm);
        bool attackFollowerNoAisha = !eAisha.IsEvolved && state.ReadCounter(0, state.Schema.Counter("shadow")) == 9;

        var eHelper2 = state.CreateEntity(9201, ZoneRef.Board, 0); eHelper2.EnteredTurn = 0;
        combat.ExecuteCombat(eHelper2, state.Players[1].Leader, vm);
        bool attackLeaderEvolvedAisha = eAisha.IsEvolved && state.ReadCounter(0, state.Schema.Counter("shadow")) == 1;

        // D) 强制轮回：我方召还 <=3 费 (9201)、敌方召还 <=3 费 (105021030)、where 排除指定卡号召还 4 费 (9203)
        state.Players[0].Board.Clear();
        state.Players[1].Board.Clear();
        var d4 = state.CreateEntity(9203, ZoneRef.Board, 0);
        state.DestroyEntity(d4);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, state.CreateEntity(117534010, ZoneRef.Hand, 0), vm);
        bool reanBothSidesAndWhere = state.Players[0].Board.Any(e => e.Def?.CardId == 9201)
            && state.Players[0].Board.Any(e => e.Def?.CardId == 9203)
            && state.Players[1].Board.Any(e => e.Def?.CardId == 105021030);

        check("错误清单引擎支持 G27：on_attack_destroy/on_attacked/on_attack_damage + 敌方与条件过滤亡者召还",
            parser.Errors.Count == 0 && reincRt && killSurvivedFired && mutualDeathNoFire
            && lionBuffedWhenAttacked && lionNotBuffedWhenAttacking
            && attackFollowerNoAisha && attackLeaderEvolvedAisha && reanBothSidesAndWhere,
            $"errs={parser.Errors.Count} rt={reincRt} fenrir={killSurvivedFired}/{mutualDeathNoFire} lion={lionBuffedWhenAttacked}/{lionNotBuffedWhenAttacking} aisha={attackFollowerNoAisha}/{attackLeaderEvolvedAisha} rean={reanBothSidesAndWhere}");
    }

    private static void G28_SpellboostFillForEachAndSplitOrder(Action<string, bool, string> check)
    {
        var state = CoreState(2428, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);

        // 1) 闇魔法教师·海莱恩 (counter spellboost on ... fill 5) + 魔力增幅卡减费 + 猫耳魔法师·诺诺偶数次增幅
        var heinlein = parser.ParseCard("""
            card 105321020 "闇魔法教师·海莱恩" (Follower, clan=巫师, cost=6, atk=5, life=6, rarity=2):
                fanfare:
                    counter spellboost on self:hand<Card> All fill 5
            """);
        var destroyer = parser.ParseCard("""
            card 9210 "破灭之门测试" (Follower, clan=巫师, cost=10, atk=7, life=7):
                on_spellboost zone=Hand:
                    reduce_cost $self by 1
            """);
        var nono = parser.ParseCard("""
            card 122331010 "猫耳魔法师·诺诺" (Follower, clan=巫师, cost=3, atk=2, life=3):
                on_spellboost zone=Hand:
                    if ctr:spellboost % 2 == 0:
                        buff $self +1/+0
            """);
        // 2) 贾巴沃克：按每个被破坏随从各自的消费从牌库召唤更高消费的随从 + 祈愿者的号召：按自身剩余倒数召唤
        var jabberwock = parser.ParseCard("""
            card 105441020 "贾巴沃克" (Follower, clan=龙, cost=8, atk=7, life=7, rarity=4):
                fanfare:
                    destroy self:board<Follower> other All -> $destroyed
                    for_each in $destroyed:
                        counter C on $self = prop:Cost($item)
                        move self:deck<Follower> Random(1) where prop:Cost > ctr:C to Board
            """);
        var pleaCall = parser.ParseCard("""
            card 101733030 "咏唱：祈愿者的号召" (Amulet, clan=主教, cost=3, rarity=3):
                countdown(3)
                last_words:
                    move self:deck<Follower> Random(1) where prop:Cost == prop:Countdown($self) to Board
            """);
        // 3) 巴哈姆特：按进场顺序依次分配 12 点伤害 + 费用减半向上取整
        var bahamut = parser.ParseCard("""
            card 119041010 "始原之龙·巴哈姆特" (Follower, clan=中立, cost=9, atk=9, life=9, rarity=4):
                fanfare:
                    select self:board<Follower> other sort=EnterOrder All -> $targets
                    select opponent:board<Follower> sort=EnterOrder All -> $targets +append
                    select opponent:leader All -> $targets +append
                    deal 12 damage to $targets split
                    halve_cost self:hand<Follower> All
            """);
        var f1 = parser.ParseCard("card 9211 \"一费随从\" (Follower, cost=1, atk=1, life=2):");
        var f2 = parser.ParseCard("card 9212 \"二费随从\" (Follower, cost=2, atk=2, life=3):");
        var f4 = parser.ParseCard("card 9213 \"四费随从\" (Follower, cost=4, atk=3, life=4):");
        var f7 = parser.ParseCard("card 9214 \"七费随从\" (Follower, cost=7, atk=5, life=5):");
        var f9 = parser.ParseCard("card 9215 \"九费随从\" (Follower, cost=9, atk=6, life=6):");

        foreach (var d in new[] { heinlein, destroyer, nono, jabberwock, pleaCall, bahamut, f1, f2, f4, f7, f9 })
            state.RegisterCard(d);

        // A) 海莱恩：破灭A(已增幅2次,8费) -> 补到5次变5费；破灭B(已增幅6次,4费) -> 保持6次4费；诺诺(已增幅1次) -> 补到5次经过2与4得+2/+0变4攻
        state.TurnNumber = 4;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var sbKey = state.Schema.Counter("spellboost");
        var dA = state.CreateEntity(9210, ZoneRef.Hand, 0); dA.Counters[sbKey] = 2; dA.Cost = 8;
        var dB = state.CreateEntity(9210, ZoneRef.Hand, 0); dB.Counters[sbKey] = 6; dB.Cost = 4;
        var eNono = state.CreateEntity(122331010, ZoneRef.Hand, 0); eNono.Counters[sbKey] = 1;
        var plainHand = state.CreateEntity(9211, ZoneRef.Hand, 0);
        turns.PlayCard(0, state.CreateEntity(105321020, ZoneRef.Hand, 0), vm);
        bool heinleinOk = dA.Counters[sbKey] == 5 && dA.Cost == 5
            && dB.Counters[sbKey] == 6 && dB.Cost == 4
            && eNono.Counters[sbKey] == 5 && eNono.Attack == 4
            && !plainHand.Counters.ContainsKey(sbKey);

        // B) 贾巴沃克：场上 1 费(9211) 与 4 费(9213)，牌库有 2 费(9212) 与 7 费(9214) -> 分别拉出 >1 的 2 费和 >4 的 7 费
        state.Players[0].Board.Clear();
        state.Players[0].Hand.Clear();
        state.Players[0].Deck.Clear();
        state.CreateEntity(9211, ZoneRef.Board, 0);
        state.CreateEntity(9213, ZoneRef.Board, 0);
        var deck2 = state.CreateEntity(9212, ZoneRef.Deck, 0);
        var deck7 = state.CreateEntity(9214, ZoneRef.Deck, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(105441020, ZoneRef.Hand, 0), vm);
        bool jabberOk = deck2.Zone == ZoneRef.Board && deck7.Zone == ZoneRef.Board;

        // C) 祈愿者的号召：倒数推进 1 回合剩 2 时被破坏 -> 从牌库精准拉出 2 费随从(9212)，不拉 1 费与 4 费
        state.Players[0].Board.Clear();
        state.Players[0].Deck.Clear();
        var c1 = state.CreateEntity(9211, ZoneRef.Deck, 0);
        var c2 = state.CreateEntity(9212, ZoneRef.Deck, 0);
        var c4 = state.CreateEntity(9213, ZoneRef.Deck, 0);
        var amulet = state.CreateEntity(101733030, ZoneRef.Board, 0);
        amulet.Counters[state.Schema.Counter("countdown")] = 2;
        state.DestroyEntity(amulet);
        vm.StepUntilBlocked();
        bool pleaOk = c2.Zone == ZoneRef.Board && c1.Zone == ZoneRef.Deck && c4.Zone == ZoneRef.Deck;

        // D) 巴哈姆特：己方先入场 2 血(9211) + 后入场 3 血(9212)，敌方入场 4 血(9213) -> 共耗 2+3+4=9 伤，剩余 3 伤打敌方主战者；手牌 7 费与 9 费减半向上取整为 4 费与 5 费
        state.Players[0].Board.Clear();
        state.Players[1].Board.Clear();
        state.Players[0].Hand.Clear();
        var aFirst = state.SpawnCard(9211, ZoneRef.Board, 0); // 2 血
        var aSecond = state.SpawnCard(9212, ZoneRef.Board, 0); // 3 血
        var eFirst = state.SpawnCard(9213, ZoneRef.Board, 1); // 4 血
        vm.StepUntilBlocked();
        var h7 = state.CreateEntity(9214, ZoneRef.Hand, 0);
        var h9 = state.CreateEntity(9215, ZoneRef.Hand, 0);
        int oppHp0 = state.Players[1].Leader.Life;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(119041010, ZoneRef.Hand, 0), vm);
        bool bahaOk = aFirst.Zone == ZoneRef.Cemetery && aSecond.Zone == ZoneRef.Cemetery
            && eFirst.Zone == ZoneRef.Cemetery && state.Players[1].Leader.Life == oppHp0 - 3
            && h7.Cost == 4 && h9.Cost == 5;

        check("错误清单引擎支持 G28：海莱恩魔力增幅补至5 + 贾巴沃克逐卡动态检索 + 祈愿号召倒数匹配 + 巴哈姆特顺位分伤与减半进位",
            parser.Errors.Count == 0 && heinleinOk && jabberOk && pleaOk && bahaOk,
            $"errs={parser.Errors.Count} hein={heinleinOk} jab={jabberOk} plea={pleaOk} baha={bahaOk}");
    }

    private static void G29_UnitStatesHistoriesAndMatchCounters(Action<string, bool, string> check)
    {
        var state = CoreState(2429, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);

        // 1) 天星剑王·席耶提 (HasEnhance / HasSuperSkyboundArt) + 佣兵集会所 (not is HasPrintedAbility) + 洋荷 (is HasAnyTrait) + 魔导的君临 (is HasOnSpellboost)
        var siete = parser.ParseCard("""
            card 119241020 "天星剑王·席耶提" (Follower, clan=皇室护卫, cost=3, atk=3, life=3, rarity=4):
                fanfare:
                    tutor self:deck<Card> Random(2) where (is HasEnhance or is HasSuperSkyboundArt)
            """);
        var meetingHall = parser.ParseCard("""
            card 113013010 "佣兵集会所" (Amulet, clan=中立, cost=2, rarity=1):
                turn_end turn=Self:
                    grant_keyword ward to self:board<Follower> Random(1) where not is HasPrintedAbility
            """);
        var yanghe = parser.ParseCard("""
            card 131341020 "威狂咒言·洋荷" (Follower, clan=巫师, cost=6, atk=4, life=4, rarity=4):
                on_play zone=Hand turn=Self on(self:hand<Card> other All where is HasAnyTrait):
                    reduce_cost $self by 1
            """);
        var enhCard = parser.ParseCard("""
            card 9220 "爆能测试卡" (Follower, cost=2, atk=2, life=2):
                fanfare [enhance(5)]:
                    if ctr:pp_at_play >= 5:
                        draw 1
            """);
        var ssaCard = parser.ParseCard("""
            card 9221 "解放奥义测试卡" (Follower, cost=2, atk=2, life=2):
                fanfare:
                    if super_skybound_art:
                        draw 1
            """);
        var vanilla = parser.ParseCard("card 9222 \"白板随从\" (Follower, cost=2, atk=2, life=2):");
        var traitSpell = parser.ParseCard("card 9223 \"学园法术\" (Spell, cost=1):\n    traits: [学园]");
        var traitlessSpell = parser.ParseCard("card 9224 \"无兵种法术\" (Spell, cost=1):");

        // 2) HistoryScope: LeftThisMatch / DestroyedLastOpponentTurn / DiscardedThisTurn / AddedToDeckThisMatch + 跨回合与本局计数
        var probe = parser.ParseCard("""
            card 9225 "综合统计探针" (Spell, cost=1):
                on_play:
                    counter left_cnt on $self = count(self:cemetery<Follower> history=LeftThisMatch All)
                    counter last_opp_dead on $self = count(self:cemetery<Follower> history=DestroyedLastOpponentTurn All)
                    counter disc_turn on $self = count(self:cemetery<Card> history=DiscardedThisTurn All)
                    counter deck_art on $self = count(self:deck<Follower> history=AddedToDeckThisMatch All where has trait 创造物)
            """);
        var artifact = parser.ParseCard("card 9226 \"解析的创造物\" (Follower, cost=1, atk=2, life=1):\n    traits: [创造物]");

        foreach (var d in new[] { siete, meetingHall, yanghe, enhCard, ssaCard, vanilla, traitSpell, traitlessSpell, probe, artifact })
            state.RegisterCard(d);
        for (int i = 0; i < 6; i++)
        {
            state.CreateEntity(9222, ZoneRef.Deck, 0);
            state.CreateEntity(9222, ZoneRef.Deck, 1);
        }

        // A) 席耶提：牌库中有爆能卡、解放奥义卡、白板随从 -> 仅检索出爆能卡与解放奥义卡
        state.Players[0].Deck.Clear();
        var dEnh = state.CreateEntity(9220, ZoneRef.Deck, 0);
        var dSsa = state.CreateEntity(9221, ZoneRef.Deck, 0);
        var dVan = state.CreateEntity(9222, ZoneRef.Deck, 0);
        state.ActivePlayer = 0; vm.CurrentTurnOwner = 0;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(119241020, ZoneRef.Hand, 0), vm);
        bool sieteOk = dEnh.Zone == ZoneRef.Hand && dSsa.Zone == ZoneRef.Hand && dVan.Zone == ZoneRef.Deck;

        // B) 洋荷在手：打出带兵种法术减 1 费（6->5），打出无兵种法术不减费（保持 5）
        var hYanghe = state.CreateEntity(131341020, ZoneRef.Hand, 0);
        turns.PlayCard(0, state.CreateEntity(9223, ZoneRef.Hand, 0), vm);
        int costAfterTrait = hYanghe.Cost;
        turns.PlayCard(0, state.CreateEntity(9224, ZoneRef.Hand, 0), vm);
        int costAfterNoTrait = hYanghe.Cost;
        bool yangheOk = costAfterTrait == 5 && costAfterNoTrait == 5;

        // C) 佣兵集会所：场上有席耶提(有能力)与白板随从(无能力)，回合结束时仅白板随从获得守护
        var sigilCard = parser.ParseCard("card 9227 \"大地的魔片\" (Amulet, cost=1):\n    traits: [土之印]\n    innate_counter: earth_sigil 4");
        state.RegisterCard(sigilCard);
        var bVan = state.CreateEntity(9222, ZoneRef.Board, 0);
        state.CreateEntity(113013010, ZoneRef.Board, 0);
        state.CreateEntity(9227, ZoneRef.Board, 0);
        state.CreateEntity(9222, ZoneRef.Deck, 0);
        state.CreateEntity(9222, ZoneRef.Deck, 1);
        var wardKw = state.Schema.Keyword("ward");
        // 本回合进化 1 次 + 消耗 EP 与蓄积
        state.TurnNumber = 5;
        state.WriteCounter(0, state.Schema.Counter("ep"), 2);
        CostExecutor.TrySpendEp(state, 0, 1);
        CostExecutor.TrySpendEarthRite(state, 0, bVan, state.Schema.Counter("earth_sigil"), 3);
        turns.Evolve(0, bVan, false, vm);
        turns.EndTurn(0, vm);
        bool hallOk = bVan.Keywords.Contains(wardKw);

        // D) 敌方回合（Player 1）：对 Player 0 主战者造成 4 点伤害，并破坏 Player 0 的 1 个随从，再消失 1 个、回手 1 个
        turns.StartTurn(1, vm);
        new CombatResolver(state, state.Schema).ApplyDamage(state.Players[0].Leader, 4, 1, vm);
        state.DestroyEntity(bVan); // 敌方回合破坏 1 个
        var bBan = state.CreateEntity(9222, ZoneRef.Board, 0); state.BanishEntity(bBan); // 离场第 2 个
        var bBnc = state.CreateEntity(9222, ZoneRef.Board, 0); state.MoveEntity(bBnc, ZoneRef.Hand, 0); // 离场第 3 个
        turns.EndTurn(1, vm);

        // E) 回到 Player 0 回合：检查上个敌方回合总受伤(4)、上个己方回合进化数(1)、已消耗蓄积(3)、已消耗EP(2)、LeftThisMatch(3)、DestroyedLastOpponentTurn(1)、AddedToDeckThisMatch(2)
        turns.StartTurn(0, vm);
        state.SpawnCard(9226, ZoneRef.Deck, 0);
        state.SpawnCard(9226, ZoneRef.Deck, 0);
        var discCard = state.CreateEntity(9224, ZoneRef.Hand, 0);
        var discAbil = parser.ParseAbilities("on_play: discard self:hand<Spell> First(1)").Single();
        vm.PushBody(discAbil.Body, new VmScope { Controller = 0, Source = EntityRef.From(discCard) });
        vm.StepUntilBlocked();

        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var pEnt = state.CreateEntity(9225, ZoneRef.Hand, 0);
        turns.PlayCard(0, pEnt, vm);
        int leftCnt = state.ReadEntityCounter(pEnt, state.Schema.Counter("left_cnt"));
        int lastOppDead = state.ReadEntityCounter(pEnt, state.Schema.Counter("last_opp_dead"));
        int discTurn = state.ReadEntityCounter(pEnt, state.Schema.Counter("disc_turn"));
        int deckArt = state.ReadEntityCounter(pEnt, state.Schema.Counter("deck_art"));
        bool countersAndHistOk = leftCnt == 3 && lastOppDead == 1 && discTurn == 1 && deckArt == 2
            && state.ReadCounter(0, state.Schema.Counter("leader_damage_last_opponent_turn")) == 4
            && state.ReadCounter(0, state.Schema.Counter("evolutions_last_own_turn")) == 1
            && state.ReadCounter(0, state.Schema.Counter("earth_rite_count")) == 1
            && state.ReadCounter(0, state.Schema.Counter("earth_sigil_consumed")) == 3
            && state.ReadCounter(0, state.Schema.Counter("spent_ep_this_match")) == 2
            && state.ReadCounter(0, state.Schema.Counter("artifacts_added_to_deck")) == 2;

        check("错误清单引擎支持 G29：席耶提/集会所/洋荷状态谓词 + 离场/上回合破坏/弃牌/加牌库历史池 + 跨回合与本局计数",
            parser.Errors.Count == 0 && sieteOk && yangheOk && hallOk && countersAndHistOk,
            $"errs={parser.Errors.Count} siete={sieteOk} yanghe={yangheOk} hall={hallOk} hist={leftCnt}/{lastOppDead}/{discTurn}/{deckArt} ctrs={countersAndHistOk}");
    }

    private static void G30_FusedMaterialHealGroupAndInvokeFanfare(Action<string, bool, string> check)
    {
        var state = CoreState(2430, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);

        // 1) 卓异巫妖·黑利欧：on_fused_material（作为融合素材被其他卡融合时墓场+1）
        var helio = parser.ParseCard("""
            card 131541010 "卓异巫妖·黑利欧" (Follower, clan=死灵术士, cost=4, atk=2, life=1, rarity=4):
                on_fused_material:
                    gain_shadows 1
            """);
        var fuseHost = parser.ParseCard("""
            card 9230 "融合宿主" (Follower, clan=死灵术士, cost=3, atk=3, life=3):
                fuse: self:hand<Follower> All
            """);
        // 2) 圣波动之斯芬克斯 / 莉迪耶尔：on_heal_group（一次群体回复主战者与随从仅触发 1 次）
        var sphinx = parser.ParseCard("""
            card 116731020 "圣波动之斯芬克斯" (Follower, clan=主教, cost=3, atk=2, life=3, rarity=3):
                on_heal_group turn=Self:
                    buff $self +1/+1
            """);
        var groupHealSpell = parser.ParseCard("""
            card 9231 "群体回复法术" (Spell, clan=主教, cost=1):
                on_play:
                    restore 2 life to self:board<Follower> +leader All
            """);
        // 3) 金色威信·璐米欧儿：on_discard_ability（按单次弃牌能力舍弃的张数*2造成伤害）+ discard_ability_count
        var lumiere = parser.ParseCard("""
            card 721441010 "金色威信·璐米欧儿" (Follower, clan=龙, cost=8, atk=5, life=5, rarity=4):
                on_discard_ability turn=Self:
                    deal (event_amount * 2) damage to opponent:leader
            """);
        var discardTwoSpell = parser.ParseCard("""
            card 9232 "弃二法术" (Spell, clan=龙, cost=1):
                on_play:
                    discard self:hand<Follower> Random(2)
            """);
        // 4) 圣地面向者：召唤护符并触发其非指向入场曲 (invoke_ability OnPlay on $created) + 赞美诗歌复制谢幕曲 + 钢铁的希望按消费降序召唤异费随从
        var Caller = parser.ParseCard("""
            card 116741020 "圣地面向者" (Follower, clan=主教, cost=6, atk=4, life=5, rarity=4):
                fanfare:
                    move self:deck<Amulet> First(1) to Board
                    invoke_ability OnPlay on $created
            """);
        var drawAmulet = parser.ParseCard("""
            card 9233 "非指向入场曲护符" (Amulet, clan=主教, cost=2):
                countdown(2)
                fanfare:
                    restore 3 life to self:leader
                last_words:
                    deal 3 damage to opponent:leader
            """);
        var hymn = parser.ParseCard("""
            card 128723010 "咏唱：无垢的赞美诗歌" (Amulet, clan=主教, cost=5, rarity=3):
                countdown(1)
                fanfare:
                    select self:board<Amulet> other First(1) where is HasCountdown -> $t
                    copy_abilities OnDestroy from $t
                    advance_countdown $t by 3
            """);
        var steelHope = parser.ParseCard("""
            card 121534010 "钢铁的希望" (Spell, clan=死灵术士, cost=1, rarity=3):
                on_play:
                    spawn_copy 1 of self:cemetery<Follower> history=DestroyedThisMatch sort=Cost-desc RandomDistinctCost(3) to Board
            """);
        var m1 = parser.ParseCard("card 9234 \"一费机械\" (Follower, cost=1, atk=1, life=1):");
        var m3 = parser.ParseCard("card 9235 \"三费机械\" (Follower, cost=3, atk=3, life=3):");
        var m6 = parser.ParseCard("card 9236 \"六费机械\" (Follower, cost=6, atk=6, life=6):");

        foreach (var d in new[] { helio, fuseHost, sphinx, groupHealSpell, lumiere, discardTwoSpell, Caller, drawAmulet, hymn, steelHope, m1, m3, m6 })
            state.RegisterCard(d);

        state.TurnNumber = 4;
        state.ActivePlayer = 0; vm.CurrentTurnOwner = 0;

        // A) 黑利欧作为融合素材被融合 -> 墓场 +1；未融合的另一张黑利欧在手不触发
        var host = state.CreateEntity(9230, ZoneRef.Hand, 0);
        var h1 = state.CreateEntity(131541010, ZoneRef.Hand, 0);
        var h2 = state.CreateEntity(131541010, ZoneRef.Hand, 0);
        bool fused = turns.FuseCards(0, host, new[] { h1 }, vm);
        bool helioOk = fused && state.ReadCounter(0, state.Schema.Counter("shadow")) == 1 && h2.Zone == ZoneRef.Hand;

        // B) 圣波动之斯芬克斯：同时回复主战者与在场随从，on_heal_group 仅触发 1 次（+1/+1 变 3/4，而非 +2/+2）
        state.Players[0].Leader.Life = 10;
        var eSphinx = state.CreateEntity(116731020, ZoneRef.Board, 0); eSphinx.Life = 1;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(9231, ZoneRef.Hand, 0), vm);
        bool healGroupOnce = state.Players[0].Leader.Life == 12 && eSphinx.Attack == 3 && eSphinx.Life == 4;

        // C) 璐米欧儿：一次法术舍弃 2 张随从，on_discard_ability 触发 1 次打 2*2=4 伤，discard_ability_count 记为 1
        int oppHp0 = state.Players[1].Leader.Life;
        state.CreateEntity(721441010, ZoneRef.Board, 0);
        turns.PlayCard(0, state.CreateEntity(9232, ZoneRef.Hand, 0), vm);
        bool lumiereOk = state.Players[1].Leader.Life == oppHp0 - 4
            && state.ReadCounter(0, state.Schema.Counter("discard_ability_count")) == 1;

        // D) 圣地面向者 + 赞美诗歌：从牌库拉出护符并触发其入场曲（主战者 12 -> 15 血）；赞美诗歌复制其谢幕曲并加速破坏它（打 3 伤），随后赞美诗歌自身被破坏也打 3 伤
        state.Players[0].Board.Clear();
        state.Players[0].Deck.Clear();
        state.CreateEntity(9233, ZoneRef.Deck, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        turns.PlayCard(0, state.CreateEntity(116741020, ZoneRef.Hand, 0), vm);
        bool callerInvokedFanfare = state.Players[0].Leader.Life == 15
            && state.Players[0].Board.Any(e => e.Def?.CardId == 9233);
        int oppHpBeforeHymn = state.Players[1].Leader.Life;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var eHymn = state.CreateEntity(128723010, ZoneRef.Hand, 0);
        turns.PlayCard(0, eHymn, vm);
        state.DestroyEntity(eHymn);
        vm.StepUntilBlocked();
        bool hymnCopiedLastWords = state.Players[1].Leader.Life == oppHpBeforeHymn - 6;

        // E) 钢铁的希望：墓地有 1 费、3 费、6 费被破坏随从，按消费降序依次召唤 6 费 -> 3 费 -> 1 费
        state.Players[0].Board.Clear();
        state.Players[0].DestroyedThisMatch.Clear();
        foreach (int cid in new[] { 9234, 9236, 9235 })
        {
            var tmp = state.CreateEntity(cid, ZoneRef.Board, 0);
            state.DestroyEntity(tmp);
        }
        vm.StepUntilBlocked();
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, state.CreateEntity(121534010, ZoneRef.Hand, 0), vm);
        var summonedCosts = state.Players[0].Board.Select(e => e.Cost).ToArray();
        bool steelHopeDescOk = summonedCosts.SequenceEqual(new[] { 6, 3, 1 });

        check("错误清单引擎支持 G30：黑利欧被融合触发 + 群体回复单次触发 + 弃牌能力事件与计数 + 召唤护符触发入场曲/复制谢幕曲/异费降序召唤",
            parser.Errors.Count == 0 && helioOk && healGroupOnce && lumiereOk
            && callerInvokedFanfare && hymnCopiedLastWords && steelHopeDescOk,
            $"errs={parser.Errors.Count} helio={helioOk} heal={healGroupOnce} lum={lumiereOk} caller={callerInvokedFanfare} hymn={hymnCopiedLastWords} steel={string.Join(",", summonedCosts)}");
    }

    private static void G31_ScratchAndCnlFullLosslessParity(Action<string, bool, string> check)
    {
        var ws = ShadowverseFan.KernelV3.Diy.DiyWorkspace.Create(2431);
        var parser = new AstCanonicalParser(ws.Schema, ws.Lexicon);

        var card = parser.ParseCard("""
            card 9240 "四端全量无损测试卡" (Follower, clan=巫师, cost=6, atk=5, life=5, evolved_attack=7, evolved_life=7, super_evolved_attack=8, super_evolved_life=8, rarity=4):
                traits: [学园]
                keywords: [ward, rush]
                fuse: self:hand<Follower> All
                play_variant: #90011110 if no duplicates in self:deck
                deck_mod: ModifyDeckSize 10 0 stack group=G1
                innate_counter: earth_sigil 4
                fanfare:
                    pay earth_sigil(2):
                        reanimate(4) [owner=Opponent] where base_card_id != 106621020
                    discover 1 offer=ctr:X
                    damage_modifier TakenDelta amount=3 charges=1 mask=All reduce on self:leader [dur=UntilEndOfOpponentTurn]
                    grant_ability to self:leader unique="k1":
                        turn_end turn=Self:
                            draw 1
                aura:
                    damage_modifier TakenCap amount=0 max_incoming=2 mask=All reduce on $self
                on_attack_destroy turn=Self:
                    deal 2 damage to opponent:leader
                on_attacked:
                    buff $self +1/+1
                on_fused_material:
                    gain_shadows 1
                on_heal_group turn=Self:
                    if ctr:spellboost % 2 == 0 and is HasEarthRite and is HasEnhance and is HasSkyboundArt and is HasSuperSkyboundArt and not is HasPrintedAbility and is HasAnyTrait:
                        counter left_cnt on $self = count(self:cemetery<Follower> history=LeftThisMatch All)
                        counter opp_dead on $self = count(self:cemetery<Follower> history=DestroyedLastOpponentTurn All)
                        counter disc_cnt on $self = count(self:cemetery<Card> history=DiscardedThisTurn All)
                        counter deck_cnt on $self = count(self:deck<Follower> history=AddedToDeckThisMatch All)
                        counter grp on $self = maxgroup(self:hand<Card> All)
                on_discard_ability turn=Self:
                    deal (event_amount * 2) damage to opponent:leader
                on_buff on($self):
                    if super_evolve_unlocked:
                        restore 1 life to self:leader
                on_invoke on($self):
                    draw 1
                turn_start zone=Deck turn=Self if super_evolve_unlocked:
                    invoke_self

                accelerate "激奏低档" (cost=1):
                    on_play:
                        draw 1

                crystallize "结晶形态" (cost=2):
                    traits: [土之印]
                    keywords: [cannot_destroy]
                    innate_counter: earth_sigil 2
                    countdown(2)
                    last_words:
                        draw 1
            """);

        string origPy = AstCanonicalPrinter.PrintCard(card);

        // 1) Scratch 积木端全量往返无损 & 零 act_preserved_ast 退化
        var decompiler = new ShadowverseFan.KernelV3.Diy.DiyBlockDecompiler(ws.Schema);
        var blocks = decompiler.Decompile(card);
        int preservedCount = 0;
        void CountPreserved(System.Collections.Generic.List<ShadowverseFan.KernelV3.Diy.Block> list)
        {
            if (list == null) return;
            foreach (var b in list)
            {
                if (b == null) continue;
                if (b.Opcode == "act_preserved_ast") preservedCount++;
                CountPreserved(b.Stacks);
                CountPreserved(b.ElseStacks);
                if (b.Branches != null) foreach (var br in b.Branches) CountPreserved(br);
            }
        }
        foreach (var root in ShadowverseFan.KernelV3.Diy.DiyBlockTree.RootLists(blocks)) CountPreserved(root);
        var blockCompile = new ShadowverseFan.KernelV3.Diy.DiyBlockCompiler(ws.Schema, ws.Lexicon).Compile(blocks);
        string blockPy = blockCompile.Def == null ? "" : AstCanonicalPrinter.PrintCard(blockCompile.Def);
        // 核对积木端 11 个新增默认积木工厂
        var defaultOps = new[]
        {
            "act_spend_earth_rite", "act_affiliation", "act_burial_rite", "act_copy_abilities",
            "act_duplicate_hand_additions", "act_extra_turn", "act_lose_this_ability",
            "act_mark_victory", "act_merge_board", "act_mount_pilot", "act_win_match",
        };
        bool defaultsOk = defaultOps.All(op =>
        {
            var b = ShadowverseFan.KernelV3.Diy.DiyBlockTree.CreateDefaultBlock(op);
            return b != null && b.Opcode == op;
        });
        // 注：blockPy 不含 rarity（BlockModel 不存 rarity），对比其余全部字段与能力
        bool scratchOk = decompiler.Errors.Count == 0 && blockCompile.Ok && preservedCount == 0
            && defaultsOk
            && AstCanonicalPrinter.PrintBodyAndSubDefs(blockCompile.Def) == AstCanonicalPrinter.PrintBodyAndSubDefs(card)
            && blockCompile.Def.InnateKeywords.Count == card.InnateKeywords.Count
            && blockCompile.Def.InnateCounters.Count == card.InnateCounters.Count
            && blockCompile.Def.DeckModifiers.Count == card.DeckModifiers.Count
            && blockCompile.Def.PlayVariants.Count == card.PlayVariants.Count
            && blockCompile.Def.HasFuse == card.HasFuse
            && blockCompile.Def.EvolvedStats.Equals(card.EvolvedStats)
            && blockCompile.Def.SuperEvolvedStats.Equals(card.SuperEvolvedStats);

        // 2) 受限自然语言端（CNL）⇄ PyAST 100% 字节级无损往返
        string cnlText = CnlCodec.PrintCard(card);
        bool cnlDetected = CnlCodec.LooksLikeCanonicalCnl(cnlText);
        var cnlDef = ws.CompileFromEnglishCnl(new ShadowverseFan.KernelV3.Diy.DiyWorkspace.CnlCardSpec
        {
            CardId = card.CardId,
            Name = card.Name,
            NameChs = card.Name,
            Kind = card.Kind,
            Cost = card.BaseCost,
            Attack = card.BaseAttack,
            Life = card.BaseLife,
            EvolvedStats = card.EvolvedStats,
            SuperEvolvedStats = card.SuperEvolvedStats,
            Clan = card.Clan.Name,
            Traits = card.Traits.Select(t => t.Name).ToList(),
            IsToken = card.IsToken,
            Rarity = card.Rarity,
            EngText = cnlText,
        }, out var cnlErrs);
        string cnlPy = cnlDef == null ? "" : AstCanonicalPrinter.PrintCard(cnlDef);
        bool cnlLossless = cnlDetected && (cnlErrs == null || cnlErrs.Count == 0) && cnlPy == origPy;

        // 3) 经典自由英文依然走 EnglishCompiler 兼容路径
        var classicDef = ws.CompileFromEnglishCnl(new ShadowverseFan.KernelV3.Diy.DiyWorkspace.CnlCardSpec
        {
            CardId = 9241, Name = "Classic Test", Kind = CardKind.Follower, Cost = 2, Attack = 2, Life = 2,
            EngText = "Fanfare: Deal 3 damage to an enemy follower.",
        }, out var classicErrs);
        bool classicOk = classicDef != null && (classicErrs == null || classicErrs.Count == 0) && classicDef.Abilities.Count == 1;

        check("DIY 完备性 G31：Scratch 积木全量开放无退化 + 受限自然语言(CNL)与 PyAST 100% 字节级无损往返",
            parser.Errors.Count == 0 && scratchOk && cnlLossless && classicOk,
            $"errs={parser.Errors.Count}({string.Join("|", parser.Errors.Take(2))}) scratch={scratchOk}(pres={preservedCount},def={defaultsOk},bErr={blockCompile.Errors.Count}) cnl={cnlLossless}(det={cnlDetected},cErr={cnlErrs?.Count ?? 0}:{string.Join("|", (cnlErrs ?? Array.Empty<string>()).Take(2))}) classic={classicOk}");
    }

    private static void G32_Sv2GapsSuperEvolveUnlockedOnBuffAndOnInvoke(Action<string, bool, string> check)
    {
        var state = CoreState(2432, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);

        // 1) super_evolve_unlocked：严格按超进化解禁回合判定，独立于当前剩余 SEP
        var sepSpell = parser.ParseCard("""
            card 9250 "超进化解禁判定法术" (Spell, cost=1):
                on_play:
                    if super_evolve_unlocked:
                        deal 4 damage to opponent:leader
            """);

        // 2) on_buff：属性正向增加时触发，属性减少时不触发（对比 on_statsmodified）
        var paladin = parser.ParseCard("""
            card 10361120 "圣骑士团员" (Follower, clan=主教, cost=2, atk=2, life=2, rarity=1):
                keywords: [ward]
                on_buff on($self):
                    restore 1 life to self:leader
            """);
        var debuffSpell = parser.ParseCard("""
            card 9251 "减益法术" (Spell, cost=1):
                on_play:
                    buff self:board<Follower> All -1/-1
            """);
        var buffSpell = parser.ParseCard("""
            card 9252 "增益法术" (Spell, cost=1):
                on_play:
                    buff self:board<Follower> All +1/+0
            """);

        // 3) on_invoke：被【瞬念召唤】时触发，正常从手牌打出进场时不触发
        var sandalphon = parser.ParseCard("""
            card 10404110 "天司长的继承者·圣德芬" (Follower, clan=中立, cost=6, atk=7, life=6, rarity=4):
                turn_start zone=Deck turn=Self if ctr:evolve_count >= 6:
                    invoke_self
                on_invoke on($self):
                    gain_crest #10404110
                    bounce $self
                fanfare if super_skybound_art:
                    repeat 5 times:
                        deal 2 damage to opponent:board<Follower> +leader Random(1)

                crest #10404110 (cost=0):
                    countdown(2)
                    turn_end turn=Self:
                        restore 1 life to self:board<Follower> +leader All
            """);
        var filler = CoreCard(9253, "牌库垫牌", CardKind.Follower, 1, 1);

        foreach (var d in new[] { sepSpell, paladin, debuffSpell, buffSpell, sandalphon, filler })
            state.RegisterCard(d);
        for (int i = 0; i < 6; i++)
        {
            state.CreateEntity(9253, ZoneRef.Deck, 0);
            state.CreateEntity(9253, ZoneRef.Deck, 1);
        }

        // A) super_evolve_unlocked 测试：先手第 5 回合（进化已解禁，超进化未解禁）不触发；先手第 7 回合（超进化已解禁）且 SEP=0 依然触发
        int oppHp0 = state.Players[1].Leader.Life;
        state.TurnNumber = 5; // player 0 turn 5
        state.ActivePlayer = 0; vm.CurrentTurnOwner = 0;
        state.CheckAndUnlockEvolution(0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, state.CreateEntity(9250, ZoneRef.Hand, 0), vm);
        bool lockedOnTurn5 = state.IsEvolveUnlocked(0) && !state.IsSuperEvolveUnlocked(0) && state.Players[1].Leader.Life == oppHp0;

        state.TurnNumber = 7; // player 0 turn 7
        state.CheckAndUnlockEvolution(0);
        state.WriteCounter(0, state.Schema.Counter("sep"), 0);
        turns.PlayCard(0, state.CreateEntity(9250, ZoneRef.Hand, 0), vm);
        bool unlockedOnTurn7ZeroSep = state.IsSuperEvolveUnlocked(0) && state.Players[1].Leader.Life == oppHp0 - 4;

        // B) on_buff 测试：给圣骑士团员 -1/-1 不触发回复；给 +1/+0 触发回复 1 点
        state.Players[0].Leader.Life = 10;
        var ePaladin = state.CreateEntity(10361120, ZoneRef.Board, 0);
        state.WriteCounter(0, state.Schema.Counter("pp"), 5);
        turns.PlayCard(0, state.CreateEntity(9251, ZoneRef.Hand, 0), vm);
        bool debuffNoTrigger = ePaladin.Attack == 1 && ePaladin.Life == 1 && state.Players[0].Leader.Life == 10;
        turns.PlayCard(0, state.CreateEntity(9252, ZoneRef.Hand, 0), vm);
        bool buffTriggered = ePaladin.Attack == 2 && ePaladin.Life == 1 && state.Players[0].Leader.Life == 11;

        // C) on_invoke 测试：从手牌正常打出圣德芬留在场上且不获纹章；从牌库瞬念召唤圣德芬获得纹章并弹回手牌
        state.Players[0].Board.Clear();
        state.Players[0].CrestArea.Clear();
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var handSandalphon = state.CreateEntity(10404110, ZoneRef.Hand, 0);
        turns.PlayCard(0, handSandalphon, vm);
        bool playFromHandStaysOnBoard = handSandalphon.Zone == ZoneRef.Board && state.Players[0].CrestArea.Count == 0;

        state.Players[0].Board.Clear();
        var deckSandalphon = state.CreateEntity(10404110, ZoneRef.Deck, 0);
        state.WriteCounter(0, state.Schema.Counter("evolve_count"), 6);
        turns.StartTurn(0, vm);
        bool invokeFromDeckGrantsCrestAndBounces = deckSandalphon.Zone == ZoneRef.Hand
            && state.Players[0].CrestArea.Count == 1;

        // D) 往返打印与 EnglishCompiler 编译验证
        bool pyRoundTrip = AstCanonicalPrinter.PrintCard(sepSpell).Contains("super_evolve_unlocked")
            && AstCanonicalPrinter.PrintCard(sandalphon).Contains("on_invoke on($self):");
        var lex = new Lexicon(state.Schema);
        lex.AddCard("Fairy", 90011110);
        lex.Build();
        var engComp = new EnglishCompiler(lex);
        var engSep = engComp.Compile("Fanfare: If you've unlocked super-evolution, evolve this follower.");
        var engBuff = engComp.Compile("Once on each of your turns, when this follower is given + attack or defense on the field, summon a Fairy.");
        var engDebuff = engComp.Compile("Once on each of your turns, when an enemy follower is given - defense on the field, restore 1 defense to your leader.");
        var engInvoke = engComp.Compile("When this card is Invoked, return this card to hand.");
        bool engOk = engSep.Ok && AstCanonicalPrinter.PrintBoolExpr(engSep.Abilities[0].Condition) == "super_evolve_unlocked"
            && engBuff.Ok && engBuff.Abilities[0].Trigger.Event == CoreEvent.OnBuff
            && engDebuff.Ok && engDebuff.Abilities[0].Trigger.Event == CoreEvent.OnStatsModified
            && engInvoke.Ok && engInvoke.Abilities[0].Trigger.Event == CoreEvent.OnInvoke;

        check("二代错误清单缺口 G32：super_evolve_unlocked 解禁判定 + on_buff 正向增益触发 + on_invoke 瞬念召唤触发",
            parser.Errors.Count == 0 && lockedOnTurn5 && unlockedOnTurn7ZeroSep
            && debuffNoTrigger && buffTriggered
            && playFromHandStaysOnBoard && invokeFromDeckGrantsCrestAndBounces
            && pyRoundTrip && engOk,
            $"errs={parser.Errors.Count} sep=({lockedOnTurn5},{unlockedOnTurn7ZeroSep}) buff=({debuffNoTrigger},{buffTriggered}) invoke=({playFromHandStaysOnBoard},{invokeFromDeckGrantsCrestAndBounces}) rt={pyRoundTrip} eng={engOk}");
    }

    private static void G33_SpellboostHandOnlyAndAdherentOfElimination(Action<string, bool, string> check)
    {
        var state = CoreState(2433, out var turns, out var vm);
        var parser = new AstCanonicalParser(state.Schema);

        var dshift = parser.ParseCard("""
            card 101334020 "次元超越" (Spell, clan=巫师, cost=20, rarity=3):
                on_spellboost:
                    modify_cost $self by -1
                on_play:
                    extra_turn 1
            """);
        var runeBlade = parser.ParseCard("""
            card 10131110 "符文剑操控师" (Follower, clan=巫师, cost=2, atk=2, life=2, rarity=1):
                on_spellboost:
                    buff $self +1/+1
            """);
        var boostSpell = parser.ParseCard("""
            card 9260 "双倍增幅法术" (Spell, clan=巫师, cost=1):
                on_play:
                    counter spellboost on self:hand<Card> All by 2
            """);
        var plainSpell = parser.ParseCard("""
            card 9261 "普通一费法术" (Spell, clan=巫师, cost=1):
                on_play:
                    deal 1 damage to opponent:leader
            """);
        var adherent = parser.ParseCard("""
            card 123321030 "绝尽的崇拜者" (Follower, clan=巫师, cost=3, atk=0, life=2, rarity=3):
                keywords: [rush]
                on_play on(self:leader):
                    buff $self +1/+1
            """);

        foreach (var d in new[] { dshift, runeBlade, boostSpell, plainSpell, adherent })
            state.RegisterCard(d);

        state.TurnNumber = 5;
        state.ActivePlayer = 0; vm.CurrentTurnOwner = 0;
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);

        // 1) 魔力增幅只对手牌生效，不影响场上随从，也不触发正在打出的法术自身
        var handShift = state.CreateEntity(101334020, ZoneRef.Hand, 0);
        var handBlade = state.CreateEntity(10131110, ZoneRef.Hand, 0);
        var boardBlade = state.CreateEntity(10131110, ZoneRef.Board, 0);

        // 打出普通法术：手牌次元超越 20->19，手牌符文剑 2/2->3/3，场上符文剑保持 2/2
        turns.PlayCard(0, state.CreateEntity(9261, ZoneRef.Hand, 0), vm);
        bool afterPlainSpell = handShift.Cost == 19 && handBlade.Attack == 3 && handBlade.Life == 3
            && boardBlade.Attack == 2 && boardBlade.Life == 2;

        // 打出「发动 2 次魔力增幅」的法术（法术本身 1 次 + 效果 2 次 = 共 3 次）：
        // 手牌次元超越 19->16，手牌符文剑 3/3->6/6，场上符文剑仍保持 2/2
        turns.PlayCard(0, state.CreateEntity(9260, ZoneRef.Hand, 0), vm);
        bool afterBoostSpell = handShift.Cost == 16 && handBlade.Attack == 6 && handBlade.Life == 6
            && boardBlade.Attack == 2 && boardBlade.Life == 2;

        // 打出 0 费次元超越自身：不触发自身减费，手牌符文剑 6/6->7/7，场上符文剑仍为 2/2
        handShift.Cost = 0;
        turns.PlayCard(0, handShift, vm);
        bool dshiftNoSelfBoost = handShift.Zone == ZoneRef.Cemetery && handBlade.Attack == 7
            && boardBlade.Attack == 2 && boardBlade.Life == 2;

        // 2) 绝尽的崇拜者：打出自身时保持 0/2；随后己方再打两张牌变为 2/4；对手打牌不触发
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        var adh = state.CreateEntity(123321030, ZoneRef.Hand, 0);
        turns.PlayCard(0, adh, vm);
        bool adherentInitial = adh.Zone == ZoneRef.Board && adh.Attack == 0 && adh.Life == 2;

        turns.PlayCard(0, state.CreateEntity(9261, ZoneRef.Hand, 0), vm);
        turns.PlayCard(0, state.CreateEntity(9261, ZoneRef.Hand, 0), vm);
        bool adherentGrew = adh.Attack == 2 && adh.Life == 4;

        state.ActivePlayer = 1; vm.CurrentTurnOwner = 1;
        state.WriteCounter(1, state.Schema.Counter("pp"), 10);
        turns.PlayCard(1, state.CreateEntity(9261, ZoneRef.Hand, 1), vm);
        bool oppNoTrigger = adh.Attack == 2 && adh.Life == 4;

        check("规则修复 G33：魔力增幅仅对手牌生效（不波及场上随从与自身）+ 绝尽的崇拜者正确响应己方出牌",
            parser.Errors.Count == 0 && afterPlainSpell && afterBoostSpell && dshiftNoSelfBoost
            && adherentInitial && adherentGrew && oppNoTrigger,
            $"errs={parser.Errors.Count} sb=({afterPlainSpell},{afterBoostSpell},{dshiftNoSelfBoost}) adh=({adherentInitial},{adherentGrew},{oppNoTrigger}) atk={adh.Attack}/{adh.Life}");
    }
}
