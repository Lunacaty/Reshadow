using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.KernelV3.Battle;

/// <summary>
/// 标准化对局回放文件（.replay.json），游戏客户端与 DeckSearch 联赛共用。
/// 依靠 KernelV3 100% 确定性引擎，仅需保存开局参数与每步动作即可精确复现整局并随时接管。
/// </summary>
public sealed class BattleReplayFile
{
    public string Format { get; set; } = "reshadow-replay-v1";
    public string MatchId { get; set; } = "";
    public string CreatedAtUtc { get; set; } = "";
    public string Source { get; set; } = "local"; // "local" | "league"
    public string PoolId { get; set; } = "";
    public int Seed { get; set; }
    public int FirstPlayer { get; set; }
    public int Winner { get; set; } = -1; // 0, 1, -1未结束, -2平局
    public int TurnCount { get; set; }
    public string Player0Label { get; set; } = "";
    public string Player1Label { get; set; } = "";
    public ReplayDeckSnapshot Deck0 { get; set; }
    public ReplayDeckSnapshot Deck1 { get; set; }
    public List<BattleReplayStep> Steps { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Save(string path, BattleReplayFile file)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(file, JsonOpts));
    }

    public static BattleReplayFile Load(string path)
        => JsonSerializer.Deserialize<BattleReplayFile>(File.ReadAllText(path), JsonOpts)
           ?? throw new InvalidDataException("无效的回放文件：" + path);
}

public sealed class ReplayCardEntry
{
    public int CardId { get; set; }
    public int Count { get; set; }
}

public sealed class ReplayDeckSnapshot
{
    public string DeckId { get; set; } = "";
    public string Name { get; set; } = "";
    public string PoolId { get; set; } = "";
    public string LeaderClan { get; set; } = "";
    public string LeaderCharacterId { get; set; } = "";
    public List<string> ChosenExtraClans { get; set; } = new();
    public List<ReplayCardEntry> Cards { get; set; } = new();

    public static ReplayDeckSnapshot FromConstructed(ConstructedDeck d) => new()
    {
        DeckId = d?.DeckId ?? "",
        Name = d?.Name ?? "",
        PoolId = d?.PoolId ?? "",
        LeaderClan = d?.LeaderClan ?? "",
        LeaderCharacterId = d?.LeaderCharacterId ?? "",
        ChosenExtraClans = d?.ChosenExtraClans?.ToList() ?? new List<string>(),
        Cards = d?.Cards?.Select(x => new ReplayCardEntry { CardId = x.cardId, Count = x.count }).ToList()
                ?? new List<ReplayCardEntry>(),
    };

    public ConstructedDeck ToConstructed(string overridePoolId = null) => new()
    {
        DeckId = DeckId,
        Name = Name,
        PoolId = !string.IsNullOrWhiteSpace(overridePoolId) ? overridePoolId : PoolId,
        LeaderClan = LeaderClan,
        LeaderCharacterId = LeaderCharacterId ?? "",
        ChosenExtraClans = ChosenExtraClans?.ToList() ?? new List<string>(),
        Cards = Cards?.Select(x => (x.CardId, x.Count)).ToList() ?? new List<(int, int)>(),
    };
}

public sealed class BattleReplayStep
{
    /// <summary>"mulligan" | "choice" | "action"</summary>
    public string Kind { get; set; } = "";
    public int Player { get; set; }
    public int Turn { get; set; }
    public int[] Values { get; set; }
    public string ActionKind { get; set; }
    public int SubjectEntityId { get; set; } = -1;
    public int TargetEntityId { get; set; } = -1;
    public int[] MaterialEntityIds { get; set; }
    public int ActionIndexHint { get; set; } = -1;
    public string Summary { get; set; } = "";
}

/// <summary>对局录制器：在真实对局或联赛对局中实时记录每一步确定性决策。</summary>
public sealed class BattleReplayRecorder
{
    private readonly List<BattleReplayStep> _steps = new();
    public IReadOnlyList<BattleReplayStep> Steps => _steps;

    public void RecordMulligan(int player, int turn, IEnumerable<int> returnedEntityIds)
    {
        var ids = returnedEntityIds?.ToArray() ?? Array.Empty<int>();
        _steps.Add(new BattleReplayStep
        {
            Kind = "mulligan",
            Player = player,
            Turn = turn,
            Values = ids,
            Summary = ids.Length == 0 ? "保留全部起手" : $"换牌 {ids.Length} 张",
        });
    }

    public void RecordConfirmMulligan()
    {
        _steps.Add(new BattleReplayStep
        {
            Kind = "confirm-mulligan",
            Player = -1,
            Turn = 0,
            Summary = "换牌完毕，对战开始",
        });
    }

    public void RecordDirectorStack(int player, int turn, int cardId, string cardName)
    {
        _steps.Add(new BattleReplayStep
        {
            Kind = "director-stack",
            Player = player,
            Turn = turn,
            Values = new[] { cardId },
            Summary = $"导演置顶 {cardName}",
        });
    }

    public void RecordDirectorDraw(int player, int turn, int cardId, string cardName)
    {
        _steps.Add(new BattleReplayStep
        {
            Kind = "director-draw",
            Player = player,
            Turn = turn,
            Values = new[] { cardId },
            Summary = $"导演调入手牌 {cardName}",
        });
    }

    public void RecordDirectorReturn(int player, int turn, int entityId, string cardName)
    {
        _steps.Add(new BattleReplayStep
        {
            Kind = "director-return",
            Player = player,
            Turn = turn,
            Values = new[] { entityId },
            Summary = $"导演放回牌库 {cardName}",
        });
    }

    /// <summary>撤销最后一个逻辑步（含紧随的 choice / confirm-mulligan），用于导演模式无限悔棋。</summary>
    public bool RemoveLastLogicalStep()
    {
        if (_steps.Count == 0) return false;
        while (_steps.Count > 1 && _steps[^1].Kind is ("choice" or "confirm-mulligan"))
            _steps.RemoveAt(_steps.Count - 1);
        if (_steps.Count > 0)
            _steps.RemoveAt(_steps.Count - 1);
        return true;
    }

    public static bool ApplyDirectorStep(BattleState state, BattleReplayStep step)
    {
        if (state == null || step == null || step.Player is not (0 or 1)) return false;
        var p = state.Players[step.Player];
        if (step.Kind == "director-stack")
        {
            int cid = step.Values is { Length: > 0 } ? step.Values[0] : 0;
            int idx = p.Deck.FindIndex(e => e?.Def?.CardId == cid);
            if (idx < 0) return false;
            var card = p.Deck[idx];
            p.Deck.RemoveAt(idx);
            p.Deck.Insert(0, card);
            return true;
        }
        if (step.Kind == "director-draw")
        {
            int cid = step.Values is { Length: > 0 } ? step.Values[0] : 0;
            int idx = p.Deck.FindIndex(e => e?.Def?.CardId == cid);
            if (idx < 0) return false;
            var card = p.Deck[idx];
            state.MoveEntity(card, ZoneRef.Hand, step.Player);
            return true;
        }
        if (step.Kind == "director-return")
        {
            int eid = step.Values is { Length: > 0 } ? step.Values[0] : -1;
            var card = p.Hand.FirstOrDefault(e => e.EntityId == eid);
            if (card == null) return false;
            p.Hand.Remove(card);
            card.Zone = ZoneRef.Deck;
            card.EntrySerial++;
            p.Deck.Add(card);
            return true;
        }
        return false;
    }

    public void RecordChoice(int player, int turn, int[] values, string summary = null)
    {
        var vals = values?.ToArray() ?? Array.Empty<int>();
        _steps.Add(new BattleReplayStep
        {
            Kind = "choice",
            Player = player,
            Turn = turn,
            Values = vals,
            Summary = summary ?? $"选择目标 ({string.Join(",", vals)})",
        });
    }

    public void RecordAction(int player, int turn, PlayerAction action, int actionIndexHint = -1)
    {
        if (action == null) return;
        string subj = action.Subject?.Def?.Name ?? "";
        string tgt = action.Target?.Def?.Name ?? "";
        string summary = action.Kind switch
        {
            PlayerActionKind.PlayCard => $"打出 {subj}",
            PlayerActionKind.Attack => $"攻击 {subj} → {(string.IsNullOrEmpty(tgt) ? "目标" : tgt)}",
            PlayerActionKind.Evolve => $"进化 {subj}",
            PlayerActionKind.SuperEvolve => $"超进化 {subj}",
            PlayerActionKind.EngageAmulet => $"启动 {subj}",
            PlayerActionKind.FuseCards => $"融合 {subj}（{action.Materials?.Count ?? 0} 张素材）",
            PlayerActionKind.UseExtraPp => "使用额外能量点",
            PlayerActionKind.EndTurn => "结束回合",
            _ => action.ToString(),
        };

        _steps.Add(new BattleReplayStep
        {
            Kind = "action",
            Player = player,
            Turn = turn,
            ActionKind = action.Kind.ToString(),
            SubjectEntityId = action.Subject?.EntityId ?? -1,
            TargetEntityId = action.Target?.EntityId ?? -1,
            MaterialEntityIds = action.Materials is { Count: > 0 }
                ? action.Materials.Select(m => m.EntityId).ToArray()
                : null,
            ActionIndexHint = actionIndexHint,
            Summary = summary,
        });
    }

    public BattleReplayFile Build(
        string matchId, string source, string poolId, int seed, int firstPlayer,
        ConstructedDeck deck0, ConstructedDeck deck1,
        string label0, string label1, int winner, int turnCount)
    {
        return new BattleReplayFile
        {
            Format = "reshadow-replay-v1",
            MatchId = string.IsNullOrWhiteSpace(matchId) ? Guid.NewGuid().ToString("N")[..10] : matchId,
            CreatedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"),
            Source = source ?? "local",
            PoolId = poolId ?? deck0?.PoolId ?? "",
            Seed = seed,
            FirstPlayer = firstPlayer,
            Winner = winner,
            TurnCount = turnCount,
            Player0Label = string.IsNullOrWhiteSpace(label0) ? (deck0?.Name ?? "玩家0") : label0,
            Player1Label = string.IsNullOrWhiteSpace(label1) ? (deck1?.Name ?? "玩家1") : label1,
            Deck0 = ReplayDeckSnapshot.FromConstructed(deck0),
            Deck1 = ReplayDeckSnapshot.FromConstructed(deck1),
            Steps = _steps.ToList(),
        };
    }
}

/// <summary>
/// 确定性对局回放器：支持单步前进、单步后退、任意步数跳转、随时分离局面供玩家接管。
/// 按「逻辑步」（一次换牌或一次动作连同其紧随的挂起选择）切分，保证每停顿点均处于非挂起态。
/// </summary>
public sealed class BattleReplayPlayer
{
    private readonly CardPoolRuntime _pool;
    public BattleReplayFile Replay { get; }
    public BattleState State { get; private set; }
    public MatchRunner Runner { get; private set; }
    public ConstructedDeck Deck0 { get; }
    public ConstructedDeck Deck1 { get; }

    /// <summary>逻辑步的起始事件下标表（最后一个元素为 Replay.Steps.Count）。</summary>
    private readonly List<int> _logicalOffsets = new();

    public int TotalLogicalSteps => Math.Max(0, _logicalOffsets.Count - 1);
    public int CurrentLogicalStep { get; private set; }
    public bool IsAtEnd => CurrentLogicalStep >= TotalLogicalSteps;
    public bool IsAtStart => CurrentLogicalStep <= 0;
    public string LastSummary { get; private set; } = "开局准备";

    public BattleReplayPlayer(CardPoolRuntime pool, BattleReplayFile replay)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        Replay = replay ?? throw new ArgumentNullException(nameof(replay));
        Deck0 = replay.Deck0.ToConstructed(_pool.PoolId);
        Deck1 = replay.Deck1.ToConstructed(_pool.PoolId);

        // 将连续的 choice / confirm-mulligan 归并到前一个 action/mulligan，形成原子逻辑步
        _logicalOffsets.Add(0);
        for (int i = 0; i < replay.Steps.Count; i++)
        {
            if (i > 0 && replay.Steps[i].Kind is not ("choice" or "confirm-mulligan"))
                _logicalOffsets.Add(i);
        }
        _logicalOffsets.Add(replay.Steps.Count);

        ResetToStart();
    }

    public void ResetToStart()
    {
        State = _pool.CreateBattleState(Replay.Seed);
        Runner = new MatchRunner(State, State.Schema) { AutoChoicePolicy = null };
        Runner.StartWithConstructedDecks(_pool, Replay.FirstPlayer, Deck0, Deck1);
        CurrentLogicalStep = 0;
        LastSummary = $"开局 · {(Replay.FirstPlayer == 0 ? Replay.Player0Label : Replay.Player1Label)} 先手";
    }

    /// <summary>前进 1 个逻辑步，返回本次执行的中文摘要；已到结尾返回 null。</summary>
    public string StepForward()
    {
        if (IsAtEnd) return null;
        int start = _logicalOffsets[CurrentLogicalStep];
        int end = _logicalOffsets[CurrentLogicalStep + 1];
        string summary = "";
        for (int i = start; i < end; i++)
        {
            var step = Replay.Steps[i];
            ApplyEvent(step);
            if (step.Kind != "choice" || string.IsNullOrEmpty(summary))
                summary = $"T{step.Turn} {(step.Player == 0 ? Replay.Player0Label : Replay.Player1Label)}：{step.Summary}";
        }
        CurrentLogicalStep++;
        LastSummary = summary;
        return summary;
    }

    /// <summary>后退 1 个逻辑步（通过确定性快速重放到 targetStep 实现零误差回退）。</summary>
    public bool StepBackward()
    {
        if (IsAtStart) return false;
        JumpTo(CurrentLogicalStep - 1);
        return true;
    }

    /// <summary>跳转到任意逻辑步 [0, TotalLogicalSteps]。</summary>
    public void JumpTo(int targetLogicalStep)
    {
        targetLogicalStep = Math.Clamp(targetLogicalStep, 0, TotalLogicalSteps);
        if (targetLogicalStep == CurrentLogicalStep) return;
        if (targetLogicalStep < CurrentLogicalStep)
            ResetToStart();
        while (CurrentLogicalStep < targetLogicalStep)
            StepForward();
    }

    private void ApplyEvent(BattleReplayStep step)
    {
        if (step.Kind is ("director-stack" or "director-draw" or "director-return"))
        {
            BattleReplayRecorder.ApplyDirectorStep(State, step);
            return;
        }

        if (step.Kind == "mulligan")
        {
            var hand = State.Players[step.Player].Hand;
            var idSet = new HashSet<int>(step.Values ?? Array.Empty<int>());
            var toReturn = hand.Where(e => idSet.Contains(e.EntityId)).ToList();
            if (toReturn.Count > 0)
                Runner.Mulligan(step.Player, toReturn);
            return;
        }

        if (step.Kind == "confirm-mulligan")
        {
            if (Runner.Phase == MatchPhase.Mulligan)
                Runner.ConfirmMulligan();
            return;
        }

        if (step.Kind == "choice")
        {
            if (Runner.PendingChoice != null)
            {
                Runner.SubmitChoice(Runner.PendingChoice.ChoiceId, step.Values ?? Array.Empty<int>());
            }
            return;
        }

        if (step.Kind == "action")
        {
            if (Runner.Phase == MatchPhase.Mulligan)
                Runner.ConfirmMulligan();
            if (Runner.Phase != MatchPhase.Playing) return;
            var legal = Runner.GetLegalActions(includeExtraPpCancellation: true);
            if (legal.Count == 0) return;

            var chosen = MatchAction(legal, step);
            Runner.Execute(chosen);
        }
    }

    private static PlayerAction MatchAction(IReadOnlyList<PlayerAction> legal, BattleReplayStep step)
    {
        // 1. 精确匹配 (Kind, SubjectEntityId, TargetEntityId, Materials)
        foreach (var act in legal)
        {
            if (!string.Equals(act.Kind.ToString(), step.ActionKind, StringComparison.OrdinalIgnoreCase))
                continue;
            int subj = act.Subject?.EntityId ?? -1;
            int tgt = act.Target?.EntityId ?? -1;
            if (subj != step.SubjectEntityId || tgt != step.TargetEntityId)
                continue;
            if (step.MaterialEntityIds != null)
            {
                if (act.Materials == null || act.Materials.Count != step.MaterialEntityIds.Length)
                    continue;
                bool same = true;
                for (int k = 0; k < step.MaterialEntityIds.Length; k++)
                {
                    if (act.Materials[k].EntityId != step.MaterialEntityIds[k]) { same = false; break; }
                }
                if (!same) continue;
            }
            return act;
        }

        // 2. 退化到 ActionIndexHint
        if (step.ActionIndexHint >= 0 && step.ActionIndexHint < legal.Count)
            return legal[step.ActionIndexHint];

        // 3. 兜底返回 EndTurn 或第一个合法动作
        return legal.FirstOrDefault(a => a.Kind == PlayerActionKind.EndTurn) ?? legal[0];
    }
}
