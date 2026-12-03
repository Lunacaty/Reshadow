using System.Text.Json;
using System.Text.Json.Serialization;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch;

internal sealed record SearchSettings
{
    public string PacksDirectory { get; init; } = "../../data/packs";
    public string PoolFile { get; init; } = "../../data/pools/official-standard.pool.json";
    public string[] EnabledPacks { get; init; }
    public int Seed { get; init; } = 51413;
    public int Workers { get; init; } = 4;
    public int Generations { get; init; } = 6;
    public int PopulationPerAi { get; init; } = 18;
    public int SurvivorsPerAi { get; init; } = 4;
    public int OpponentsPerAi { get; init; } = 2;
    public int ScreeningPairs { get; init; } = 2;
    public int FinalPairs { get; init; } = 16;
    public int MaxDecisions { get; init; } = 1200;
    public int PolicyTrainingRounds { get; init; }
    public int PolicyTrainingPairs { get; init; } = 8;
    public int SimulationBudget { get; init; } = 8;
    public bool? UseOmega { get; init; }
    public string ConstructionMethod { get; init; } = "surrogate";
    public AiSettings[] Ais { get; init; } = Array.Empty<AiSettings>();

    internal static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    internal void Validate()
    {
        if (ConstructionMethod is not ("surrogate" or "random" or "single-swap" or "map-elites"))
            throw new ArgumentException("constructionMethod must be surrogate, random, single-swap, or map-elites.");
        if (Workers < 1 || Generations < 1 || PopulationPerAi < 2
            || SurvivorsPerAi < 1 || SurvivorsPerAi >= PopulationPerAi
            || OpponentsPerAi < 1 || ScreeningPairs < 1 || FinalPairs < 1 || MaxDecisions < 1
            || PolicyTrainingRounds < 0 || PolicyTrainingPairs < 1 || PolicyTrainingPairs > int.MaxValue / 2
            || SimulationBudget < 0 || SimulationBudget > 64)
            throw new ArgumentException("搜索规模必须为正数，每组保留数须小于种群大小，单步搜索预算须在 0–64 之间。");
        if (Ais == null || Ais.Length == 0 || Ais.Any(ai => ai == null
            || string.IsNullOrWhiteSpace(ai.Id) || string.IsNullOrWhiteSpace(ai.LeaderClan)))
            throw new ArgumentException("至少需要一个 AI，每个 AI 须填写 id 和 leaderClan。");
        if (Ais.Select(ai => ai.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Ais.Length)
            throw new ArgumentException("AI 的 id 必须唯一。");
    }

    internal bool ShouldUseOmega(string gameRoot)
    {
        if (UseOmega.HasValue) return UseOmega.Value;
        var (_, rnetPath) = Omega.OmegaModelRegistry.Resolve(gameRoot);
        // 不仅要「文件存在」，还要「当前代码读得懂」：格式升级或特征扩维后，
        // 旧 .rnet 存在也不再是可用的 Omega 权重，此时应回落到对照基线，
        // 而不是让整个流程在推理阶段抛异常。
        if (!Omega.ManagedCudaInferencer.IsValidCurrentRnet(rnetPath, -1)) return false;
        if (!string.IsNullOrWhiteSpace(PoolFile) && PoolFile.Contains("sv1", StringComparison.OrdinalIgnoreCase))
            return false;
        return Ais.All(a => a.Pilot == PilotKind.Tactical
            && Omega.OmegaEncoder.CanonicalClans.Contains(a.LeaderClan, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 在 data/&lt;池名&gt;/&lt;池名&gt;.pool.json 里按文件名主干查找卡池。
    /// 新结构把池文件放进与池同名的目录，旧配置里的 data/pools/xxx.pool.json 已不存在。
    /// </summary>
    private static string FindPoolFileByStem(string configDirectory, string stem)
    {
        try
        {
            string dataRoot = Path.GetFullPath(Path.Combine(configDirectory, "data"), configDirectory);
            if (!Directory.Exists(dataRoot)) return null;
            foreach (string dir in Directory.GetDirectories(dataRoot))
            {
                string sameName = Path.Combine(dir, stem + ".pool.json");
                if (File.Exists(sameName)) return sameName;
            }
            foreach (string file in Directory.GetFiles(dataRoot, "*.pool.json", SearchOption.AllDirectories))
            {
                if (string.Equals(Path.GetFileNameWithoutExtension(file), stem, StringComparison.OrdinalIgnoreCase))
                    return file;
            }
        }
        catch { }
        return null;
    }

    internal CardPoolRuntime LoadPool(string configDirectory)
    {
        string packs = Path.GetFullPath(PacksDirectory, configDirectory);
        string pool = Path.GetFullPath(PoolFile, configDirectory);

        // 数据目录现在是 data/<卡池>/<卡包>/pack.json 的两层结构，
        // 而历史配置里 PacksDirectory 写的是旧的 data/packs。
        // 旧目录不存在时回退到 data 根，否则 --run-sv2-01-meta 这类
        // 内置默认路径会直接报「卡池引用了不存在的卡包」。
        if (!Directory.Exists(packs))
        {
            string dataRoot = Path.GetFullPath(Path.Combine(configDirectory, "data"), configDirectory);
            if (Directory.Exists(dataRoot)) packs = dataRoot;
        }

        // 卡池文件同理：新结构在 data/<池名>/<池名>.pool.json。
        if (!File.Exists(pool))
        {
            string byName = FindPoolFileByStem(configDirectory, Path.GetFileNameWithoutExtension(PoolFile));
            if (byName != null) pool = byName;
        }

        if (!Directory.Exists(packs)) throw new DirectoryNotFoundException(packs);
        if (!File.Exists(pool)) throw new FileNotFoundException("找不到卡池配置。", pool);
        var source = PoolConfigLoader.LoadPool(pool);
        var available = CardPackLoader.LoadAll(packs)
            .ToDictionary(pack => pack.PackId, StringComparer.OrdinalIgnoreCase);
        bool isSubset = EnabledPacks != null
            && !source.EnabledPackIds.Order(StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(EnabledPacks.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var enabledList = EnabledPacks?.ToList() ?? source.EnabledPackIds;
        if (enabledList.Count == 0)
            throw new ArgumentException("卡池没有启用的卡包，请在搜索配置中填写 enabledPacks。");

        var filteredNamedDecks = source.NamedDecks;
        if (isSubset)
        {
            var enabledCards = enabledList
                .Where(id => available.ContainsKey(id))
                .SelectMany(id => available[id].Cards)
                .ToArray();
            var idSet = enabledCards.Where(c => c.CardId > 0).Select(c => c.CardId).ToHashSet();
            var nameSet = enabledCards.SelectMany(c => new[] { c.NameEng, c.NameChs })
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool EntryInSubset(NamedDeckEntryRaw e) =>
                (e.CardId > 0 && idSet.Contains(e.CardId))
                || (!string.IsNullOrWhiteSpace(e.CardName) && nameSet.Contains(e.CardName));

            if (source.NamedDecks is { Count: > 0 })
                filteredNamedDecks = source.NamedDecks.Where(nd => nd.Entries.All(EntryInSubset)).ToList();

            foreach (string packId in enabledList)
            {
                if (!available.TryGetValue(packId, out var pDef) || pDef.NamedDecks == null) continue;
                pDef.NamedDecks.RemoveAll(nd => !nd.Entries.All(EntryInSubset));
            }
        }

        var config = new CardPoolConfig
        {
            PoolId = isSubset ? source.PoolId + "-subset" : source.PoolId,
            Name = source.Name,
            Rules = source.Rules,
            EnabledPackIds = enabledList,
            NamedDecks = filteredNamedDecks,
            PoolClans = source.PoolClans,
            LeaderCounters = source.LeaderCounters,
        };
        var result = CardPoolBuilder.Build(config, available);
        if (!result.Ok)
            throw new InvalidOperationException("卡池构建失败。\n" + string.Join("\n", result.Errors.Take(15)));
        return result.Pool;
    }
}

internal sealed class AiSettings
{
    public string Id { get; init; } = "";
    public string LeaderClan { get; init; } = "";
    public bool IncludeNeutral { get; init; } = true;
    public string[] AdditionalClans { get; init; } = Array.Empty<string>();
    public string[] ChosenExtraClans { get; init; } = Array.Empty<string>();
    public string[] AllowedPacks { get; init; }
    public int[] AllowedCardIds { get; init; }
    public int[] ExcludedCardIds { get; init; } = Array.Empty<int>();
    public Dictionary<int, int> RequiredCopies { get; init; } = new();
    public Dictionary<int, int>[] SeedDecks { get; init; } = Array.Empty<Dictionary<int, int>>();
    public int? DeckSize { get; init; }
    public PilotKind Pilot { get; init; } = PilotKind.Tactical;
    public double FaceBias { get; init; } = 1.0;
}
