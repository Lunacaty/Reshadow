using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.DeckSearch.Omega;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Packs;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace ShadowverseFan.DeckSearch;

/// <summary>
/// 100% 零人工先验（Tabula Rasa）协同图构筑采样器：
///   - 不预设任何必带卡或种子牌表；
///   - 完全基于 AstCardRoleScanner 从卡池 AST 自动提取的生产/消费耦合矩阵 S(c1, c2) 与行为生态位偏好采样合法 40 张构筑；
///   - 支持连续潜空间权重向量 u -> 合法 40 张构筑投影（供 Stage 6 CMA-MAE 深度代理演化直接调用）。
/// </summary>
internal sealed class SynergyDeckGenerator
{
    private sealed class SynergyMatrices
    {
        internal readonly ConditionalWeakTable<IReadOnlyDictionary<int, CardSemanticProfile>,
            ConcurrentDictionary<string, double[,]>> ByProfiles = new();
    }
    private static readonly ConditionalWeakTable<CardPoolRuntime, SynergyMatrices> Matrices = new();
    private readonly CardPoolRuntime _runtime;
    private readonly CardPool _view;
    private readonly AiSettings _ai;
    private readonly CardDef[] _eligible;
    private readonly int[] _copyLimits;
    private readonly int[] _minCopies;
    private readonly List<string> _chosenExtraClans;
    private readonly CardSemanticProfile[] _profiles;
    private readonly double[,] _synergy;

    public string Clan => _ai.LeaderClan;
    public IReadOnlyList<CardDef> EligibleCards => _eligible;
    public IReadOnlyList<int> CopyLimits => _copyLimits;
    public IReadOnlyList<int> MinCopies => _minCopies;
    public int TargetDeckSize => _ai.DeckSize ?? _view.BaseRules.MinDeckSize;

    public SynergyDeckGenerator(CardPoolRuntime runtime, CardPool view, AiSettings ai,
        IReadOnlyDictionary<int, CardSemanticProfile> sharedProfiles,
        IReadOnlySet<int> extraExcludedCardIds = null)
    {
        _runtime = runtime;
        _view = view;
        _ai = ai;

        _chosenExtraClans = (ai.ChosenExtraClans ?? Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var allowedClans = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ai.LeaderClan };
        foreach (var ec in (ai.AdditionalClans ?? Array.Empty<string>()).Concat(_chosenExtraClans))
            if (!string.IsNullOrWhiteSpace(ec)) allowedClans.Add(ec);
        if (ai.IncludeNeutral) allowedClans.Add("中立");
        else allowedClans.Remove("中立");

        var allowIds = ai.AllowedCardIds is { Length: > 0 } ? ai.AllowedCardIds.ToHashSet() : null;
        var denyIds = (ai.ExcludedCardIds ?? Array.Empty<int>()).ToHashSet();
        if (extraExcludedCardIds != null)
            foreach (int x in extraExcludedCardIds) denyIds.Add(x);
        var allowPacks = ai.AllowedPacks is { Length: > 0 }
            ? ai.AllowedPacks.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;

        _eligible = runtime.AllCards.Values
            .Where(c => view.ContainsCard(c.CardId)
                && (view.BaseRules.AllowTokensInConstructedDeck || !c.IsToken)
                && c.Kind is CardKind.Follower or CardKind.Spell or CardKind.Amulet
                && (allowIds == null || allowIds.Contains(c.CardId))
                && !denyIds.Contains(c.CardId)
                && (allowPacks == null || allowPacks.Contains(c.PackId))
                && allowedClans.Contains(c.Clan.IsValid ? c.Clan.Name : "中立"))
            .OrderBy(c => c.CardId)
            .ToArray();

        if (_eligible.Length == 0)
            throw new ArgumentException($"{ai.Id} 的选卡约束范围内没有合法候选卡。");

        _copyLimits = _eligible.Select(c =>
            c.DeckModifiers.FirstOrDefault(m => m.Kind == DeckModKind.OverrideSelfCopyLimit)?.Value
            ?? view.BaseRules.MaxCopiesPerCard).ToArray();

        _minCopies = new int[_eligible.Length];
        if (ai.RequiredCopies is { Count: > 0 })
        {
            var idToIdx = _eligible.Select((c, idx) => (c.CardId, idx)).ToDictionary(x => x.CardId, x => x.idx);
            foreach (var (reqId, reqCnt) in ai.RequiredCopies)
            {
                if (!idToIdx.TryGetValue(reqId, out int idx) || reqCnt < 1 || reqCnt > _copyLimits[idx])
                    throw new ArgumentException($"{ai.Id} 的必带牌 {reqId}×{reqCnt} 超出可选范围或单卡上限。");
                _minCopies[idx] = reqCnt;
            }
        }
        if (_minCopies.Sum() > TargetDeckSize || _copyLimits.Sum() < TargetDeckSize)
            throw new ArgumentException($"{ai.Id} 的必带张数或可选卡池容量无法组成 {TargetDeckSize} 张合法构筑。");

        _profiles = _eligible.Select(c => sharedProfiles[c.CardId]).ToArray();
        int n = _eligible.Length;
        // Rule pools and their semantic profiles are frozen for the lifetime of a run.
        // Required-copy constraints change the projection, while this pair matrix stays identical.
        var matrices = Matrices.GetValue(runtime, _ => new()).ByProfiles.GetValue(sharedProfiles, _ => new());
        string matrixKey = string.Join(",", _eligible.Select(c => c.CardId));
        _synergy = matrices.GetOrAdd(matrixKey, _ =>
        {
            var matrix = new double[n, n];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    matrix[i, j] = AstCardRoleScanner.ComputePairSynergy(_profiles[i], _eligible[i], _profiles[j], _eligible[j]);
            return matrix;
        });
    }

    public bool SatisfiesConstraints(ConstructedDeck deck)
    {
        if (deck?.Cards == null) return false;
        int total = 0;
        var eligibleSet = _eligible.Select((c, i) => (c.CardId, i)).ToDictionary(x => x.CardId, x => x.i);
        var actual = new int[_eligible.Length];
        foreach (var (cid, cnt) in deck.Cards)
        {
            if (cnt <= 0 || !eligibleSet.TryGetValue(cid, out int idx) || cnt > _copyLimits[idx])
                return false;
            actual[idx] += cnt;
            total += cnt;
        }
        if (_ai.DeckSize.HasValue && total != _ai.DeckSize.Value) return false;
        for (int i = 0; i < _minCopies.Length; i++)
            if (actual[i] < _minCopies[i]) return false;
        return true;
    }

    /// <summary>
    /// Tabula Rasa 生态位探索构筑生成：
    /// nicheTargetPace in [0, 1] (0=极速快攻, 1=慢速控制/大终端),
    /// nicheTargetBurst in [0, 1] (0=纯随从铺场, 1=高法术/连击/增幅/终端组合技)。
    /// </summary>
    public Candidate SampleTabulaRasa(Random rng, double nicheTargetPace, double nicheTargetBurst, Candidate parent = null)
    {
        int n = _eligible.Length;
        int deckSize = TargetDeckSize;
        var counts = new int[n];
        Array.Copy(_minCopies, counts, n);

        if (parent != null)
        {
            var idToLocal = _eligible.Select((c, idx) => (c.CardId, idx)).ToDictionary(x => x.CardId, x => x.idx);
            foreach (var (cid, cnt) in parent.Deck.Cards)
                if (idToLocal.TryGetValue(cid, out int lIdx))
                    counts[lIdx] = Math.Clamp(Math.Max(cnt, _minCopies[lIdx]), 0, _copyLimits[lIdx]);

            // 成组协同变异：移除 3~9 张非必带旧卡，腾出卡位探索新协同组合
            int removeBudget = rng.NextDouble() < 0.65 ? rng.Next(2, 5) : rng.Next(5, 11);
            for (int r = 0; r < removeBudget; r++)
            {
                var occupied = Enumerable.Range(0, n).Where(i => counts[i] > _minCopies[i]).ToArray();
                if (occupied.Length == 0) break;
                int pick = occupied[rng.Next(occupied.Length)];
                counts[pick]--;
            }
        }

        while (counts.Sum() > deckSize)
        {
            var removable = Enumerable.Range(0, n).Where(i => counts[i] > _minCopies[i]).ToArray();
            if (removable.Length == 0) break;
            counts[removable[rng.Next(removable.Length)]]--;
        }

        double preferredAvgCost = 1.9 + nicheTargetPace * 2.8;
        var weights = new double[n];
        int current = counts.Sum();
        int safety = deckSize * 6;

        while (current < deckSize && safety-- > 0)
        {
            double wSum = 0;
            for (int i = 0; i < n; i++)
            {
                if (counts[i] >= _copyLimits[i]) { weights[i] = 0; continue; }
                var def = _eligible[i];
                var prof = _profiles[i];

                // 1. 曲线塑形
                double costDist = Math.Abs(def.BaseCost - preferredAvgCost);
                double w = Math.Exp(-0.32 * costDist);

                // 2. 生态位爆发度倾向（完全只看通用 AST 角色属性，不认任何具体卡号！）
                bool isSynergyPiece = (prof.Roles & (TacticalRole.ComboScaling | TacticalRole.SpellboostPayoff
                    | TacticalRole.SpellboostDriver | TacticalRole.RefillsPlayPoints | TacticalRole.TerminalBoss
                    | TacticalRole.SelfBounce | TacticalRole.SpawnsCheapTokens | TacticalRole.EarthSigilProducer
                    | TacticalRole.EarthRiteConsumer | TacticalRole.ShadowConsumer)) != 0
                    || def.Kind != CardKind.Follower;

                if (nicheTargetBurst >= 0.55 && isSynergyPiece)
                    w *= 1.0 + 2.2 * nicheTargetBurst;
                else if (nicheTargetBurst <= 0.35 && def.Kind == CardKind.Follower && def.BaseCost <= 4)
                    w *= 2.0;

                // 3. 与当前已选入牌组的卡牌计算 AST 协同共振指数 exp(beta * sum S(i, j))
                double synScore = 0;
                for (int j = 0; j < n; j++)
                    if (counts[j] > 0)
                        synScore += counts[j] * _synergy[i, j];
                w *= Math.Exp(Math.Min(3.2, synScore * 0.22));

                // 4. 鼓励核心卡成套满编（2~3 张稳定性远高于 40 张宇宙单卡）
                if (counts[i] > 0) w *= 2.65;

                // 5. 职业卡适度优先于纯中立白板
                if (def.Clan.IsValid && string.Equals(def.Clan.Name, _ai.LeaderClan, StringComparison.OrdinalIgnoreCase))
                    w *= 1.35;

                weights[i] = w;
                wSum += w;
            }

            if (wSum <= 0) break;
            double roll = rng.NextDouble() * wSum;
            int chosen = 0;
            double acc = 0;
            for (int i = 0; i < n; i++)
            {
                acc += weights[i];
                if (roll <= acc) { chosen = i; break; }
            }

            // 每次选中一个新体系点时，高概率连抓 2~3 张同名卡保证构筑浓度
            int avail = _copyLimits[chosen] - counts[chosen];
            int addCopies = counts[chosen] == 0 && rng.NextDouble() < 0.72
                ? Math.Min(avail, Math.Min(3, deckSize - current))
                : Math.Min(avail, 1);
            counts[chosen] += addCopies;
            current += addCopies;
        }

        return BuildCandidateFromLocalCounts(counts);
    }

    /// <summary>将连续潜空间向量 logits [EligibleCount] 投影为严格合法的构筑（严格保底 RequiredCopies）。</summary>
    public Candidate ProjectContinuousVector(IReadOnlyList<double> logits)
    {
        int n = _eligible.Length;
        int deckSize = TargetDeckSize;
        var counts = new int[n];
        Array.Copy(_minCopies, counts, n);
        var order = Enumerable.Range(0, n)
            .OrderByDescending(i => i < logits.Count ? logits[i] : 0.0)
            .ToArray();

        int total = counts.Sum();
        foreach (int idx in order)
        {
            if (total >= deckSize) break;
            int avail = _copyLimits[idx] - counts[idx];
            if (avail <= 0) continue;
            int take = Math.Min(avail, deckSize - total);
            counts[idx] += take;
            total += take;
        }
        return BuildCandidateFromLocalCounts(counts);
    }

    private Candidate BuildCandidateFromLocalCounts(int[] counts)
    {
        var cards = new List<(int cardId, int count)>();
        for (int i = 0; i < counts.Length; i++)
            if (counts[i] > 0)
                cards.Add((_eligible[i].CardId, counts[i]));

        var deck = new ConstructedDeck
        {
            PoolId = _view.PoolId,
            LeaderClan = _ai.LeaderClan,
            ChosenExtraClans = _chosenExtraClans,
            Cards = cards.OrderBy(x => x.cardId).ToList(),
        };
        var prof = DeckRuleResolver.ResolveAndValidate(deck, _view);
        if (!prof.IsValid || !SatisfiesConstraints(deck)) return null;
        string key = OmegaEvidence.DeckKey(deck);
        return new Candidate(_ai, deck, prof, key);
    }
}
