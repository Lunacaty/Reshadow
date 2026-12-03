using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>
/// AlphaDefect（222 §3.2）中后期焦灼局断点重采样池：
/// 在自博弈推进到 T5~T9、非等待抉择（!runner.IsWaitingForInput）且胜率处于 [0.20, 0.80] 时，
/// 抓取合法对局快照并按可学习度权重 [p(1-p)]^3 供 30%~50% 工作协程以新抽牌种子从中盘续打，
/// 将中后期胜负手训练密度提升 3~5 倍。
/// </summary>
internal sealed class OmegaCloseStatePool
{
    public sealed record CloseStateSnapshot(
        BattleState SnapshotState,
        int Viewer,
        int TurnNumber,
        float WinScore,
        float LearnabilityWeight,
        int CaptureSeed,
        PublicHandTracker Tracker0 = null,
        PublicHandTracker Tracker1 = null,
        string DeckSignature = "",
        long TrainingLineage = 0);

    private readonly int _capacity;
    private readonly int _minTurn;
    private readonly int _maxTurn;
    private readonly float _minWinScore;
    private readonly float _maxWinScore;
    private readonly object _lock = new();
    private readonly List<CloseStateSnapshot> _ring = new();
    private readonly Dictionary<string, int> _deckFreq = new(StringComparer.Ordinal);
    private int _writeCursor;
    private long _capturedCount;
    private long _sampledCount;

    public OmegaCloseStatePool(
        int capacity = 2048,
        int minTurn = 5,
        int maxTurn = 9,
        float minWinScore = 0.20f,
        float maxWinScore = 0.80f)
    {
        _capacity = Math.Max(16, capacity);
        _minTurn = minTurn;
        _maxTurn = maxTurn;
        _minWinScore = minWinScore;
        _maxWinScore = maxWinScore;
    }

    public int Count { get { lock (_lock) return _ring.Count; } }
    public long CapturedCount => Volatile.Read(ref _capturedCount);
    public long SampledCount => Volatile.Read(ref _sampledCount);

    public static float ComputeLearnability(float winScore)
    {
        float p = Math.Clamp(winScore, 0.01f, 0.99f);
        float v = p * (1f - p);
        return v * v * v;
    }

    /// <summary>尝试在当前合法主阶段决策点记录一个中后期焦灼快照（含双方公开手牌追踪历史，不重洗已在手的手牌）。</summary>
    public bool TryCapture(MatchRunner runner, int viewer, float winScore, int captureSeed, PublicHandTracker tracker0 = null, PublicHandTracker tracker1 = null)
    {
        var snapshot = CreateSnapshot(runner, viewer, winScore, captureSeed, tracker0, tracker1, null);
        if (snapshot == null) return false;
        Store(snapshot);
        return true;
    }

    internal CloseStateSnapshot CreateSnapshot(MatchRunner runner, int viewer, float winScore,
        int captureSeed, PublicHandTracker tracker0, PublicHandTracker tracker1, string deckSignature, long trainingLineage = 0)
    {
        if (runner == null || runner.IsWaitingForInput || runner.PendingChoice != null || runner.Phase == MatchPhase.Finished)
            return null;
        int turn = runner.State.TurnNumber;
        if (turn < _minTurn || turn > _maxTurn)
            return null;
        if (winScore < _minWinScore || winScore > _maxWinScore)
            return null;

        // 231.md 维度4 修复：使用 CloneFastExact 完整保留双方手牌与 PublicHandTracker 一致性，不在抓拍时重洗暗手
        var cloned = runner.State.CloneFastExact(captureSeed);
        string clan0 = cloned.Players[0].Leader?.Def?.Clan.Name ?? "N";
        string clan1 = cloned.Players[1].Leader?.Def?.Clan.Name ?? "N";
        deckSignature ??= string.CompareOrdinal(clan0, clan1) <= 0 ? $"{clan0}|{clan1}" : $"{clan1}|{clan0}";
        return new CloseStateSnapshot(
            cloned, viewer, turn, winScore, ComputeLearnability(winScore), captureSeed,
            tracker0?.CloneForRollout(), tracker1?.CloneForRollout(), deckSignature, trainingLineage);
    }

    internal void Store(CloseStateSnapshot snap)
    {
        lock (_lock)
        {
            if (_ring.Count < _capacity)
            {
                _ring.Add(snap);
            }
            else
            {
                string oldSig = _ring[_writeCursor].DeckSignature;
                if (!string.IsNullOrEmpty(oldSig) && _deckFreq.TryGetValue(oldSig, out int oldCnt))
                {
                    if (oldCnt <= 1) _deckFreq.Remove(oldSig);
                    else _deckFreq[oldSig] = oldCnt - 1;
                }
                _ring[_writeCursor] = snap;
            }
            if (!string.IsNullOrEmpty(snap.DeckSignature))
                _deckFreq[snap.DeckSignature] = _deckFreq.GetValueOrDefault(snap.DeckSignature) + 1;
            _writeCursor = (_writeCursor + 1) % _capacity;
        }
        Interlocked.Increment(ref _capturedCount);
    }

    /// <summary>按可学习度 [p(1-p)]^3 × Rare-Deck 逆频权重（234.md P0-3）抽样焦灼断点，仅重洗双方牌库。</summary>
    public bool TrySampleResumedRunner(int resampleSeed, out MatchRunner resumedRunner, out CloseStateSnapshot chosen)
    {
        resumedRunner = null;
        chosen = null;

        CloseStateSnapshot picked;
        lock (_lock)
        {
            if (_ring.Count == 0) return false;
            double totalW = 0.0;
            for (int i = 0; i < _ring.Count; i++)
            {
                int freq = string.IsNullOrEmpty(_ring[i].DeckSignature) ? 1 : _deckFreq.GetValueOrDefault(_ring[i].DeckSignature, 1);
                totalW += Math.Max(1e-6, _ring[i].LearnabilityWeight) / Math.Sqrt(1.0 + freq);
            }
            var rng = new Random(resampleSeed);
            double r = rng.NextDouble() * totalW;
            picked = _ring[^1];
            double acc = 0.0;
            for (int i = 0; i < _ring.Count; i++)
            {
                int freq = string.IsNullOrEmpty(_ring[i].DeckSignature) ? 1 : _deckFreq.GetValueOrDefault(_ring[i].DeckSignature, 1);
                acc += Math.Max(1e-6, _ring[i].LearnabilityWeight) / Math.Sqrt(1.0 + freq);
                if (acc >= r) { picked = _ring[i]; break; }
            }
        }

        // 231.md 维度4 修复：精确克隆后仅重洗双方牌库（Deck）顺序，保持已在手的实体与 PublicHandTracker 严格一致
        var freshState = picked.SnapshotState.CloneFastExact(resampleSeed);
        var shufRng = new Random(Seeds.Combine(resampleSeed, 5113));
        for (int p = 0; p < 2; p++)
        {
            var deck = freshState.Players[p].Deck;
            for (int i = deck.Count - 1; i > 0; i--)
            {
                int j = shufRng.Next(i + 1);
                (deck[i], deck[j]) = (deck[j], deck[i]);
            }
        }
        resumedRunner = MatchRunner.AttachPlaying(freshState);
        chosen = picked;
        Interlocked.Increment(ref _sampledCount);
        return true;
    }

    public object ExportStats() => new
    {
        capacity = _capacity,
        stored = Count,
        captured = CapturedCount,
        sampled = SampledCount,
        turnWindow = new[] { _minTurn, _maxTurn },
        winScoreWindow = new[] { _minWinScore, _maxWinScore },
    };
}
