using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ShadowverseFan.DeckSearch;
using ShadowverseFan.DeckSearch.V8;
using ShadowverseFan.DeckSearch.V9;
using ShadowverseFan.DeckSearch.V10;
using ShadowverseFan.DeckSearch.V11;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.Ui.Bridge;

/// <summary>
/// Reshadow V10 (u800) 纯神经 / +必杀求解器 客户端推理代理。
/// 复用与训练 100% 一致的 V9RuleGraphCompiler + V9ObservationEncoder + V10FullObservation + V10ActionAdapter，
/// 支持标准 14 卡组及任意玩家自组 / DIY 卡池零样本实时编译推理。
/// </summary>
internal sealed class V10BattleAgent : ITacticalAgent
{
    private sealed class PythonV10Worker
    {
        public Process Proc;
        public BinaryWriter Writer;
        public BinaryReader Reader;
        public readonly object Lock = new();
        public string Key;
        public V9RuleGraph Graph;
        public V9RuleGraphIndex Index;
        public string[] PublicClans;

        public bool IsAlive => Proc != null && !Proc.HasExited;

        public (int BestOpt, float Value) Infer(byte[] framePayload)
        {
            lock (Lock)
            {
                if (!IsAlive) throw new InvalidOperationException("V10 Python 推理进程已退出");
                Writer.Write(1); // cmd = infer
                Writer.Write(1); // lane count = 1
                Writer.Write(framePayload);
                Writer.Flush();
                int best = Reader.ReadInt32();
                float val = Reader.ReadSingle();
                return (best, val);
            }
        }

        public V11EvalResult[] InferBatch(IReadOnlyList<byte[]> payloads)
        {
            var results = new V11EvalResult[payloads.Count];
            if (payloads.Count == 0) return results;
            lock (Lock)
            {
                if (!IsAlive) throw new InvalidOperationException("V10 Python 推理进程已退出");
                Writer.Write(2); // cmd = batched infer
                Writer.Write(payloads.Count);
                for (int i = 0; i < payloads.Count; i++)
                {
                    Writer.Write(1); // lane count = 1 per frame
                    Writer.Write(payloads[i]);
                }
                Writer.Flush();
                for (int i = 0; i < payloads.Count; i++)
                {
                    float val = Reader.ReadSingle();
                    int n = Reader.ReadInt32();
                    var probs = new float[n];
                    var logits = new float[n];
                    for (int j = 0; j < n; j++)
                    {
                        probs[j] = Reader.ReadSingle();
                        logits[j] = Reader.ReadSingle();
                    }
                    results[i] = new V11EvalResult(val, probs, logits);
                }
            }
            return results;
        }
    }

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, PythonV10Worker> WorkerCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly CardPoolRuntime _pool;
    private readonly ConstructedDeck _deck0;
    private readonly ConstructedDeck _deck1;
    private readonly bool _enableLethalAssist;
    private readonly PythonV10Worker _worker;
    private readonly V10OwnHandClock _clock = new();
    private readonly int[] _ageScratch = new int[16];
    private readonly float[] _prior = new float[15];
    private readonly MemoryStream _wireBuf = new(8192);
    private readonly BinaryWriter _wireWriter;
    private V9MatchWorld _world;
    private V10SymbolicTeacher _lethalTeacher;
    private V11AstAnalyzer _astAnalyzer;
    private V11TurnSearch _turnSearch;
    private readonly Queue<ActionKey> _planQueue = new();
    private int _planActor = -1;
    private int _planTurn = -1;
    private bool _searchLogged;
    private V10FullObservation _sentPacket;
    private int _episodeId;
    private int _turnActions;
    private int _turnSeat = -1;
    private int _turnNum = -1;
    private int _lastDeckSeat = -1;
    private int _inferCount;
    private readonly string _checkpointPath;
    private static int _globalEpisodeCounter = 1;

    public V10BattleAgent(
        CardPoolRuntime pool,
        ConstructedDeck foeDeck,
        string checkpointPath,
        bool enableLethalAssist,
        ConstructedDeck myDeck = null,
        MatchRunner runner = null)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _deck0 = myDeck ?? foeDeck;
        _deck1 = foeDeck ?? myDeck;
        _checkpointPath = checkpointPath;
        _enableLethalAssist = enableLethalAssist;
        _wireWriter = new BinaryWriter(_wireBuf, Encoding.UTF8, leaveOpen: true);
        _episodeId = System.Threading.Interlocked.Increment(ref _globalEpisodeCounter);
        _worker = GetOrStartWorker(pool, _deck0, _deck1, checkpointPath);
        _astAnalyzer = new V11AstAnalyzer(_worker.Graph);
        _turnSearch = new V11TurnSearch(_astAnalyzer, new V11SearchConfig
        {
            MaxDepth = 4,
            BeamWidth = 4,
            BranchTopK = 4,
            ChanceDeterminizations = 2,
            PostChanceGreedySteps = 3,
            ScoreMode = V11LeafScoreMode.PreEndTurnSelf,
            WastedSummonPenalty = 0.04f,
            PriorTieBreak = 0.002f,
            MaxTimeMs = 1500,
        });
        if (runner != null)
            EnsureAttached(runner, 1);
    }

    public static string ResolveDefaultCheckpointPath()
    {
        string explicitPath = Environment.GetEnvironmentVariable("RESHADOW_V10_CKPT");
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        string root = ContentPaths.Root;
        string[] candidates =
        {
            Path.Combine(root, "data", "ai", "v10_all14_u800_final.pt"),
            Path.Combine(root, "data", "ai", "v10_latest.pt"),
        };
        foreach (string c in candidates)
            if (File.Exists(c)) return Path.GetFullPath(c);
        return null;
    }

    public static string ResolvePythonExe()
    {
        string envPy = Environment.GetEnvironmentVariable("RESHADOW_V10_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy) && File.Exists(envPy)) return envPy;
        string[] candidates =
        {
            @"E:\Tools\Py\python.exe",
            "python",
            "python3",
        };
        foreach (string c in candidates)
        {
            if (Path.IsPathRooted(c))
            {
                if (File.Exists(c)) return c;
            }
            else return c;
        }
        return "python";
    }

    public static string ResolvePlayServerScript()
    {
        string dir = ContentPaths.Root;
        for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(dir); depth++)
        {
            string p1 = Path.Combine(dir, "tools", "reshadow_v10", "play_server.py");
            if (File.Exists(p1)) return Path.GetFullPath(p1);
            string p2 = Path.Combine(dir, "data", "ai", "v10_runtime", "play_server.py");
            if (File.Exists(p2)) return Path.GetFullPath(p2);
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    public static bool IsAvailable(out string detail)
    {
        string ckpt = ResolveDefaultCheckpointPath();
        if (string.IsNullOrEmpty(ckpt))
        {
            detail = "未找到 v10_all14_u800_final.pt 权重文件";
            return false;
        }
        string script = ResolvePlayServerScript();
        if (string.IsNullOrEmpty(script))
        {
            detail = "未找到 tools/reshadow_v10/play_server.py 推理服务";
            return false;
        }
        detail = Path.GetFileName(ckpt);
        return true;
    }

    private static PythonV10Worker GetOrStartWorker(
        CardPoolRuntime pool,
        ConstructedDeck deck0,
        ConstructedDeck deck1,
        string checkpointPath)
    {
        V9ObservationEncoder.PrewarmSchema(pool.Schema);

        // Collect all cards in standard 14 ladder roster (if available) + both active match decks
        var cardIds = new HashSet<int>();
        string[] publicClans = new string[14];
        try
        {
            string[] ladderCandidates =
            {
                Path.Combine(ContentPaths.Root, "decks", "ladder-sv2-01"),
                Path.Combine(ContentPaths.Root, "build", "decks", "ladder-sv2-01"),
            };
            string ladderDir = ladderCandidates.FirstOrDefault(Directory.Exists);
            if (!string.IsNullOrEmpty(ladderDir))
            {
                string gameRoot = Directory.Exists(Path.Combine(ContentPaths.Root, "data", "packs"))
                    ? ContentPaths.Root
                    : (Directory.GetParent(ContentPaths.Root)?.FullName ?? ContentPaths.Root);
                var roster = V9WaveServer.Load14DeckRoster(pool, gameRoot, ladderDir);
                for (int i = 0; i < Math.Min(14, roster.Count); i++)
                {
                    publicClans[i] = roster[i].Deck.LeaderClan;
                    foreach (var (cid, _) in roster[i].Deck.Cards) cardIds.Add(cid);
                }
            }
        }
        catch { }
        if (deck0 != null) foreach (var (cid, _) in deck0.Cards) cardIds.Add(cid);
        if (deck1 != null) foreach (var (cid, _) in deck1.Cards) cardIds.Add(cid);
        if (cardIds.Count == 0)
            foreach (int cid in pool.AllCards.Keys) cardIds.Add(cid);

        int[] sortedIds = cardIds.OrderBy(x => x).ToArray();
        string cardSig = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(sortedIds.AsSpan())))[..16];
        string key = $"{Path.GetFullPath(checkpointPath)}|{cardSig}";

        lock (CacheLock)
        {
            if (WorkerCache.TryGetValue(key, out var existing) && existing.IsAlive)
                return existing;

            var sw = Stopwatch.StartNew();
            var graph = V9RuleGraphCompiler.Compile(pool, sortedIds, permuteSeed: 0);
            var index = V9RuleGraphExporter.BuildIndexOnly(graph);
            string digestShort = string.IsNullOrEmpty(graph.RulesDigest)
                ? cardSig
                : graph.RulesDigest[..Math.Min(12, graph.RulesDigest.Length)];
            string runTag = $"{Environment.ProcessId}_{Guid.NewGuid().ToString("N")[..6]}";
            // 严禁写 C:\Users\...\AppData\Local\Temp（部分系统受控文件夹访问/沙箱会拦截 Reshadow.exe 写 AppData），
            // 直接写到与 ai_diag.log / replays 同级的 ContentPaths.Root/data/ai/v10_cache/ 下！
            string cacheRoot = Path.Combine(ContentPaths.Root, "data", "ai", "v10_cache");
            string tmpDir = Path.Combine(cacheRoot, $"{cardSig}_{digestShort}_{runTag}");
            Directory.CreateDirectory(tmpDir);
            string graphPath = Path.Combine(tmpDir, "graph.json");
            string treePath = Path.Combine(tmpDir, "tree.json");
            V9TypedRuleShadow.Export(graph, treePath, strict: true);
            V9RuleGraphExporter.BuildIndexAndExportJson(graph, graphPath);

            string pyExe = ResolvePythonExe();
            string scriptPath = ResolvePlayServerScript()
                ?? throw new FileNotFoundException("Missing play_server.py for V10 agent");

            var psi = new ProcessStartInfo
            {
                FileName = pyExe,
                Arguments = $"-u \"{scriptPath}\" --checkpoint \"{checkpointPath}\" --graph \"{graphPath}\" --tree \"{treePath}\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 V10 Python 推理进程");
            var errTail = new List<string>();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    lock (errTail)
                    {
                        if (errTail.Count > 20) errTail.RemoveAt(0);
                        errTail.Add(e.Data);
                    }
                    BattleSessionController.LogAiDiag("[V10Py] " + e.Data);
                }
            };
            proc.BeginErrorReadLine();

            var br = new BinaryReader(proc.StandardOutput.BaseStream, Encoding.UTF8, leaveOpen: true);
            byte[] magic = br.ReadBytes(8);
            if (magic.Length != 8 || Encoding.ASCII.GetString(magic) != "RV10PLY1")
            {
                try { proc.Kill(); } catch { }
                string detail;
                lock (errTail) detail = string.Join(" | ", errTail.TakeLast(5));
                throw new InvalidOperationException("V10 Python 推理服务握手失败: " + detail);
            }
            BattleSessionController.LogAiDiag($"V10 推理进程就绪 ({sw.ElapsedMilliseconds}ms, cards={sortedIds.Length}, rules={index.RuleCount}, ckpt={Path.GetFileName(checkpointPath)})");

            var worker = new PythonV10Worker
            {
                Proc = proc,
                Writer = new BinaryWriter(proc.StandardInput.BaseStream, Encoding.UTF8, leaveOpen: true),
                Reader = br,
                Key = key,
                Graph = graph,
                Index = index,
                PublicClans = publicClans,
            };
            WorkerCache[key] = worker;
            return worker;
        }
    }

    /// <summary>
    /// 在主线程同步真实活状态的 EventLog、公开记牌器与手牌持有回合钟（CloneDeterminized 不拷贝 EventLog）。
    /// </summary>
    internal void SyncLiveState(MatchRunner liveRunner, int aiSeat)
    {
        if (liveRunner == null) return;
        EnsureAttached(liveRunner, aiSeat);
        _world.SyncLive(aiSeat);
        _clock.Observe(liveRunner.State);
    }

    private void EnsureAttached(MatchRunner runner, int aiSeat)
    {
        if (_world == null)
        {
            _world = V9MatchWorld.AttachLive(_pool, runner, _worker.Graph, _worker.Index, _deck0, _deck1);
            _clock.Reset(runner.State);
            _sentPacket = null;
            _turnActions = 0;
            _turnSeat = -1;
            _turnNum = -1;
            _lastDeckSeat = aiSeat;
            if (_enableLethalAssist)
            {
                var kb = new V10SymbolicTeacher.AstKnowledge(_worker.Graph, new V9AxisCatalog(_worker.Graph));
                _lethalTeacher = new V10SymbolicTeacher(kb, aiSeat, seed: 20261221, beam: null, solverBudget: 420);
            }
            return;
        }
        // 保留整局 _trackers / _handTrackers / _liveEventCursor / _clock，仅重新绑定 Runner（适配主线程与克隆快照切换）
        if (!ReferenceEquals(_world.Runner, runner))
        {
            _world.RebindLiveRunner(runner);
            _sentPacket = null;
        }
        if (_enableLethalAssist && _lethalTeacher == null)
        {
            var kb = new V10SymbolicTeacher.AstKnowledge(_worker.Graph, new V9AxisCatalog(_worker.Graph));
            _lethalTeacher = new V10SymbolicTeacher(kb, aiSeat, seed: 20261221, beam: null, solverBudget: 420);
        }
    }

    private byte[] SerializeFramePayload(
        V9MatchWorld world,
        V10ActionAdapter menu,
        V10FullObservation packet,
        int actor,
        int turnActions,
        bool fresh)
    {
        var st = world.State;
        var oppClan = st.Players[1 - actor].Leader?.Def?.Clan;
        V10Live.WritePublicPriorPublic(
            oppClan is { IsValid: true } c ? c.Name : null,
            world.CurrentObs.GlobalVec[30] > 0,
            _worker.PublicClans,
            _prior);

        _wireBuf.SetLength(0);
        Span<int> hdr = stackalloc int[8];
        hdr[0] = actor;
        hdr[1] = 0; // deck index placeholder (unused by V10Model)
        hdr[2] = -2; // Ongoing
        hdr[3] = _episodeId;
        hdr[4] = menu.Options.Count;
        hdr[5] = world.CurrentPrompt?.MinSelect ?? 0;
        hdr[6] = world.CurrentPrompt?.MaxSelect ?? 0;
        hdr[7] = turnActions;
        _wireWriter.Write(MemoryMarshal.AsBytes(hdr));
        _wireWriter.Write(MemoryMarshal.AsBytes(_prior.AsSpan()));
        _wireWriter.Write(fresh);
        if (fresh)
            packet.WriteTo(_wireWriter);
        for (int i = 0; i < menu.Options.Count; i++)
        {
            V10Live.WriteOptionPublic(_wireWriter, menu.Options[i]);
            var compatible = menu.NativeIndicesAt(i);
            _wireWriter.Write(compatible.Length);
            _wireWriter.Write(MemoryMarshal.AsBytes(compatible));
        }
        _wireWriter.Write(menu.Prefix.Count);
        foreach (var o in menu.Prefix)
            V10Live.WriteOptionPublic(_wireWriter, o);
        _wireWriter.Flush();
        return _wireBuf.ToArray();
    }

    private V11EvalResult[] EvaluateSearchBatch(IReadOnlyList<V11EvalRequest> reqs)
    {
        var payloads = new List<byte[]>(reqs.Count);
        for (int i = 0; i < reqs.Count; i++)
        {
            var r = reqs[i];
            payloads.Add(SerializeFramePayload(r.World, r.Menu, r.Packet, r.Actor, r.TurnActions, fresh: true));
        }
        _sentPacket = null; // Batched eval overwrote play_server's cached frame
        return _worker.InferBatch(payloads);
    }

    private int QueryModelStep(V10ActionAdapter menu, V10FullObservation packet, int actor)
    {
        if (menu.Options.Count <= 1) return 0;

        var st = _world.State;
        int curTurn = st.PlayerTurnNumber(actor);
        if (actor != _turnSeat || curTurn != _turnNum)
        {
            _turnSeat = actor;
            _turnNum = curTurn;
            _turnActions = 0;
        }
        bool fresh = !ReferenceEquals(packet, _sentPacket);
        var payload = SerializeFramePayload(_world, menu, packet, actor, _turnActions, fresh);
        if (fresh) _sentPacket = packet;

        var (bestOpt, val) = _worker.Infer(payload);
        if (bestOpt < 0 || bestOpt >= menu.Options.Count) bestOpt = 0;
        _inferCount++;
        if (_inferCount == 1)
            BattleSessionController.LogAiDiag($"V10 神经网络首步推理成功 (ep={_episodeId}, actor={actor}, T={curTurn}, opts={menu.Options.Count}, pick={bestOpt}, v={val:F3})");
        _turnActions++;
        return bestOpt;
    }

    private V10FullObservation CaptureCurrentPacket(int actor)
    {
        var st = _world.State;
        _clock.Observe(st);
        int handCount = st.Players[actor].Hand.Count;
        var ageSpan = handCount <= _ageScratch.Length ? _ageScratch.AsSpan(0, handCount) : new int[handCount].AsSpan();
        _clock.CaptureAges(st, actor, ageSpan);
        return V10FullObservation.Capture(_world.CurrentObs, ageSpan);
    }

    public int[] Mulligan(BattleState state, int player)
    {
        var tmpRunner = _world?.Runner ?? new MatchRunner(state, state.Schema);
        EnsureAttached(tmpRunner, player);
        _world.SyncLive(player, mulliganSeat: player);
        if (!_world.PrepareDecision(emitLegacyOpponentRows: false, incrementalAr: true))
            return Array.Empty<int>();
        var menu = new V10ActionAdapter(_world, enableCancel: false);
        var pkt = CaptureCurrentPacket(player);
        for (int guard = 0; guard < 16; guard++)
        {
            int opt = QueryModelStep(menu, pkt, player);
            var leaf = menu.Pick(opt);
            if (leaf.HasValue)
            {
                var chosenEntityIds = menu.CommittedChoice
                    ?? (_world.CurrentPromptMenu != null && leaf.Value < _world.CurrentPromptMenu.Choices.Count
                        ? _world.CurrentPromptMenu.Choices[leaf.Value]
                        : Array.Empty<int>());
                var hand = state.Players[player].Hand;
                var handIndices = new List<int>();
                foreach (int eid in chosenEntityIds)
                {
                    int idx = hand.FindIndex(c => c.EntityId == eid);
                    if (idx >= 0) handIndices.Add(idx);
                }
                return handIndices.ToArray();
            }
        }
        return Array.Empty<int>();
    }

    public int ChooseActionIndex(MatchRunner runner, IReadOnlyList<PlayerAction> legalActions, int stepSeed, PublicHandTracker handTracker = null)
    {
        if (legalActions == null || legalActions.Count <= 1) return 0;
        int actor = runner.ActivePlayer;
        EnsureAttached(runner, actor);
        _world.SyncLive(actor);

        // Optional deterministic exact lethal solver handoff (zero non-lethal interference!)
        if (_enableLethalAssist && _lethalTeacher != null)
        {
            if (_world.PrepareDecision(emitLegacyOpponentRows: false, incrementalAr: false))
            {
                int lPick = _lethalTeacher.TryExactLethalOnly(_world, out _);
                if (lPick >= 0 && lPick < _world.CurrentLegal.Count)
                {
                    int matched = MatchActionIndex(legalActions, _world.CurrentLegal[lPick]);
                    if (matched >= 0)
                    {
                        _planQueue.Clear();
                        return matched;
                    }
                }
            }
        }

        // V11 Within-Turn Deterministic Beam Search (eliminates full-board wasted summons & premature SEP blunders!)
        int curTurn = _world.State.PlayerTurnNumber(actor);
        if (actor != _turnSeat || curTurn != _turnNum)
        {
            _turnSeat = actor;
            _turnNum = curTurn;
            _turnActions = 0;
            _planQueue.Clear();
        }
        bool useSearch = !string.Equals(Environment.GetEnvironmentVariable("RESHADOW_V10_NO_SEARCH"), "1", StringComparison.Ordinal);
        if (useSearch && _turnSearch != null && runner.Phase == MatchPhase.Playing && runner.PendingChoice == null)
        {
            // 1. Reuse cached deterministic suffix of this turn's plan if still legal
            if (_planActor == actor && _planTurn == curTurn && _planQueue.Count > 0)
            {
                var nextKey = _planQueue.Dequeue();
                for (int i = 0; i < legalActions.Count; i++)
                {
                    if (ActionKey.From(legalActions[i]).Equals(nextKey))
                    {
                        var (_, _, isChanceCached) = _astAnalyzer.InspectAction(_world.State, actor, legalActions[i]);
                        if (isChanceCached) _planQueue.Clear();
                        _turnActions++;
                        return i;
                    }
                }
                _planQueue.Clear();
            }

            // 2. Run fresh within-turn search (batched neural evaluation, strictly fog-of-war determinized!)
            try
            {
                var outcome = _turnSearch.Search(_world, _clock, actor, _turnActions, stepSeed, EvaluateSearchBatch);
                if (!_searchLogged)
                {
                    _searchLogged = true;
                    BattleSessionController.LogAiDiag(
                        $"[V11Search] 回合内树搜索就绪 (ep={_episodeId}, T={curTurn}, line=[{outcome.BestLineSummary}], v={outcome.BestScore:+0.000}, evals={outcome.NodesEvaluated}, batches={outcome.BatchCalls}, {outcome.ElapsedMs}ms)");
                }
                for (int i = 0; i < legalActions.Count; i++)
                {
                    if (ActionKey.From(legalActions[i]).Equals(outcome.BestFirstAction))
                    {
                        _planActor = actor;
                        _planTurn = curTurn;
                        _planQueue.Clear();
                        var (_, _, firstChance) = _astAnalyzer.InspectAction(_world.State, actor, legalActions[i]);
                        // Cache only deterministic continuations; always re-search after any draw/random chance action!
                        if (!firstChance && outcome.PlannedTurnSequence != null && outcome.PlannedTurnSequence.Count > 1)
                        {
                            for (int k = 1; k < outcome.PlannedTurnSequence.Count; k++)
                                _planQueue.Enqueue(outcome.PlannedTurnSequence[k]);
                        }
                        _turnActions++;
                        return i;
                    }
                }
            }
            catch (Exception ex)
            {
                _planQueue.Clear();
                BattleSessionController.LogAiDiag("[V11Search] 搜索异常，回退单步策略：" + ex.Message);
            }
        }

        if (!_world.PrepareDecision(emitLegacyOpponentRows: false, incrementalAr: true))
            return 0;
        var menu = new V10ActionAdapter(_world, enableCancel: false);
        var pkt = CaptureCurrentPacket(actor);
        for (int guard = 0; guard < 24; guard++)
        {
            int opt = QueryModelStep(menu, pkt, actor);
            var leaf = menu.Pick(opt);
            if (leaf.HasValue)
            {
                PlayerAction chosen = menu.CommittedFuse
                    ?? (leaf.Value >= 0 && leaf.Value < _world.CurrentLegal.Count ? _world.CurrentLegal[leaf.Value] : null);
                if (chosen != null)
                {
                    int matched = MatchActionIndex(legalActions, chosen);
                    if (matched >= 0) return matched;
                    BattleSessionController.LogAiDiag($"[V10AI] 动作映射未命中: desired={chosen.Kind} subj={chosen.Subject?.Def?.NameChs} legalCount={legalActions.Count}");
                }
                break;
            }
        }
        return -1;
    }

    public int[] AnswerPendingChoice(MatchRunner runner, PendingChoice prompt, PublicHandTracker handTracker = null)
    {
        if (prompt == null) return Array.Empty<int>();
        int actor = prompt.PlayerId;
        EnsureAttached(runner, actor);
        _world.SyncLive(actor);

        if (_enableLethalAssist && _lethalTeacher != null)
        {
            if (_world.PrepareDecision(emitLegacyOpponentRows: false, incrementalAr: false))
            {
                int lPick = _lethalTeacher.TryExactLethalOnly(_world, out _);
                if (lPick >= 0 && _world.CurrentPromptMenu != null && lPick < _world.CurrentPromptMenu.Choices.Count)
                    return _world.CurrentPromptMenu.Choices[lPick];
            }
        }

        if (!_world.PrepareDecision(emitLegacyOpponentRows: false, incrementalAr: true))
            return prompt.Candidates.Take(prompt.MinSelect).ToArray();
        var menu = new V10ActionAdapter(_world, enableCancel: false);
        var pkt = CaptureCurrentPacket(actor);
        for (int guard = 0; guard < 24; guard++)
        {
            int opt = QueryModelStep(menu, pkt, actor);
            var leaf = menu.Pick(opt);
            if (leaf.HasValue)
            {
                var ans = menu.CommittedChoice
                    ?? (_world.CurrentPromptMenu != null && leaf.Value < _world.CurrentPromptMenu.Choices.Count
                        ? _world.CurrentPromptMenu.Choices[leaf.Value]
                        : null);
                if (ans != null && ans.Length >= prompt.MinSelect && ans.Length <= prompt.MaxSelect)
                    return ans;
                break;
            }
        }
        return prompt.Candidates.Take(prompt.MinSelect).ToArray();
    }

    private static int MatchActionIndex(IReadOnlyList<PlayerAction> legal, PlayerAction desired)
    {
        var desiredKey = ActionKey.From(desired);
        for (int i = 0; i < legal.Count; i++)
        {
            if (ActionKey.From(legal[i]).Equals(desiredKey))
                return i;
        }
        // Fallback: match kind + subject + target + fuse materials
        for (int i = 0; i < legal.Count; i++)
        {
            var a = legal[i];
            if (a.Kind != desired.Kind) continue;
            if ((a.Subject?.EntityId ?? -1) != (desired.Subject?.EntityId ?? -1)) continue;
            if ((a.Target?.EntityId ?? -1) != (desired.Target?.EntityId ?? -1)) continue;
            if ((a.Materials?.Count ?? 0) != (desired.Materials?.Count ?? 0)) continue;
            if (a.Materials != null && desired.Materials != null)
            {
                bool sameFuse = true;
                for (int k = 0; k < a.Materials.Count; k++)
                    if (a.Materials[k].EntityId != desired.Materials[k].EntityId) { sameFuse = false; break; }
                if (!sameFuse) continue;
            }
            return i;
        }
        return -1;
    }
}
