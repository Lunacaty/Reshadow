using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch;

internal sealed record GameResult(int Winner, int Decisions, string Error = null);
internal sealed record ReplayCard(string Name, bool Follower, int Attack, int Life);
internal sealed record ReplaySide(int Life, int Pp, int Hand, int Deck, IReadOnlyList<ReplayCard> Board);
internal sealed record ReplayFrame(int Turn, int Player, string Action, string Source, string Target, ReplaySide[] Sides);
internal sealed record MatchSample(string Candidate, string Opponent, int Seed, int Winner, string Error,
    IReadOnlyList<ReplayFrame> Frames);

internal sealed class Arena(CardPoolRuntime runtime, int maxDecisions)
{
    // 该实例由一个 worker 独占。规则执行时会注册符号或调整 Schema 计数器上限。
    internal CardPool View { get; } = runtime.ToCardPoolView();

    internal GameResult Play(Candidate a, Candidate b, int seed, int firstPlayer, PolicyWeights policyA, PolicyWeights policyB,
        List<ReplayFrame> frames = null, CancellationToken cancellation = default)
    {
        int decisions = 0;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var state = runtime.CreateBattleState(seed, View, loadInstalledContent: false, captureBattleLogs: false);
            var runner = new MatchRunner(state);
            var pilots = new[] { new Pilot(a.Ai, Seeds.Combine(seed, 81), policyA), new Pilot(b.Ai, Seeds.Combine(seed, 82), policyB) };

            runner.StartWithProfiles(firstPlayer, a.Deck, a.Profile, b.Deck, b.Profile);
            if (!ResolveOpening()) return Error("开局未到达换牌阶段。");
            for (int player = 0; player < 2; player++)
            {
                var hand = state.Players[player].Hand;
                var returning = pilots[player].Mulligan(hand.Select(e => PilotObservations.VisibleCard(state, e, player)).ToArray())
                    .ToHashSet();
                runner.Mulligan(player, hand.Where(e => returning.Contains(e.EntityId)).ToArray());
            }
            runner.ConfirmMulligan();
            Record(firstPlayer, state.PlayerTurnNumber(firstPlayer), "Opening");

            while (runner.Phase != MatchPhase.Finished && decisions < maxDecisions)
            {
                cancellation.ThrowIfCancellationRequested();
                if (runner.Vm.Status == VmStatus.Faulted) return Error(runner.Vm.FaultMessage);
                decisions++;
                if (runner.PendingChoice is { } choice)
                {
                    int choiceTurn = state.PlayerTurnNumber(choice.PlayerId);
                    var answer = Choices(runner, choice, pilots[choice.PlayerId]);
                    if (!runner.SubmitChoice(choice.ChoiceId, answer) && runner.Phase != MatchPhase.Finished)
                        return Error("引擎拒绝了一次选择。");
                    Record(choice.PlayerId, choiceTurn, "Choice");
                    continue;
                }

                var actions = LegalActions(runner);
                if (actions.Count == 0) return Error("对局未结束，但没有待选项或合法动作。");
                int player = runner.ActivePlayer;
                int turnBefore = state.PlayerTurnNumber(player);
                var board = Board(state, player);
                var actionViews = actions.Select(action => Describe(runner, action, player)).ToArray();
                int index = pilots[player].ChooseAction(board, actionViews);
                var action = actions[index];
                string source = frames == null ? null : Name(action.Subject);
                string target = frames == null ? null : Name(action.Target);
                if (!runner.Execute(action) && runner.Phase != MatchPhase.Finished)
                    return Error($"引擎拒绝了合法动作 {action}。");
                if (frames != null) Record(player, turnBefore, action.Kind.ToString(), source, target);
            }
            if (runner.Vm.Status == VmStatus.Faulted) return Error(runner.Vm.FaultMessage);
            if (state.UnresolvedSpawnCount != 0)
                return Error($"有 {state.UnresolvedSpawnCount} 次生成引用了未加载的卡。");
            if (runner.Phase != MatchPhase.Finished) return Error("达到对局决策数上限。");
            int winner = runner.Winner();
            return winner is 0 or 1 or -2 ? new GameResult(winner, decisions) : Error("对局结束后没有可用的赛果。");

            bool ResolveOpening()
            {
                while (runner.PendingChoice is { } choice && decisions++ < maxDecisions)
                    runner.SubmitChoice(choice.ChoiceId, Choices(runner, choice, pilots[choice.PlayerId]));
                return runner.Phase == MatchPhase.Mulligan && runner.PendingChoice == null
                    && runner.Vm.Status != VmStatus.Faulted;
            }

            void Record(int player, int playerTurn, string action, string source = null, string target = null)
            {
                if (frames == null || frames.Count >= 300) return;
                var sides = state.Players.Select(p => new ReplaySide(p.Leader.Life,
                    state.ReadCounter(p.PlayerId, state.Schema.Counter("pp")), p.Hand.Count, p.Deck.Count,
                    p.Board.Select(e => new ReplayCard(Name(e), e.Def?.Kind == CardKind.Follower, e.Attack, e.Life)).ToArray())).ToArray();
                frames.Add(new ReplayFrame(playerTurn, player, action, source, target, sides));
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return Error(ex.Message);
        }

        GameResult Error(string message) => new(-1, decisions, message ?? "对局异常。");
        static string Name(RuntimeEntity entity) => entity?.Zone == ZoneRef.Leader ? "主战者" : CardName(entity?.Def);
    }

    internal static string CardName(CardDef card) => card == null ? null
        : string.IsNullOrWhiteSpace(card.NameChs) ? card.Name : card.NameChs;

    /// <summary>
    /// 受控合法动作枚举：对融合（FuseCards）避免 2^8=256 种材料子集的指数级爆炸，每个融合主体仅保留单材料与最多 2 种双/全材料代表组合。
    /// </summary>
    internal static List<PlayerAction> SmartLegalActions(MatchRunner runner, bool capForFixedPolicy = true)
    {
        using var timing = Omega.OmegaTiming.Begin("legal-actions");
        if (!capForFixedPolicy)
        {
            var full = LegalActions(runner);
            Omega.OmegaTiming.Count("legal-candidates-before-cap", full.Count);
            Omega.OmegaTiming.Count("legal-candidates-after-cap", full.Count);
            return full;
        }
        var actions = runner.GetLegalActions();
        var fuseGroups = actions.Where(x => x.Kind == PlayerActionKind.FuseCards).GroupBy(x => x.Subject).ToArray();
        foreach (var group in fuseGroups)
        {
            var materials = group.SelectMany(x => x.Materials).DistinctBy(e => e.EntityId)
                .OrderBy(e => e.Def?.BaseCost ?? 0).ToArray();
            if (materials.Length >= 2)
            {
                var pair = materials.Take(2).ToArray();
                if (runner.Turns.CanFuseCards(runner.ActivePlayer, group.Key, pair, out _))
                    actions.Add(new PlayerAction { Kind = PlayerActionKind.FuseCards, Subject = group.Key, Materials = pair });
            }
            if (materials.Length >= 3)
            {
                var all = materials.Take(Math.Min(materials.Length, 4)).ToArray();
                if (runner.Turns.CanFuseCards(runner.ActivePlayer, group.Key, all, out _))
                    actions.Add(new PlayerAction { Kind = PlayerActionKind.FuseCards, Subject = group.Key, Materials = all });
            }
        }
        Omega.OmegaTiming.Count("legal-candidates-before-cap", actions.Count);
        if (actions.Count > Omega.OmegaEncoder.MaxActions)
        {
            int maxAct = Omega.OmegaEncoder.MaxActions;
            Omega.OmegaTiming.Count("pruned-legal-actions", actions.Count - maxAct);
            var ranked = actions
                .OrderBy(a => a.Kind switch
                {
                    PlayerActionKind.EndTurn => 0,
                    PlayerActionKind.UseExtraPp => 1,
                    PlayerActionKind.SuperEvolve => 2,
                    PlayerActionKind.Evolve => 3,
                    PlayerActionKind.Attack when a.Target?.Zone == ZoneRef.Leader => 4,
                    PlayerActionKind.PlayCard => 5,
                    PlayerActionKind.Attack => 6,
                    PlayerActionKind.EngageAmulet => 7,
                    _ => 8,
                })
                .ToArray();
            foreach (var group in ranked.Skip(maxAct).GroupBy(a => a.Kind))
                Omega.OmegaTiming.Count($"pruned-legal-{group.Key}", group.Count());
            actions = ranked.Take(maxAct).ToList();
        }
        Omega.OmegaTiming.Count("legal-candidates-after-cap", actions.Count);
        return actions;
    }

    internal static List<PlayerAction> LegalActions(MatchRunner runner)
    {
        var actions = runner.GetLegalActions();
        var fuseGroups = actions.Where(x => x.Kind == PlayerActionKind.FuseCards).GroupBy(x => x.Subject).ToArray();
        foreach (var group in fuseGroups)
        {
            var materials = group.SelectMany(x => x.Materials).DistinctBy(e => e.EntityId).ToArray();
            int width = Math.Min(materials.Length, 8);
            for (int mask = 1; mask < (1 << width); mask++)
            {
                if ((mask & (mask - 1)) == 0) continue;
                Add(Enumerable.Range(0, width).Where(index => (mask & (1 << index)) != 0)
                    .Select(index => materials[index]).ToArray());
            }
            if (materials.Length > width) Add(materials);

            void Add(RuntimeEntity[] selected)
            {
                if (runner.Turns.CanFuseCards(runner.ActivePlayer, group.Key, selected, out _))
                    actions.Add(new PlayerAction { Kind = PlayerActionKind.FuseCards, Subject = group.Key, Materials = selected });
            }
        }
        return actions;
    }

    private static PositionView Board(BattleState state, int player)
    {
        var own = state.Players[player];
        var foe = state.Players[1 - player];
        bool Has(RuntimeEntity e, string keyword) => state.HasEffectiveKeyword(e, state.Schema.Keyword(keyword));
        bool reduced = Has(foe.Leader, "immune_damage") || Has(foe.Leader, "immune_combat_damage")
            || Has(foe.Leader, "damage_cap") || Has(foe.Leader, "redirect_damage_to_enemy_leader")
            || state.QueryDamageModifiers(foe.Leader).Any();
        return new PositionView(player, state.PlayerTurnNumber(player), own.Leader.Life, foe.Leader.Life,
            state.ReadCounter(player, state.Schema.Counter("pp")) + own.BonusPp,
            state.Rules.MaxBoardSize - own.Board.Count, Has(foe.Leader, "barrier"), reduced,
            foe.Board.Where(e => Has(e, "ward") && !Has(e, "ambush") && !Has(e, "intimidate"))
                .Select(e => e.EntityId).ToArray(), Total(own.Board), Total(foe.Board), own.Hand.Count);
        double Total(IEnumerable<RuntimeEntity> board)
            => board.Sum(e => PilotObservations.VisibleCard(state, e, player)?.BoardValue ?? 0);
    }

    private static ActionView Describe(MatchRunner runner, PlayerAction action, int player)
    {
        var state = runner.State;
        int? cost = action.Kind == PlayerActionKind.PlayCard
            ? runner.EvaluateHandCardPresentation(player, action.Subject, isMyActiveTurn: true).DisplayCost : null;
        bool attack = action.Kind == PlayerActionKind.Attack;
        bool movableWard = attack && action.Target.Zone == ZoneRef.Board
            && state.HasEffectiveKeyword(action.Target, state.Schema.Keyword("ward")) && CanEstimateWardDamage(action.Target);
        return new ActionView(action.Kind, PilotObservations.VisibleCard(state, action.Subject, player, cost),
            PilotObservations.VisibleCard(state, action.Target, player), action.Materials == null
                ? Array.Empty<CardView>()
                : action.Materials.Select(e => PilotObservations.VisibleCard(state, e, player)).ToArray(),
            attack && runner.Combat.CanAttackIgnoringWard(action.Subject, state.Players[1 - player].Leader), movableWard);

        bool CanEstimateWardDamage(RuntimeEntity target)
        {
            foreach (string keyword in new[] { "immune_damage", "immune_combat_damage", "damage_cap", "cannot_destroy" })
                if (state.HasEffectiveKeyword(target, state.Schema.Keyword(keyword))) return false;
            return !state.QueryDamageModifiers(target).Any();
        }
    }

    private static int[] Choices(MatchRunner runner, PendingChoice prompt, Pilot pilot)
    {
        var state = runner.State;
        var frame = runner.Vm.Frames.LastOrDefault();
        var sourceEntity = runner.PreAction?.Subject;
        if (sourceEntity == null && frame?.Scope.Source is { } sourceRef)
            sourceEntity = state.GetLive(sourceRef.EntityId, sourceRef.EntrySerial);
        var source = PilotObservations.VisibleCard(state, sourceEntity, prompt.PlayerId);
        var branches = (frame != null && frame.Ip >= 0 && frame.Ip < frame.Code.Count
            ? frame.Code[frame.Ip] as BranchModeNode : null)?.Options;
        var entities = prompt.Kind is ChoiceKind.SelectTarget or ChoiceKind.Mulligan
            ? new[] { ZoneRef.Board, ZoneRef.Hand, ZoneRef.Cemetery, ZoneRef.Banished, ZoneRef.Leader, ZoneRef.ExArea, ZoneRef.CrestArea }
                .SelectMany(z => state.EnumerateZone(z, -1)).ToDictionary(e => e.EntityId)
            : null;
        var choices = prompt.Candidates.Select(id =>
        {
            var view = prompt.Kind is ChoiceKind.DiscoverCard or ChoiceKind.PlayVariant
                ? PilotObservations.PublicDefinition(state.CardDefOf(id), prompt.PlayerId)
                : PilotObservations.VisibleCard(state, entities?.GetValueOrDefault(id), prompt.PlayerId);
            var score = branches != null && id >= 0 && id < branches.Count
                ? PilotObservations.Evaluate(branches[id]) : default;
            return (id, view, score.aid + score.harm);
        }).ToArray();
        return pilot.ChooseTargets(prompt.PlayerId, state.Players[prompt.PlayerId].Leader.Life,
            state.Players[1 - prompt.PlayerId].Leader.Life, prompt, source, choices);
    }
}

internal static class Seeds
{
    internal static int Combine(int root, int index)
    {
        unchecked
        {
            uint x = (uint)root + 0x9E3779B9u * (uint)(index + 1);
            x = (x ^ (x >> 16)) * 0x85EBCA6Bu;
            x = (x ^ (x >> 13)) * 0xC2B2AE35u;
            return (int)((x ^ (x >> 16)) & 0x7FFFFFFEu) + 1;
        }
    }
}
