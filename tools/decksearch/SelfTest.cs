using System.Text.Json;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch;

internal static class SelfTest
{
    internal static void Run()
    {
        var result = RunSearch(2);
        var single = RunSearch(1);
        Require(JsonSerializer.Serialize(result) == JsonSerializer.Serialize(single), "跨 worker 数的运行结果应相同");
        Require(result.GamesPlayed > 0 && result.InvalidPairs == 0, "实战搜索应产出有效结果");
        Require(result.PolicyTraining.Games >= 16 && result.PolicyTraining.TrainingRounds.Count == 1, "策略训练必须消费独立实战预算");
        Require(result.Finalists.Any(x => x.Ai == "纯职业") && result.Finalists.Any(x => x.Ai == "限定思路"), "两个搜索组均有入围牌");
        foreach (var item in result.Finalists.Concat(result.FinalOpponents))
        {
            Require(item.Cards.Sum(c => c.Count) == 6, "构筑张数");
            if (item.Ai == "纯职业")
                Require(item.Cards.All(c => c.CardId < 998110), "纯职业不应选中中立牌");
            if (item.Ai == "限定思路")
            {
                Require(item.Cards.All(c => c.CardId is 998101 or 998102 or 998110 or 998111), "指定卡片范围");
                Require(item.Cards.Any(c => c.CardId == 998110 && c.Count >= 2), "必带牌数量");
            }
        }
        Require(result.Finalists.All(x => x.Matchups.All(m => m.Result.ValidPairs == 2)), "复验使用单独的对战预算");
        Require(result.FinalOpponents.Any(x => x.Ai == "纯职业" && x.Key == "998101x3,998102x3"), "预置牌组保留为对照");
        TestFusion();
        TestPilot();
        Stage1SelfTest.Run(verbose: true);
        TacticalBenchmarkSuite.RunAndRequireAll(verbose: true);
        Console.WriteLine($"通过：独立构筑约束、预置对照、并行重现性、策略训练、{result.GamesPlayed} 局后台对战、多材料融合、守护与斩杀。");
    }

    private static SearchReport RunSearch(int workers)
    {
        var settings = new SearchSettings
        {
            Seed = 343, Workers = workers, Generations = 2, PopulationPerAi = 3, SurvivorsPerAi = 1,
            ScreeningPairs = 1, FinalPairs = 2, OpponentsPerAi = 1,
            PolicyTrainingRounds = 1, PolicyTrainingPairs = 1,
            Ais = new[]
            {
                new AiSettings { Id = "纯职业", LeaderClan = "精灵", IncludeNeutral = false,
                    SeedDecks = new[] { new Dictionary<int, int> { [998101] = 3, [998102] = 3 } } },
                new AiSettings { Id = "限定思路", LeaderClan = "精灵", AllowedCardIds = new[] { 998101, 998102, 998110, 998111 },
                    RequiredCopies = new() { [998110] = 2 } },
            },
        };
        settings.Validate();
        return new Tournament(settings, Fixture).Run(null, CancellationToken.None);
    }

    private static CardPoolRuntime Fixture()
    {
        var schema = GameSchema.CreateDefault();
        var runtime = new CardPoolRuntime
        {
            PoolId = "deck-search-fixture", Schema = schema,
            EnabledPackIds = new() { "fixture" },
            Rules = new MatchRules { MinDeckSize = 6, MaxDeckSize = 6, StartingHandSize = 2, LeaderInitialLife = 10,
                LeaderMaxLife = 10 },
            DeckDefs = DeckDefTable.CreateDefault(),
        };
        Add(998101, "精灵", 1, 1, 2);
        Add(998102, "精灵", 2, 3, 1);
        Add(998103, "精灵", 3, 2, 4);
        Add(998104, "精灵", 2, 2, 3);
        Add(998110, "中立", 1, 2, 1);
        Add(998111, "中立", 2, 2, 2);
        return runtime;

        void Add(int id, string clan, int cost, int attack, int life)
            => runtime.RegisterCompiledCard(new CardDef { CardId = id, Kind = CardKind.Follower, PackId = "fixture",
                Clan = schema.Clan(clan), Name = "Test " + id, BaseCost = cost, BaseAttack = attack, BaseLife = life });
    }

    private static void TestFusion()
    {
        var runtime = Fixture();
        var state = new BattleState(runtime.Schema, seed: 147, rules: runtime.Rules, loadInstalledContent: false);
        foreach (var def in runtime.AllCards.Values) state.RegisterCard(def);
        state.RegisterCard(new CardDef { CardId = 998112, Kind = CardKind.Follower, BaseCost = 2, BaseLife = 2, HasFuse = true });
        var runner = new MatchRunner(state);
        var deck = Enumerable.Repeat(998101, 6).ToArray();
        runner.Start(0, deck, deck);
        runner.ConfirmMulligan();
        var host = state.CreateEntity(998112, ZoneRef.Hand, 0);
        var choice = Arena.LegalActions(runner).FirstOrDefault(a =>
            a.Kind == PlayerActionKind.FuseCards && a.Subject == host && a.Materials.Count == 2);
        Require(choice != null && runner.Execute(choice)
            && state.ReadEntityCounter(host, state.Schema.Counter("fuse_count")) == 2, "两材料融合必须实际提交并结算");
    }

    private static void TestPilot()
    {
        var pilot = new Pilot(new AiSettings(), 2);
        var face = new CardView(3, 1, ZoneRef.Leader, 0, 0, 4, 20,
            0, false, false, false, false, false, false, 0, 0, 0);
        var attacker = face with { Id = 1, Owner = 0, Zone = ZoneRef.Board, Attack = 4, CombatDamage = 4 };
        var options = new[]
        {
            new ActionView(PlayerActionKind.EndTurn, null, null, Array.Empty<CardView>()),
            new ActionView(PlayerActionKind.Attack, attacker, face, Array.Empty<CardView>()),
        };
        var board = new PositionView(0, 5, 10, 4, 2, 1, false, false, Array.Empty<int>(), 3, 0, 3);
        Require(pilot.ChooseAction(board, options) == 1, "合法的公开斩杀优先");

        var ward = face with { Id = 4, Zone = ZoneRef.Board, Follower = true, Ward = true, Life = 2 };
        var cleanup = attacker with { Id = 2, Attack = 2, CombatDamage = 2 };
        var wardOptions = new[]
        {
            options[0],
            new ActionView(PlayerActionKind.Attack, attacker, ward, Array.Empty<CardView>(), true, true),
            new ActionView(PlayerActionKind.Attack, cleanup, ward, Array.Empty<CardView>(), false, true),
        };
        Require(pilot.ChooseAction(board with { EnemyWards = new[] { ward.Id } }, wardOptions) == 2,
            "清守护时应保留可攻击主战者的斩杀伤害");
    }

    private static void Require(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("自测失败：" + message);
    }
}
