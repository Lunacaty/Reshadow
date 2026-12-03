using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record ActionCatalogSnapshot(
    string Phase,
    int KernelCount,
    int ExpandedCount,
    int OfferedCount,
    int TruncatedCount,
    string TruncationReason,
    int PageCount);

internal sealed record PaginatedEncodedObservation(
    EncodedObservation[] Pages,
    int TotalLegalActions,
    string[] CanonicalKeys,
    ActionCatalogSnapshot Audit);

internal sealed record PaginatedPolicyResult(
    float LossProb,
    float DrawProb,
    float WinProb,
    float WinScore,
    float[] PolicyProbs,
    float[] RawLogits,
    float[] OpponentDeckPosterior,
    float[] HiddenSlotTopCardScores,
    short[] HiddenSlotTopCardIdx,
    ActionCatalogSnapshot Audit);

/// <summary>
/// S0 动作目录三层审计（kernel / expanded / offered）与无上限分页打分工具：
/// 彻底观测 64 槽上限是否裁剪了高价值合法动作，并支持通过原始 logits 分页合并做全量 masked softmax。
/// </summary>
internal static class OmegaActionAudit
{
    private static long _totalDecisions;
    private static long _truncatedDecisions;
    private static long _maxExpandedObserved;
    private static long _totalTruncatedActions;
    private static readonly ConcurrentDictionary<string, long> _phaseCounts = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> _reasonCounts = new(StringComparer.Ordinal);

    public static void Reset()
    {
        Interlocked.Exchange(ref _totalDecisions, 0);
        Interlocked.Exchange(ref _truncatedDecisions, 0);
        Interlocked.Exchange(ref _maxExpandedObserved, 0);
        Interlocked.Exchange(ref _totalTruncatedActions, 0);
        _phaseCounts.Clear();
        _reasonCounts.Clear();
    }

    public static ActionCatalogSnapshot Record(string phase, int kernelCount, int expandedCount, int offeredCount, int pageCount = 1)
    {
        int truncated = Math.Max(0, expandedCount - offeredCount);
        string reason = truncated == 0
            ? "none"
            : (expandedCount > kernelCount && kernelCount <= OmegaEncoder.MaxActions ? "fusion_overflow" : "legacy64_cap");

        Interlocked.Increment(ref _totalDecisions);
        _phaseCounts.AddOrUpdate(phase, 1, (_, v) => v + 1);
        _reasonCounts.AddOrUpdate(reason, 1, (_, v) => v + 1);

        if (truncated > 0)
        {
            Interlocked.Increment(ref _truncatedDecisions);
            Interlocked.Add(ref _totalTruncatedActions, truncated);
        }

        long curMax;
        do { curMax = Volatile.Read(ref _maxExpandedObserved); }
        while (expandedCount > curMax && Interlocked.CompareExchange(ref _maxExpandedObserved, expandedCount, curMax) != curMax);

        return new ActionCatalogSnapshot(phase, kernelCount, expandedCount, offeredCount, truncated, reason, pageCount);
    }

    public static object ExportSummary() => new
    {
        totalDecisions = Volatile.Read(ref _totalDecisions),
        truncatedDecisions = Volatile.Read(ref _truncatedDecisions),
        totalTruncatedActions = Volatile.Read(ref _totalTruncatedActions),
        maxExpandedObserved = Volatile.Read(ref _maxExpandedObserved),
        phaseCounts = _phaseCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value),
        reasonCounts = _reasonCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value),
    };

    /// <summary>
    /// 为合法动作构造零碰撞规范键：覆盖动作类型、主体 EntityId、目标 EntityId、有序融合材料 ID 与当前有效费用，
    /// 保证同名不同费用手牌、多材料融合与跨页 EndTurn 均无键碰撞。
    /// </summary>
    public static string CanonicalActionKey(PlayerAction act, BattleState state)
    {
        int subjId = act.Subject?.EntityId ?? -1;
        int targId = act.Target?.EntityId ?? -1;
        int cost = act.Subject != null && state != null ? state.EffectiveCost(act.Subject) : -1;
        if (act.Materials is { Count: > 0 })
        {
            var mats = act.Materials.Select(m => m.EntityId).OrderBy(id => id);
            return $"{(int)act.Kind}:{subjId}:{targId}:c{cost}:m{string.Join(',', mats)}";
        }
        return $"{(int)act.Kind}:{subjId}:{targId}:c{cost}";
    }

    /// <summary>
    /// 分页仅用于存储和传输轨迹。策略头同时看到同一决策的全部合法动作。
    /// </summary>
    public static PaginatedPolicyResult EvaluatePaginated(
        IOmegaInferencer inferencer,
        PaginatedEncodedObservation paginated)
    {
        int total = paginated.TotalLegalActions;
        if (paginated.Pages.Length == 0 || total == 0)
        {
            return new PaginatedPolicyResult(
                0f, 1f, 0f, 0.5f,
                Array.Empty<float>(),
                Array.Empty<float>(),
                Array.Empty<float>(),
                Array.Empty<float>(),
                Array.Empty<short>(),
                paginated.Audit);
        }

        var first = inferencer.Evaluate(MergeActionPages(paginated.Pages));
        if (first.PolicyLogits.Length < total)
            throw new InvalidDataException($"Expected {total} policy logits, got {first.PolicyLogits.Length}.");
        var rawAll = first.PolicyLogits.AsSpan(0, total).ToArray();

        float maxLogit = float.NegativeInfinity;
        for (int i = 0; i < total; i++)
            if (rawAll[i] > maxLogit) maxLogit = rawAll[i];

        var probsAll = new float[total];
        double sum = 0.0;
        for (int i = 0; i < total; i++)
        {
            double e = Math.Exp(rawAll[i] - maxLogit);
            probsAll[i] = (float)e;
            sum += e;
        }
        double inv = sum > 0.0 ? 1.0 / sum : 1.0 / Math.Max(1, total);
        for (int i = 0; i < total; i++) probsAll[i] = (float)(probsAll[i] * inv);

        return new PaginatedPolicyResult(
            first.LossProb, first.DrawProb, first.WinProb, first.WinScore,
            probsAll, rawAll, first.OpponentDeckPosterior,
            first.HiddenSlotTopCardScores, first.HiddenSlotTopCardIdx,
            paginated.Audit);
    }

    internal static EncodedObservation MergeActionPages(EncodedObservation[] pages)
    {
        if (pages.Length == 1) return pages[0];
        int total = pages.Sum(page => page.ActionCount);
        int dim = OmegaEncoder.ActionFeatureDim;
        var merged = pages[0] with
        {
            ActionKinds = new byte[total],
            ActionSrcTokens = new byte[total],
            ActionDstTokens = new byte[total],
            ActionFeatures = new float[total * dim],
            LegalActionMask = new bool[total],
            ActionCount = total,
        };
        int offset = 0;
        foreach (var page in pages)
        {
            int count = page.ActionCount;
            Array.Copy(page.ActionKinds, 0, merged.ActionKinds, offset, count);
            Array.Copy(page.ActionSrcTokens, 0, merged.ActionSrcTokens, offset, count);
            Array.Copy(page.ActionDstTokens, 0, merged.ActionDstTokens, offset, count);
            Array.Copy(page.ActionFeatures, 0, merged.ActionFeatures, offset * dim, count * dim);
            Array.Copy(page.LegalActionMask, 0, merged.LegalActionMask, offset, count);
            offset += count;
        }
        return merged;
    }
}
