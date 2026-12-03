using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>
/// S3 构筑母子共享种子配对复赛与多卡联动包替换（对应 223 §6 / 225 §5）：
///   1. PairSeed 仅绑定 (experimentId, foeId, replicate)，彻底解耦卡组键，
///      确保母本与改牌子本面对同一对手、同一复本时共享完全一致的抽牌与对战随机种子；
///   2. 支持 2~4 张多卡联动包替换（Synergy Package Swap），并强制校验 40 张 / 单卡上限 3 张 / 职业与非衍生合法性；
///   3. 计算按环境份额 x 加权的母子净改良 Δ(x) = Σ_i x_i (s_child,i - s_parent,i) 与第二驾驶员排序翻转检测。
/// </summary>
internal static class OmegaDeckEditStudy
{
    public sealed record SynergyPackageEdit(
        string PackageName,
        int[] RemoveCardIds,
        int[] AddCardIds);

    public sealed record PairedDeckComparison(
        string ExperimentId,
        string ParentName,
        string ChildName,
        double WeightedDelta,
        double[] PerOpponentDeltas,
        bool RankingReversedBySecondPilot);

    /// <summary>与卡组键完全解耦的母子共享种子：只依赖 (experimentId, foeIndex, replicate)。</summary>
    public static int SharedParentChildSeed(string experimentId, int foeIndex, int replicate)
    {
        unchecked
        {
            int h = 17;
            foreach (char ch in experimentId ?? string.Empty)
                h = h * 31 + ch;
            h = h * 31 + foeIndex * 7919;
            h = h * 31 + replicate * 104729;
            return h;
        }
    }

    /// <summary>应用 2~4 张多卡联动包替换，并严格校验 40 张 / 同名 ≤3 张 / 非衍生 / 所属职业或中立合法性。</summary>
    public static bool TryApplySynergyPackage(
        CardPoolRuntime pool,
        ConstructedDeck parent,
        SynergyPackageEdit edit,
        out ConstructedDeck child,
        out string error)
    {
        child = null;
        error = null;
        if (edit.RemoveCardIds == null || edit.AddCardIds == null || edit.RemoveCardIds.Length != edit.AddCardIds.Length)
        {
            error = "Remove and Add card counts must match.";
            return false;
        }
        if (edit.RemoveCardIds.Length < 1 || edit.RemoveCardIds.Length > 4)
        {
            error = "Synergy package swap size must be within 1..4 cards.";
            return false;
        }

        var cards = new List<int>(40);
        foreach (var (cid, cnt) in parent.Cards)
            for (int k = 0; k < cnt; k++) cards.Add(cid);

        foreach (int rem in edit.RemoveCardIds)
        {
            if (!cards.Remove(rem))
            {
                error = $"Parent deck does not contain card {rem} to remove.";
                return false;
            }
        }
        foreach (int add in edit.AddCardIds)
        {
            if (!pool.AllCards.TryGetValue(add, out var def))
            {
                error = $"Card {add} does not exist in pool.";
                return false;
            }
            if (def.IsToken)
            {
                error = $"Token card {add} cannot be added to a constructed deck.";
                return false;
            }
            string cClan = def.Clan.IsValid ? (def.Clan.Name ?? "中立") : "中立";
            if (!string.Equals(cClan, "中立", StringComparison.Ordinal) &&
                !string.Equals(cClan, parent.LeaderClan, StringComparison.Ordinal))
            {
                error = $"Card {add} ({cClan}) violates deck clan {parent.LeaderClan}.";
                return false;
            }
            cards.Add(add);
        }

        if (cards.Count != 40)
        {
            error = $"Deck must have 40 cards, got {cards.Count}.";
            return false;
        }
        var grouped = new List<(int cardId, int count)>();
        foreach (var grp in cards.GroupBy(id => id).OrderBy(g => g.Key))
        {
            int c = grp.Count();
            if (c > 3)
            {
                error = $"Card {grp.Key} exceeds 3-copy limit ({c}).";
                return false;
            }
            grouped.Add((grp.Key, c));
        }

        child = new ConstructedDeck
        {
            DeckId = $"{parent.DeckId}+{edit.PackageName}",
            Name = $"{parent.Name}+{edit.PackageName}",
            PoolId = parent.PoolId,
            LeaderClan = parent.LeaderClan,
            Cards = grouped,
            ChosenExtraClans = parent.ChosenExtraClans.ToList(),
        };
        return true;
    }

    /// <summary>按封存环境份额 x 加权计算母子改良值，并检测第二驾驶员是否发生正负排序翻转。</summary>
    public static PairedDeckComparison EvaluateWeightedImprovement(
        string experimentId,
        string parentName,
        string childName,
        double[] metaShares,
        double[] parentScoresPrimary,
        double[] childScoresPrimary,
        double[] parentScoresSecondPilot = null,
        double[] childScoresSecondPilot = null)
    {
        int m = metaShares.Length;
        var deltas = new double[m];
        double wSum = 0.0;
        double weightedDelta = 0.0;
        for (int i = 0; i < m; i++)
        {
            deltas[i] = childScoresPrimary[i] - parentScoresPrimary[i];
            weightedDelta += metaShares[i] * deltas[i];
            wSum += metaShares[i];
        }
        if (wSum > 0.0) weightedDelta /= wSum;

        bool reversed = false;
        if (parentScoresSecondPilot != null && childScoresSecondPilot != null && parentScoresSecondPilot.Length == m)
        {
            double secondDelta = 0.0;
            for (int i = 0; i < m; i++)
                secondDelta += metaShares[i] * (childScoresSecondPilot[i] - parentScoresSecondPilot[i]);
            if (wSum > 0.0) secondDelta /= wSum;
            reversed = (weightedDelta > 1e-6 && secondDelta < -1e-6) || (weightedDelta < -1e-6 && secondDelta > 1e-6);
        }

        return new PairedDeckComparison(experimentId, parentName, childName, weightedDelta, deltas, reversed);
    }
}
