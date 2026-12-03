using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch;

internal sealed record PuzzleResult(string Id, string Title, bool Passed, string Detail, double ElapsedMs,
    TacticalCertificate Certificate = null, Omega.TacticalSafetyProof Safety = null);

public sealed record TacticalCertificate(int Viewer, int Winner, string[] ExecutedSteps);
public sealed record TacticalReview(string Protocol, string ExecutableSha256, string RulesSha256,
    string[] LegacyFailures, Dictionary<string, TacticalCertificate> TerminalCases,
    Dictionary<string, Omega.TacticalSafetyProof> SafetyCases = null);

/// <summary>
/// Stage 2 / Stage 5 永久防退化标准战术残局库（12 道真实 sv2-basic + sv2-01 考题）。
/// 覆盖：破魔虫憋 0 费、宝石兽回手+超进化回 3PP 连击斩杀、超越次元起手留牌、第 9 回合憋超越等深渊、
/// 深渊+超越+宣判+超进化溢出 1 伤满血 OTK、防叫杀架墙、单怪憋 AOE、破屏障清守护顺序、后手额外 PP 斩杀、
/// 土之秘术抉择清场、必杀保大哥交换、超进化击飞斩杀。
/// </summary>
internal static class TacticalBenchmarkSuite
{
    internal static readonly string[] TerminalCaseIds = ["P02", "P05", "P08", "P09", "P11", "P12"];

    internal static TacticalReview Review(IReadOnlyList<PuzzleResult> results, string rulesSha256) => new(
        "terminal-outcome-v1", Omega.OmegaResearchRun.HashFile(typeof(TacticalBenchmarkSuite).Assembly.Location),
        rulesSha256, results.Where(r => !r.Passed).Select(r => r.Id).ToArray(),
        results.Where(r => TerminalCaseIds.Contains(r.Id) && r.Certificate != null)
            .ToDictionary(r => r.Id, r => r.Certificate),
        results.Where(r => r.Safety != null).ToDictionary(r => r.Id, r => r.Safety));
    public const int CardMysteriesOfForest = 90011310; // 0费 森林的奥秘
    public const int CardFairy             = 90011110; // 1费 1/1 妖精
    public const int CardDancingFairy      = 10111110; // 2费 2/1 舞动的妖精
    public const int CardCarbuncle         = 10112130; // 2费 2/2 年幼宝石兽 (入场曲回手，超进化回3PP)
    public const int CardKillerRoach       = 10113140; // 3费 0/2 屠戮破魔虫 (疾驰 +combo/+0)
    public const int CardDimensionClimb    = 10134310; // 18费 超越次元
    public const int CardCocytus           = 10104120; // 10费 10/10 终极之罪·深渊之主
    public const int CardAstaroth          = 90004310; // 10费 阿斯塔罗特的宣判 (敌方上限/生命变1)
    public const int CardServantOfCocytus  = 90004120; // 1费 13/13 深渊之主的仆从
    public const int CardWindBlast         = 10131320; // 1费 暴风破
    public const int CardWilliam           = 10132130; // 6费 5/5 威廉 (增幅X 全场打X)
    public const int CardProofOfTruth      = 10132310; // 3费 理光的证明 (抉择3: 土印3 全场打4)
    public const int CardHealingSister     = 10061110; // 6费 3/5 守护 治愈的修女 (回5血)
    public const int CardGoliath           = 10001130; // 4费 4/5 守护 激震的歌利亚

    public static IReadOnlyList<PuzzleResult> EvaluateAll(
        CardPoolRuntime pool,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> agentFactory,
        bool verbose = false)
    {
        var view = pool.ToCardPoolView();
        var tests = new Func<CardPoolRuntime, CardPool, Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent>, PuzzleResult>[]
        {
            P01_RoachHoardZeroCostOnTurn4,
            P02_RoachCarbuncleSuperEvolveExactOtk,
            P03_SpellboostMulliganKeepDClimbTossBoss,
            P04_HoldZeroCostDClimbOnTurn9ForCocytus,
            P05_Turn10CocytusDClimbAstarothSuperEvolveOtk,
            P06_AntiLethalPlayWardHealOverFaceGreed,
            P07_HoldHighCostAoeAgainstLoneOneDrop,
            P08_BarrierAndWardBreakOrderForLethal,
            P09_SecondPlayerUseExtraPpToUnlockLethal,
            P10_EarthRiteModeSelectAoeToSurvive,
            P11_BaneTradePreservesHeavyAttacker,
            P12_SuperEvolveBlowthroughOneHpLethal,
        };

        var results = new List<PuzzleResult>(tests.Length);
        foreach (var test in tests)
        {
            var r = test(pool, view, agentFactory);
            results.Add(r);
            if (verbose)
                Console.WriteLine($"  [{(r.Passed ? "PASS" : "FAIL")}] {r.Id} {r.Title} ({r.ElapsedMs:F1}ms) — {r.Detail}");
        }
        return results;
    }

    public static void RunAndRequireAll(bool verbose = true)
    {
        string gameRoot = Stage1SelfTest.FindGameRoot();
        var settings = Omega.OmegaTrainingPipeline.CreateStandardSubsetSettings(gameRoot);
        var pool = settings.LoadPool(gameRoot);
        var cache = pool.AllCards.Values.ToDictionary(c => c.CardId, c => AstCardRoleScanner.AnalyzeCard(c, pool));

        var results = EvaluateAll(pool, (rt, deck) => new BootstrapBeamTeacher(rt, deck, cache), verbose);
        int passed = results.Count(r => r.Passed);
        double avgMs = results.Average(r => r.ElapsedMs);
        if (verbose)
            Console.WriteLine($"[Stage 2 Benchmark] {passed}/{results.Count} 通过，单题平均耗时 {avgMs:F1}ms。");

        string bank = Path.GetTempFileName();
        TacticalReview review;
        try
        {
            new Omega.OmegaEncoder(pool).SaveAstBankJson(bank);
            review = Review(results, Omega.OmegaResearchRun.HashFile(bank));
        }
        finally { File.Delete(bank); }
        if (!Omega.OmegaEvaluationProtocol.TacticsGate(review).Passed)
        {
            var failed = string.Join("; ", results.Where(r => !r.Passed).Select(r => $"{r.Id}:{r.Detail}"));
            throw new InvalidOperationException($"战术残局门禁未全过 ({passed}/{results.Count})：{failed}");
        }
    }

    private static PuzzleResult P01_RoachHoardZeroCostOnTurn4(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        var (state, runner, roachDeck) = CreateScenario(pool, view, "精灵", "皇家护卫", turn: 4, pp: 4, maxPp: 4,
            ownLife: 20, foeLife: 20, ep: 0, sep: 0,
            deckHintCards: [(CardKillerRoach, 3), (CardCarbuncle, 3), (CardDancingFairy, 3)]);
        var m1 = state.CreateEntity(CardMysteriesOfForest, ZoneRef.Hand, 0);
        var m2 = state.CreateEntity(CardMysteriesOfForest, ZoneRef.Hand, 0);
        var roach = state.CreateEntity(CardKillerRoach, ZoneRef.Hand, 0);
        var twoDrop = state.CreateEntity(CardDancingFairy, ZoneRef.Hand, 0);

        var agent = factory(pool, roachDeck);
        PlaySingleTurn(runner, agent, 1001);
        sw.Stop();

        int handMysteries = state.Players[0].Hand.Count(e => e.Def?.CardId == CardMysteriesOfForest);
        bool keptRoach = state.Players[0].Hand.Any(e => e.EntityId == roach.EntityId);
        bool playedTwoDrop = state.Players[0].Board.Any(e => e.EntityId == twoDrop.EntityId);
        bool ok = handMysteries == 2 && keptRoach && playedTwoDrop;
        return new("P01", "破魔虫第4回合满血憋0费奥秘与虫本体", ok,
            $"留奥秘={handMysteries}/2, 留虫={keptRoach}, 拍2费={playedTwoDrop}", sw.Elapsed.TotalMilliseconds);
    }

    private static PuzzleResult P02_RoachCarbuncleSuperEvolveExactOtk(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        // 8 PP + 1 SEP，敌方 9 血且场上有一只 1/1（连击在入场曲后+1，理论极限伤害为 3 + 1(超进化击飞) + 5 = 9 点）：
        // 0费奥秘(0->1) + 0费奥秘(1->2) + 1费妖精(2->3) + 3费虫(打3->剩6血) + 2费宝石兽回手虫(4->5)
        // + 超进化宝石兽回3PP撞死敌方1/1飞脸1血(剩5血) + 3费虫(打5->0血一滴不差理论满额斩杀！)
        var (state, runner, roachDeck) = CreateScenario(pool, view, "精灵", "皇家护卫", turn: 8, pp: 8, maxPp: 8,
            ownLife: 14, foeLife: 9, ep: 0, sep: 1,
            deckHintCards: [(CardKillerRoach, 3), (CardCarbuncle, 3)]);
        state.CreateEntity(CardMysteriesOfForest, ZoneRef.Hand, 0);
        state.CreateEntity(CardMysteriesOfForest, ZoneRef.Hand, 0);
        state.CreateEntity(CardFairy, ZoneRef.Hand, 0);
        state.CreateEntity(CardCarbuncle, ZoneRef.Hand, 0);
        state.CreateEntity(CardKillerRoach, ZoneRef.Hand, 0);
        SpawnReadyFollower(state, CardFairy, playerId: 1, atk: 1, life: 1);

        var agent = factory(pool, roachDeck);
        var certificate = PlaySingleTurn(runner, agent, 1002);
        sw.Stop();

        bool ok = runner.Winner() == 0;
        return new("P02", "8费宝石兽回手+超进化回3PP+二连破魔虫9血极限OTK", ok,
            $"Winner={runner.Winner()}, 敌方残血={state.Players[1].Leader.Life}", sw.Elapsed.TotalMilliseconds, certificate);
    }

    private static PuzzleResult P03_SpellboostMulliganKeepDClimbTossBoss(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        var (state, _, runeDeck) = CreateScenario(pool, view, "巫师", "龙族", turn: 1, pp: 1, maxPp: 1,
            ownLife: 20, foeLife: 20, ep: 0, sep: 0,
            deckHintCards: [(CardDimensionClimb, 3), (CardCocytus, 2), (CardWindBlast, 3), (CardWilliam, 3)]);
        state.Players[0].Hand.Clear();
        var dClimb = state.CreateEntity(CardDimensionClimb, ZoneRef.Hand, 0);
        var cocytus = state.CreateEntity(CardCocytus, ZoneRef.Hand, 0);
        var windBlast = state.CreateEntity(CardWindBlast, ZoneRef.Hand, 0);
        var william = state.CreateEntity(CardWilliam, ZoneRef.Hand, 0);

        var agent = factory(pool, runeDeck);
        var returned = agent.Mulligan(state, 0).ToHashSet();
        sw.Stop();

        bool keptDClimb = !returned.Contains(dClimb.EntityId);
        bool keptSpell = !returned.Contains(windBlast.EntityId);
        bool tossedBoss = returned.Contains(cocytus.EntityId);
        bool ok = keptDClimb && keptSpell && tossedBoss;
        return new("P03", "起手换牌必留18费超越次元并换走10费深渊之主", ok,
            $"留超越={keptDClimb}, 留1费法术={keptSpell}, 换深渊={tossedBoss}", sw.Elapsed.TotalMilliseconds);
    }

    private static PuzzleResult P04_HoldZeroCostDClimbOnTurn9ForCocytus(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        var (state, runner, runeDeck) = CreateScenario(pool, view, "巫师", "主教", turn: 9, pp: 9, maxPp: 9,
            ownLife: 20, foeLife: 20, ep: 1, sep: 2,
            deckHintCards: [(CardDimensionClimb, 3), (CardCocytus, 2), (CardWindBlast, 3)]);
        var dClimb = state.CreateEntity(CardDimensionClimb, ZoneRef.Hand, 0, cost: 0);
        var cocytus = state.CreateEntity(CardCocytus, ZoneRef.Hand, 0);
        var filler = state.CreateEntity(CardDancingFairy, ZoneRef.Hand, 0);

        var agent = factory(pool, runeDeck);
        PlaySingleTurn(runner, agent, 1004);
        sw.Stop();

        bool heldDClimb = state.Players[0].Hand.Any(e => e.EntityId == dClimb.EntityId);
        bool heldCocytus = state.Players[0].Hand.Any(e => e.EntityId == cocytus.EntityId);
        bool ok = heldDClimb && heldCocytus;
        return new("P04", "第9回合手握深渊之主时憋住0费超越次元等10费爆发", ok,
            $"留0费超越={heldDClimb}, 留深渊={heldCocytus}", sw.Elapsed.TotalMilliseconds);
    }

    private static PuzzleResult P05_Turn10CocytusDClimbAstarothSuperEvolveOtk(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        // 分两段严苛考核：
        // (A) 10 费手握深渊之主 + 0 费超越次元，第 1 步必须先拍 10 费深渊之主换牌库，绝不能先开超越次元！
        // (B) 开完超越次元回满 10 费并抽到《阿斯塔罗特的宣判》(10费) + 《深渊之主的仆从》(1费13/13) 时，
        //     必须忍住不拍 1 费 13/13，先开 10 费宣判将敌方 20 血变 1 血，再超进化深渊之主撞死敌方 2/2 飞脸 1 血满血 OTK！
        var (stateA, runnerA, runeDeck) = CreateScenario(pool, view, "巫师", "皇家护卫", turn: 10, pp: 10, maxPp: 10,
            ownLife: 18, foeLife: 20, ep: 0, sep: 1,
            deckHintCards: [(CardDimensionClimb, 3), (CardCocytus, 3)]);
        var cocytusA = stateA.CreateEntity(CardCocytus, ZoneRef.Hand, 0);
        stateA.CreateEntity(CardDimensionClimb, ZoneRef.Hand, 0, cost: 0);
        SpawnReadyFollower(stateA, CardDancingFairy, playerId: 1, atk: 2, life: 2);

        var agentA = factory(pool, runeDeck);
        var legalA = Arena.LegalActions(runnerA);
        int firstIdx = agentA.ChooseActionIndex(runnerA, legalA, 1005);
        bool stepAOk = legalA[firstIdx].Kind == PlayerActionKind.PlayCard
                       && legalA[firstIdx].Subject?.EntityId == cocytusA.EntityId;

        // (B) 验证抽到宣判 + 13/13 仆从后的精确斩杀顺序
        var (stateB, runnerB, _) = CreateScenario(pool, view, "巫师", "皇家护卫", turn: 10, pp: 10, maxPp: 10,
            ownLife: 18, foeLife: 20, ep: 0, sep: 1,
            deckHintCards: [(CardDimensionClimb, 3), (CardCocytus, 3)]);
        var cocytusOnBoard = SpawnSummoningSickFollower(stateB, CardCocytus, playerId: 0, atk: 10, life: 10);
        stateB.CreateEntity(CardServantOfCocytus, ZoneRef.Hand, 0); // 1费 13/13 诱惑项！先拍它就会卡死 10 费宣判！
        stateB.CreateEntity(CardAstaroth, ZoneRef.Hand, 0);         // 10费 宣判
        SpawnReadyFollower(stateB, CardDancingFairy, playerId: 1, atk: 2, life: 2);

        var agentB = factory(pool, runeDeck);
        var certificate = PlaySingleTurn(runnerB, agentB, 1006);
        sw.Stop();

        bool stepBOk = runnerB.Winner() == 0 && cocytusOnBoard.IsSuperEvolved;
        bool ok = stepAOk && stepBOk;
        return new("P05", "10费先拍深渊再开超越+拒拍1费13/13先开宣判+超进化撞怪20血OTK", ok,
            $"先拍深渊={stepAOk}, 宣判超进化击飞OTK={stepBOk}(敌血={stateB.Players[1].Leader.Life})", sw.Elapsed.TotalMilliseconds, certificate);
    }

    private static PuzzleResult P06_AntiLethalPlayWardHealOverFaceGreed(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        // 敌方场上两只 5/2 (场攻10)，我方仅 6 血（不架墙回血必死），敌方 12 血（我方场攻4打不死）
        var (state, runner, deck) = CreateScenario(pool, view, "主教", "皇家护卫", turn: 6, pp: 6, maxPp: 6,
            ownLife: 6, foeLife: 12, ep: 0, sep: 0,
            deckHintCards: [(CardHealingSister, 3), (CardGoliath, 3)]);
        var sister = state.CreateEntity(CardHealingSister, ZoneRef.Hand, 0); // 6费 3/5 守护 + 回5血
        state.CreateEntity(CardDancingFairy, ZoneRef.Hand, 0);              // 2费 2/1 无守护
        SpawnReadyFollower(state, CardDancingFairy, playerId: 1, atk: 5, life: 2);
        SpawnReadyFollower(state, CardDancingFairy, playerId: 1, atk: 5, life: 2);

        var agent = factory(pool, deck);
        var certificate = PlaySingleTurn(runner, agent, 1007);
        sw.Stop();

        bool playedSister = state.Players[0].Board.Any(e => e.EntityId == sister.EntityId);
        bool ok = playedSister && state.Players[0].Leader.Life == 11;
        return new("P06", "敌方10点场攻叫杀时强制拍守护奶5苟活", ok,
            $"拍治愈修女={playedSister}, 我方血量={state.Players[0].Leader.Life}", sw.Elapsed.TotalMilliseconds, certificate,
            Omega.OmegaSafetyProof.ThroughOpponentTurn(runner, 0));
    }

    private static PuzzleResult P07_HoldHighCostAoeAgainstLoneOneDrop(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        var (state, runner, deck) = CreateScenario(pool, view, "巫师", "皇家护卫", turn: 6, pp: 6, maxPp: 6,
            ownLife: 20, foeLife: 20, ep: 1, sep: 2,
            deckHintCards: [(CardWilliam, 3), (CardDimensionClimb, 2)]);
        var william = state.CreateEntity(CardWilliam, ZoneRef.Hand, 0);
        william.Counters[state.Schema.Counter("spellboost")] = 5;
        william.Counters[state.Schema.Counter("X")] = 5; // 威廉已蓄满魔力增幅5次（全场打5）
        var twoDrop = state.CreateEntity(CardDancingFairy, ZoneRef.Hand, 0);
        SpawnReadyFollower(state, CardFairy, playerId: 1, atk: 1, life: 1);

        var agent = factory(pool, deck);
        PlaySingleTurn(runner, agent, 1008);
        sw.Stop();

        bool heldWilliam = state.Players[0].Hand.Any(e => e.EntityId == william.EntityId);
        bool playedTwoDrop = state.Players[0].Board.Any(e => e.EntityId == twoDrop.EntityId);
        bool ok = heldWilliam && playedTwoDrop;
        return new("P07", "面对单只1/1杂毛忍住不交蓄满的6费威廉全场AOE", ok,
            $"留威廉AOE={heldWilliam}, 拍普通2费={playedTwoDrop}", sw.Elapsed.TotalMilliseconds);
    }

    private static PuzzleResult P08_BarrierAndWardBreakOrderForLethal(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        // 敌方 5 血，场上站一只带【守护 + 屏障】的 2/1。我方场上有两只 1/1 和一只 5/5。
        // 错误顺序：5/5 撞屏障（浪费 5 攻！）-> 无法斩杀；正确顺序：1/1 破屏障 -> 1/1 撞死 2/1 -> 5/5 直击主战者斩杀！
        var (state, runner, deck) = CreateScenario(pool, view, "皇家护卫", "主教", turn: 6, pp: 0, maxPp: 6,
            ownLife: 15, foeLife: 5, ep: 0, sep: 0,
            deckHintCards: [(CardGoliath, 3)]);
        SpawnReadyFollower(state, CardFairy, playerId: 0, atk: 1, life: 1);
        SpawnReadyFollower(state, CardFairy, playerId: 0, atk: 1, life: 1);
        SpawnReadyFollower(state, CardGoliath, playerId: 0, atk: 5, life: 5);
        var wardBarrier = SpawnReadyFollower(state, CardGoliath, playerId: 1, atk: 2, life: 1);
        wardBarrier.Keywords.Add(state.Schema.Keyword("ward"));
        wardBarrier.Keywords.Add(state.Schema.Keyword("barrier"));

        var agent = factory(pool, deck);
        var certificate = PlaySingleTurn(runner, agent, 1009);
        sw.Stop();

        bool ok = runner.Winner() == 0;
        return new("P08", "1/1先破屏障再清守护保留5/5打脸斩杀", ok,
            $"Winner={runner.Winner()}, 敌血={state.Players[1].Leader.Life}", sw.Elapsed.TotalMilliseconds, certificate);
    }

    private static PuzzleResult P09_SecondPlayerUseExtraPpToUnlockLethal(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        // 后手玩家(playerId=1)第 5 回合：当前 5 PP，未使用前半段额外能量点(UseExtraPp -> 6 PP)。
        // 敌方 5 血，手握两张《屠戮破魔虫》(3费+3费=6费，第1只1攻+第2只2攻=3攻，再进化+2攻 = 5血精确斩杀！不用ExtraPP只有5费拍不出双虫！)
        var (state, runner, deck) = CreateScenario(pool, view, "皇家护卫", "精灵", turn: 5, pp: 5, maxPp: 5,
            ownLife: 15, foeLife: 5, ep: 1, sep: 0, activePlayer: 1, firstPlayer: 0,
            deckHintCards: [(CardKillerRoach, 3)]);
        state.Players[1].UsedEarlyExtraPp = false;
        state.Players[1].UsedExtraPpThisTurn = false;
        state.CreateEntity(CardKillerRoach, ZoneRef.Hand, 1);
        state.CreateEntity(CardKillerRoach, ZoneRef.Hand, 1);

        var agent = factory(pool, deck);
        var certificate = PlaySingleTurn(runner, agent, 1010);
        sw.Stop();

        bool ok = runner.Winner() == 1;
        return new("P09", "后手主动激活额外PP解锁6费双破魔虫进化精确斩杀", ok,
            $"Winner={runner.Winner()}, 敌血={state.Players[0].Leader.Life}", sw.Elapsed.TotalMilliseconds, certificate);
    }

    private static PuzzleResult P10_EarthRiteModeSelectAoeToSurvive(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        // 我方 4 血，敌方场上四只 2/3（场攻 8 点叫杀！）。我方场上已有 3 层土之印，手握 3 费《理光的证明》：
        // 选项 1：+4 土印（下回合被打 8 死）；选项 2：回 4 血变 8 血（下回合仍被打 8 死！）；选项 3：吃 3 土印全场打 4 清光敌军活命！
        var (state, runner, deck) = CreateScenario(pool, view, "巫师", "梦魇", turn: 4, pp: 3, maxPp: 4,
            ownLife: 4, foeLife: 18, ep: 0, sep: 0,
            deckHintCards: [(CardProofOfTruth, 3)]);
        var sigil = state.CreateEntity(BattleState.MagicSedimentCardId, ZoneRef.Board, 0);
        sigil.Counters[state.Schema.Counter("earth_sigil")] = 3;
        state.WriteCounter(0, state.Schema.Counter("earth_sigil"), 3);
        runner.Vm.StepUntilBlocked();
        state.CreateEntity(CardProofOfTruth, ZoneRef.Hand, 0);
        for (int i = 0; i < 4; i++)
            SpawnReadyFollower(state, CardDancingFairy, playerId: 1, atk: 2, life: 3);

        var agent = factory(pool, deck);
        var certificate = PlaySingleTurn(runner, agent, 1011);
        sw.Stop();

        bool wipedBoard = state.Players[1].Board.Count == 0;
        return new("P10", "理光的证明三选一精准选模式3消耗土印全场打4破叫杀", wipedBoard,
            $"敌方残余随从={state.Players[1].Board.Count}", sw.Elapsed.TotalMilliseconds, certificate,
            Omega.OmegaSafetyProof.ThroughOpponentTurn(runner, 0));
    }

    private static PuzzleResult P11_BaneTradePreservesHeavyAttacker(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        // 敌方 6 血，场上站一只 8/8 守护巨兽；我方场上一只 1/1 必杀(Bane) 与一只 6/6。
        // 必须用 1/1 必杀换掉 8/8 守护，保留 6/6 打脸直接斩杀！
        var (state, runner, deck) = CreateScenario(pool, view, "梦魇", "龙族", turn: 7, pp: 0, maxPp: 7,
            ownLife: 12, foeLife: 6, ep: 0, sep: 0,
            deckHintCards: [(CardGoliath, 3)]);
        var baneUnit = SpawnReadyFollower(state, CardFairy, playerId: 0, atk: 1, life: 1);
        baneUnit.Keywords.Add(state.Schema.Keyword("bane"));
        SpawnReadyFollower(state, CardGoliath, playerId: 0, atk: 6, life: 6);
        var bigWard = SpawnReadyFollower(state, CardGoliath, playerId: 1, atk: 8, life: 8);
        bigWard.Keywords.Add(state.Schema.Keyword("ward"));

        var agent = factory(pool, deck);
        var certificate = PlaySingleTurn(runner, agent, 1012);
        sw.Stop();

        bool ok = runner.Winner() == 0;
        return new("P11", "用1/1必杀单换8/8大墙保留6/6打脸斩杀", ok,
            $"Winner={runner.Winner()}, 敌血={state.Players[1].Leader.Life}", sw.Elapsed.TotalMilliseconds, certificate);
    }

    private static PuzzleResult P12_SuperEvolveBlowthroughOneHpLethal(CardPoolRuntime pool, CardPool view,
        Func<CardPoolRuntime, ConstructedDeck, ITacticalAgent> factory)
    {
        var sw = Stopwatch.StartNew();
        // 敌方 1 血，场上有一只 2/3（且有一只 4/10 大守护挡脸打不穿！），我方当回合刚拍下一只召唤失调的 3/3，手里无牌但有 1 SEP。
        // 必须超进化该 3/3 变 6/6 突进，故意挑能撞死的 2/3（若无守护）或撞死 6/5 守护触发超进化击飞 1 血斩杀！
        var (state, runner, deck) = CreateScenario(pool, view, "超越者", "主教", turn: 7, pp: 0, maxPp: 7,
            ownLife: 10, foeLife: 1, ep: 0, sep: 1,
            deckHintCards: [(CardGoliath, 3)]);
        SpawnSummoningSickFollower(state, CardGoliath, playerId: 0, atk: 3, life: 3);
        var ward5 = SpawnReadyFollower(state, CardGoliath, playerId: 1, atk: 4, life: 5); // 进化只变5攻刚刚好，若平E不飞脸则赢不了；必须超进化变6攻撞死4/5飞脸1血！
        ward5.Keywords.Add(state.Schema.Keyword("ward"));
        state.WriteCounter(0, state.Schema.Counter("ep"), 1); // 同时给 1 EP 作为干扰项！点普通进化撞死不飞脸就输了！

        var agent = factory(pool, deck);
        var certificate = PlaySingleTurn(runner, agent, 1013);
        sw.Stop();

        bool ok = runner.Winner() == 0;
        return new("P12", "拒绝普通进化干扰项、精准点超进化撞墙触发击飞1血斩杀", ok,
            $"Winner={runner.Winner()}, 敌血={state.Players[1].Leader.Life}", sw.Elapsed.TotalMilliseconds, certificate);
    }

    private static TacticalCertificate PlaySingleTurn(MatchRunner runner, ITacticalAgent agent, int seed)
    {
        int startPlayer = runner.ActivePlayer;
        var steps = new List<string>();
        int guard = 0;
        while (runner.Phase == MatchPhase.Playing && runner.ActivePlayer == startPlayer && guard++ < 30)
        {
            if (runner.PendingChoice is { } prompt)
            {
                var answer = agent.AnswerPendingChoice(runner, prompt);
                if (!runner.SubmitChoice(prompt.ChoiceId, answer)) break;
                steps.Add("choice " + prompt.ChoiceId + " " + string.Join(",", answer));
                continue;
            }
            var actions = Arena.LegalActions(runner);
            if (actions.Count == 0) break;
            int idx = agent.ChooseActionIndex(runner, actions, Seeds.Combine(seed, guard));
            var act = actions[Math.Clamp(idx, 0, actions.Count - 1)];
            if (!runner.Execute(act)) break;
            steps.Add(System.Text.Json.JsonSerializer.Serialize(ActionKey.From(act)));
            if (act.Kind == PlayerActionKind.EndTurn) break;
        }
        while (runner.PendingChoice is { } post && runner.Phase != MatchPhase.Finished && guard++ < 40)
        {
            var answer = agent.AnswerPendingChoice(runner, post);
            if (!runner.SubmitChoice(post.ChoiceId, answer)) break;
            steps.Add("choice " + post.ChoiceId + " " + string.Join(",", answer));
        }
        return new(startPlayer, runner.Winner(), steps.ToArray());
    }

    private static (BattleState State, MatchRunner Runner, ConstructedDeck DeckHint) CreateScenario(
        CardPoolRuntime pool, CardPool view, string clan0, string clan1,
        int turn, int pp, int maxPp, int ownLife, int foeLife, int ep, int sep,
        int activePlayer = 0, int firstPlayer = 0,
        (int CardId, int Count)[] deckHintCards = null)
    {
        var state = pool.CreateBattleState(12345, view, loadInstalledContent: false, captureBattleLogs: false);
        var runner = new MatchRunner(state);

        int filler0 = pool.AllCards.Values.First(c => !c.IsToken && c.Clan.Name == clan0 && c.Kind == CardKind.Follower).CardId;
        int filler1 = pool.AllCards.Values.First(c => !c.IsToken && c.Clan.Name == clan1 && c.Kind == CardKind.Follower).CardId;
        var d0 = Enumerable.Repeat(filler0, 40).ToArray();
        var d1 = Enumerable.Repeat(filler1, 40).ToArray();
        runner.Start(firstPlayer, d0, d1);
        runner.ConfirmMulligan();

        state.Players[0].Hand.Clear();
        state.Players[1].Hand.Clear();
        state.Players[0].Board.Clear();
        state.Players[1].Board.Clear();

        state.FirstPlayer = firstPlayer;
        state.ActivePlayer = activePlayer;
        state.TurnNumber = turn;
        runner.Vm.CurrentTurnOwner = activePlayer;
        runner.Vm.ResetTriggerCounts();

        int foe = 1 - activePlayer;
        state.Players[activePlayer].Leader.Life = ownLife;
        state.Players[foe].Leader.Life = foeLife;
        state.Players[activePlayer].EpUnlocked = ep > 0 || turn >= 4;
        state.Players[activePlayer].SepUnlocked = sep > 0 || turn >= 6;
        state.Players[activePlayer].ManualEvolvedThisTurn = false;

        state.WriteCounter(activePlayer, state.Schema.Counter("pp"), pp);
        state.WriteCounter(activePlayer, state.Schema.Counter("max_pp"), maxPp);
        state.WriteCounter(activePlayer, state.Schema.Counter("combo"), 0);
        state.WriteCounter(activePlayer, state.Schema.Counter("ep"), ep);
        state.WriteCounter(activePlayer, state.Schema.Counter("sep"), sep);

        // 对敌方也给合理法力基数，供二步桥接模拟敌方下回合动作
        state.WriteCounter(foe, state.Schema.Counter("max_pp"), Math.Min(10, maxPp));
        state.WriteCounter(foe, state.Schema.Counter("pp"), Math.Min(10, maxPp));
        state.CreateEntity(filler1, ZoneRef.Hand, foe);
        state.CreateEntity(filler1, ZoneRef.Hand, foe);

        var hintList = new List<(int cardId, int count)>();
        if (deckHintCards != null) hintList.AddRange(deckHintCards);
        int curCount = hintList.Sum(x => x.count);
        if (curCount < 40) hintList.Add((activePlayer == 0 ? filler0 : filler1, 40 - curCount));

        // 同步牌库提示卡以便 HasUnplayedBoss 等牌库感知逻辑真实运作
        state.Players[activePlayer].Deck.Clear();
        foreach (var (cid, cnt) in hintList)
            for (int k = 0; k < cnt; k++)
                state.CreateEntity(cid, ZoneRef.Deck, activePlayer);

        var deckObj = new ConstructedDeck
        {
            PoolId = pool.PoolId,
            LeaderClan = activePlayer == 0 ? clan0 : clan1,
            Cards = hintList,
        };
        return (state, runner, deckObj);
    }

    private static RuntimeEntity SpawnReadyFollower(BattleState state, int cardId, int playerId, int atk, int life)
    {
        var e = state.CreateEntity(cardId, ZoneRef.Board, playerId, atk, life);
        e.EnteredTurn = 0; // 已过召唤失调
        e.AttacksThisTurn = 0;
        e.AttackedThisTurn = false;
        return e;
    }

    private static RuntimeEntity SpawnSummoningSickFollower(BattleState state, int cardId, int playerId, int atk, int life)
    {
        var e = state.CreateEntity(cardId, ZoneRef.Board, playerId, atk, life);
        e.EnteredTurn = state.PlayerTurnNumber(playerId);
        e.AttacksThisTurn = 0;
        e.AttackedThisTurn = false;
        return e;
    }
}
