using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;

namespace ShadowverseFan.Ui.Bridge;

/// <summary>卡片一览筛选条件（纯 C#，供 CardGalleryView 与无头回归共用）。</summary>
public sealed class CardGalleryFilterCriteria
{
    /// <summary>卡池 ID；null/空表示全部卡池。</summary>
    public string PoolId { get; set; }

    /// <summary>卡包 ID；null/空表示当前卡池范围下的全部卡包。</summary>
    public string PackId { get; set; }

    /// <summary>卡种过滤：0=全部，其余与 (int)CardKind 对齐。</summary>
    public int Kind { get; set; }

    /// <summary>职业名；null/空表示全部职业。</summary>
    public string Clan { get; set; }

    /// <summary>费用过滤：null=全部，0..7=精确费用，>=8=8+ 费。</summary>
    public int? CostBucket { get; set; }

    /// <summary>稀有度过滤：0=全部，1..4=青铜/白银/黄金/虹彩。</summary>
    public int Rarity { get; set; }

    /// <summary>兵种名；null/空表示全部兵种。</summary>
    public string Trait { get; set; }

    /// <summary>关键词内码（如 ward）；null/空表示全部关键词。</summary>
    public string Keyword { get; set; }

    /// <summary>是否包含衍生 Token。</summary>
    public bool IncludeTokens { get; set; }

    /// <summary>卡名/效果关键词搜索。</summary>
    public string SearchQuery { get; set; }
}

/// <summary>卡片一览卡池/卡包联动与多维筛选逻辑（零 Godot 依赖）。</summary>
public static class CardGalleryQuery
{
    public static List<(string PoolId, string Label)> GetPoolOptions(GameSessionStore store)
    {
        var list = new List<(string, string)>();
        if (store?.PoolConfigs == null) return list;

        foreach (var kv in store.PoolConfigs.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            string label = string.IsNullOrWhiteSpace(kv.Value?.Name) ? kv.Key : kv.Value.Name;
            list.Add((kv.Key, label));
        }
        return list;
    }

    public static string FormatPackLabel(GameSessionStore store, string packId)
    {
        if (string.IsNullOrEmpty(packId)) return "";
        if (store?.Catalog?.Packs != null
            && store.Catalog.Packs.TryGetValue(packId, out var pack)
            && !string.IsNullOrWhiteSpace(pack?.Name)
            && !string.Equals(pack.Name, packId, StringComparison.OrdinalIgnoreCase))
        {
            return pack.Name;
        }
        return packId;
    }

    /// <summary>
    /// 返回指定卡池下可选的卡包列表；poolId 为空时返回全部已安装卡包。
    /// </summary>
    public static List<(string PackId, string Label)> GetPackOptions(GameSessionStore store, string poolId)
    {
        var list = new List<(string, string)>();
        if (store?.Catalog?.Packs == null) return list;

        IEnumerable<string> packIds;
        if (!string.IsNullOrEmpty(poolId)
            && store.PoolConfigs.TryGetValue(poolId, out var cfg)
            && cfg?.EnabledPackIds != null)
        {
            packIds = cfg.EnabledPackIds
                .Where(pid => !string.IsNullOrEmpty(pid) && store.Catalog.Packs.ContainsKey(pid))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            packIds = store.Catalog.Packs.Keys;
        }

        // The pool's EnabledPackIds is its declared package order. The all-pools
        // gallery uses a deterministic ordinal pack-id order instead.
        if (string.IsNullOrEmpty(poolId) || !store.PoolConfigs.ContainsKey(poolId))
            packIds = packIds.OrderBy(x => x, StringComparer.Ordinal);
        foreach (var pid in packIds)
            list.Add((pid, FormatPackLabel(store, pid)));

        return list;
    }

    /// <summary>
    /// 返回指定卡池下可选的职业列表；poolId 为空时返回全局总表全部职业。
    /// 若卡池配置了 PoolClans，则按 PoolClans + 中立 限定，避免不同世代卡池职业混杂。
    /// </summary>
    public static List<string> GetClanOptions(GameSessionStore store, string poolId)
    {
        if (store?.Catalog == null) return new List<string>();

        if (!string.IsNullOrEmpty(poolId)
            && store.PoolConfigs.TryGetValue(poolId, out var cfg)
            && cfg?.PoolClans is { Count: > 0 })
        {
            var set = new HashSet<string>(cfg.PoolClans.Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);
            set.Add("中立");
            return set.OrderBy(x => x, StringComparer.Ordinal).ToList();
        }

        return EnumeratePoolCards(store, poolId)
            .Select(c => c.Clan.IsValid ? c.Clan.Name : "中立")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 枚举卡池内的基础卡牌集合：
    /// 选中具体卡池时优先走该卡池的 CardPoolRuntime（保留卡池内撞号隔离与启用包边界）；
    /// 未选卡池时走全局总表 GlobalCatalog.AllCards。
    /// </summary>
    public static IEnumerable<CardDef> EnumeratePoolCards(GameSessionStore store, string poolId)
    {
        if (store?.Catalog == null) return Enumerable.Empty<CardDef>();
        if (string.IsNullOrEmpty(poolId)) return store.Catalog.AllCards.Values;

        if (store.PoolRuntimes.TryGetValue(poolId, out var rt) && rt != null)
            return rt.AllCards.Values;

        if (store.PoolConfigs.TryGetValue(poolId, out var cfg) && cfg?.EnabledPackIds != null)
        {
            var enabled = new HashSet<string>(cfg.EnabledPackIds, StringComparer.OrdinalIgnoreCase);
            return store.Catalog.AllCards.Values.Where(c => enabled.Contains(c.PackId));
        }

        return Enumerable.Empty<CardDef>();
    }

    /// <summary>卡牌是否持有某关键词（含常驻关键词与能力体中的 ModifyKeywordNode）。</summary>
    public static bool HasKeyword(CardDef c, string keyword)
    {
        if (c == null || string.IsNullOrEmpty(keyword)) return false;
        if (c.InnateKeywords != null &&
            c.InnateKeywords.Any(k => string.Equals(k.Name, keyword, StringComparison.OrdinalIgnoreCase)))
            return true;
        foreach (var ab in c.Abilities ?? Array.Empty<AbilityDef>())
        {
            if (ab?.Body == null) continue;
            foreach (var n in ab.Body)
                if (n is ModifyKeywordNode mk &&
                    string.Equals(mk.Keyword.Name, keyword, StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        return false;
    }

    public static IOrderedEnumerable<T> SortByCostAndPack<T>(
        GameSessionStore store, string poolId, IEnumerable<T> cards, Func<T, CardDef> select)
    {
        var order = GetPackOptions(store, poolId)
            .Select((pack, index) => (pack.PackId, index))
            .ToDictionary(x => x.PackId, x => x.index, StringComparer.OrdinalIgnoreCase);
        return cards.OrderBy(x => select(x).BaseCost)
            .ThenBy(x => select(x).PackId != null && order.TryGetValue(select(x).PackId, out int rank) ? rank : int.MaxValue)
            .ThenBy(x => select(x).PackId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => select(x).CardId);
    }

    public static List<CardDef> Filter(
        GameSessionStore store,
        CardGalleryFilterCriteria criteria,
        Func<CardDef, bool> extraPredicate = null)
    {
        if (store?.Catalog == null) return new List<CardDef>();
        criteria ??= new CardGalleryFilterCriteria();

        IEnumerable<CardDef> query = EnumeratePoolCards(store, criteria.PoolId);

        if (!criteria.IncludeTokens)
            query = query.Where(c => !c.IsToken);

        if (criteria.Kind != 0)
            query = query.Where(c => (int)c.Kind == criteria.Kind);

        if (!string.IsNullOrEmpty(criteria.PackId))
        {
            string wantPack = criteria.PackId;
            query = query.Where(c => string.Equals(c.PackId, wantPack, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(criteria.Clan))
        {
            string wantClan = criteria.Clan;
            query = query.Where(c =>
                string.Equals(c.Clan.IsValid ? c.Clan.Name : "中立", wantClan, StringComparison.OrdinalIgnoreCase));
        }

        if (criteria.CostBucket is int costSel)
        {
            query = costSel >= 8
                ? query.Where(c => c.BaseCost >= 8)
                : query.Where(c => c.BaseCost == costSel);
        }

        if (criteria.Rarity > 0)
        {
            int rar = criteria.Rarity;
            query = query.Where(c => c.Rarity == rar);
        }

        if (!string.IsNullOrEmpty(criteria.Trait))
        {
            string wantTrait = criteria.Trait;
            query = query.Where(c => c.Traits != null &&
                c.Traits.Any(t => TraitPresentation.Matches(t.Name, wantTrait)));
        }

        if (!string.IsNullOrEmpty(criteria.Keyword))
        {
            string wantKw = criteria.Keyword;
            query = query.Where(c => HasKeyword(c, wantKw));
        }

        if (extraPredicate != null)
            query = query.Where(extraPredicate);

        string q = (criteria.SearchQuery ?? "").Trim();
        if (q.Length > 0)
        {
            query = query.Where(c =>
                (c.Name ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (c.NameChs ?? "").Contains(q)
                || (store.CardPrinter != null && store.CardPrinter.PrintCard(c).Contains(q)));
        }

        return SortByCostAndPack(store, criteria.PoolId, query, c => c).ToList();
    }
}
