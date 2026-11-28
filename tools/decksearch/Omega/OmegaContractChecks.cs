using System.Text.Json;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

internal static class OmegaContractChecks
{
    public static int Run()
    {
        var damage = new DealDamageNode { Target = TargetSpec.OpponentLeader, Amount = NumExpr.Const(1) };
        var heal = new RestoreLifeNode { Target = TargetSpec.SelfLeader, Amount = NumExpr.Const(2) };
        var a = Rules(1, damage, heal);
        var b = Rules(2, heal, damage);
        var same = Rules(3, damage, heal);
        Require(a != b && a == same, "ordered AST distinguishes branch roles without the outer card ID");

        string root = Stage1SelfTest.FindGameRoot();
        var settings = OmegaTrainingPipeline.CreateStandardSubsetSettings(root);
        var pool = settings.LoadPool(root);
        var view = pool.ToCardPoolView();
        var encoder = new OmegaEncoder(pool);
        var (_, test) = OmegaTrainingPipeline.BuildDisjointTrainAndHoldoutDecks(pool, view, settings, encoder);
        var state = pool.CreateBattleState(1128, view, loadInstalledContent: false, captureBattleLogs: false);
        var runner = new MatchRunner(state);
        runner.StartWithProfiles(0, test[0].Deck, test[0].Profile, test[3].Deck, test[3].Profile);
        runner.ConfirmMulligan();
        state.WriteCounter(0, state.Schema.Counter("pp"), 10);
        state.WriteCounter(0, state.Schema.Counter("max_pp"), 10);
        var tracker = new PublicHandTracker(0);
        var actions = Arena.SmartLegalActions(runner);
        Require(actions.Count > 1, "fixture offers decisions");
        var profiles = encoder.SemanticProfiles.ToDictionary();
        BootstrapBeamTeacher NewTeacher() => new(pool, test[0].Deck, profiles,
            beamWidth: 3, maxDepth: 2, bridgeTopK: 0, determinizations: 1);
        int baselineDecision = NewTeacher().ChooseActionIndex(runner, actions, 404, tracker);
        var obs = JsonSerializer.Serialize(encoder.EncodeMainPhase(runner, actions, 0, tracker));
        var publicPrior = Array.Empty<(CardDef, double)>();
        var beforeClone = state.CloneDeterminized(0, 1129, publicPrior);
        var before = Fingerprint(beforeClone.Players[1].Hand, beforeClone.Players[1].Deck);
        var enemy = state.Players[1];
        var original = Fingerprint(enemy.Hand, enemy.Deck);
        CardDef alternative = pool.AllCards.Values.First(c => !c.IsToken && c.Kind == CardKind.Spell);
        foreach (var entity in enemy.Hand.Concat(enemy.Deck).Where(e => !e.IsRevealed))
            entity.Def = entity.OriginalDef = alternative;
        Require(original != Fingerprint(enemy.Hand, enemy.Deck), "fixture really changes hidden truth");
        var afterClone = state.CloneDeterminized(0, 1129, publicPrior);
        Require(before == Fingerprint(afterClone.Players[1].Hand, afterClone.Players[1].Deck),
            "public prior is invariant to changed hidden truth");
        Require(obs == JsonSerializer.Serialize(encoder.EncodeMainPhase(runner, actions, 0, tracker)),
            "visible encoding is invariant to changed hidden truth");
        Require(baselineDecision == NewTeacher().ChooseActionIndex(runner, actions, 404, tracker),
            "fair teacher is invariant to changed hidden truth");
        ProgressDocLogger.Log("", "Omega contract checks passed.");
        return 0;

        static string Rules(int id, EffectNode first, EffectNode second) => OmegaEncoder.OrderedRules(new CardDef
        {
            CardId = id, Name = "fixture-" + id, Kind = CardKind.Spell, BaseCost = 2,
            Abilities = [new AbilityDef { Body = [new ConditionalNode
            {
                Condition = new ConstBoolExpr(true), Then = [first], Else = [second]
            }] }]
        });
    }

    private static string Fingerprint(IEnumerable<RuntimeEntity> hand, IEnumerable<RuntimeEntity> deck)
        => string.Join(",", hand.Select(e => e.Def.CardId)) + "|" + string.Join(",", deck.Select(e => e.Def.CardId));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
