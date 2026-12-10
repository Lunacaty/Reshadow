using System;
using System.Collections.Generic;
using System.IO;
using ShadowverseFan.DeckSearch;
using ShadowverseFan.DeckSearch.Omega;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.Ui.Bridge;

/// <summary>单机对战的 AI 对手模式。</summary>
public enum OpponentAiMode
{
    /// <summary>Reshadow-Omega V4 神经网络（0 搜索，纯 C# NativeSIMD 毫秒级响应）。</summary>
    OmegaFast = 0,

    /// <summary>Reshadow-Omega V4 神经网络 + Gumbel 信念采样树搜索（N=8，困难模式）。</summary>
    OmegaSearch = 1,

    /// <summary>原版内置基础规则 AI（不加载神经网络）。</summary>
    BuiltInLegacy = 2,
}

/// <summary>
/// 游戏客户端专用的 Reshadow-Omega 原生 SIMD 推理管理器（零 Godot、零 Python 依赖）。
///
/// 职责：
///   · 按确定优先级定位 `.rnet` 与 `.astenc`（纯 C# 符号 AST 编码器伴随权重）；
///   · 对标准卡池直接加载预适配 `.rnet`；对玩家 DIY 新增/修改卡牌导致的动态卡池变化，
///     在独立发布包内 100% 纯 C# 离线实时运行 SymbolicAstEncoder + OrderedRuleEncoder 零样本适配；
///   · 按卡池签名进程内缓存 `NativeSimdInferencer`，相同卡池零重复计算；
///   · 权重缺失或不可用时优雅回退内置基础 AI，绝不阻塞玩家对局。
/// </summary>
public static class OmegaBattleAiProvider
{
    private static readonly object SyncRoot = new();
    private static readonly Dictionary<string, NativeSimdInferencer> FileInferencerCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, NativeSimdInferencer> DynamicPoolCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, NativeAstEncoder> AstEncoderCache = new(StringComparer.OrdinalIgnoreCase);

    public static string ModeDisplayName(OpponentAiMode mode) => mode switch
    {
        OpponentAiMode.OmegaFast => "Omega V6（极速·0搜索）",
        OpponentAiMode.OmegaSearch => "Omega V6（困难·树搜索 N=20）",
        OpponentAiMode.BuiltInLegacy => "内置基础 AI（原版）",
        _ => mode.ToString(),
    };

    /// <summary>按优先级定位默认 `.rnet` 权重路径；找不到返回 null。</summary>
    public static string ResolveDefaultRnetPath()
    {
        string explicitPath = Environment.GetEnvironmentVariable("RESHADOW_AI_RNET");
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        string root = ContentPaths.Root;
        string[] candidates =
        {
            Path.Combine(root, "data", "ai", "reshadow_omega_v4.rnet"),
            Path.Combine(root, ".omega-work", "kaggle-v4-recovery", "final", "stage5_gen3.rnet"),
            Path.Combine(root, ".omega-work", "sv2_01_omega.rnet"),
        };
        foreach (string path in candidates)
        {
            if (File.Exists(path)) return Path.GetFullPath(path);
        }
        return null;
    }

    private static string ResolveAstEncPath(string baseRnet)
    {
        if (string.IsNullOrEmpty(baseRnet)) return null;
        string sibling = Path.ChangeExtension(baseRnet, ".astenc");
        if (File.Exists(sibling)) return sibling;
        string dataDefault = Path.Combine(ContentPaths.Root, "data", "ai", "reshadow_omega_v4.astenc");
        return File.Exists(dataDefault) ? Path.GetFullPath(dataDefault) : null;
    }

    /// <summary>检查指定卡池是否可直接使用或纯 C# 实时零样本适配当前 V4 神经网络权重。</summary>
    public static bool IsPoolCompatible(CardPoolRuntime pool, out string detail)
    {
        detail = "";
        if (pool == null) { detail = "卡池为空"; return false; }
        string baseRnet = ResolveDefaultRnetPath();
        if (string.IsNullOrEmpty(baseRnet))
        {
            detail = "未找到 reshadow_omega_v4.rnet 权重文件";
            return false;
        }
        try
        {
            var encoder = new OmegaEncoder(pool);
            string direct = TryResolveReadyRnet(baseRnet, encoder);
            if (!string.IsNullOrEmpty(direct))
            {
                detail = Path.GetFileName(direct);
                return true;
            }
            if (!string.IsNullOrEmpty(ResolveAstEncPath(baseRnet)))
            {
                detail = "纯 C# 离线 AST 零样本实时适配就绪（支持 DIY 卡池）";
                return true;
            }
            if (CanAutoAdaptWithPython(baseRnet, out _))
            {
                detail = "首次开局将自动执行 AST 零样本适配并缓存";
                return true;
            }
            detail = $"当前卡池 {encoder.NumCards} 张卡，未找到预适配 .rnet 或 .astenc";
            return false;
        }
        catch (Exception ex)
        {
            detail = "权重检查失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 尝试为单机 AI 对手创建 Omega 神经网络智能体。
    /// 若模式为 BuiltInLegacy、权重缺失或初始化失败，返回 null 并说明回退原因。
    /// </summary>
    internal static ITacticalAgent TryCreateAgent(
        CardPoolRuntime pool,
        ConstructedDeck foeDeck,
        OpponentAiMode mode,
        out string activeLabel)
    {
        if (mode == OpponentAiMode.BuiltInLegacy)
        {
            activeLabel = ModeDisplayName(OpponentAiMode.BuiltInLegacy);
            return null;
        }

        string baseRnet = ResolveDefaultRnetPath();
        if (string.IsNullOrEmpty(baseRnet))
        {
            activeLabel = "内置基础 AI（未找到 .rnet 权重）";
            return null;
        }

        try
        {
            var encoder = new OmegaEncoder(pool);
            var inferencer = ResolveOrAdaptInferencer(baseRnet, encoder);
            if (inferencer == null)
            {
                activeLabel = $"内置基础 AI（当前卡池 {encoder.NumCards} 张卡无可用适配权重）";
                return null;
            }

            bool useSearch = mode == OpponentAiMode.OmegaSearch;
            ITacticalAgent pilot = useSearch
                ? new OmegaHistoryPilot(
                    encoder: encoder,
                    inferencer: inferencer,
                    simulationBudget: 20,
                    leafBatchSize: 8,
                    maxSearchDepth: 16,
                    maxSearchTurns: 1,
                    enableEnemyResponse: true,
                    useAutoregressiveChoice: false,
                    pool: pool,
                    exactLethalNodeLimit: 64,
                    fastLeafEval: true,
                    maxSearchMs: 1800)
                : new GumbelSearchPilot(
                    pool: pool,
                    encoder: encoder,
                    inferencer: inferencer,
                    ownDeck: foeDeck,
                    simulationBudget: 0,
                    maxSampledActions: 8,
                    addGumbelNoise: false,
                    enableExactLethalVerifier: false,
                    searchChoiceBranches: false);

            activeLabel = ModeDisplayName(mode);
            return pilot;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[OmegaAI] 加载失败，回退内置 AI：" + ex.Message);
            activeLabel = "内置基础 AI（权重初始化异常）";
            return null;
        }
    }

    private static NativeSimdInferencer ResolveOrAdaptInferencer(string baseRnet, OmegaEncoder encoder)
    {
        string poolSig = ManagedCudaInferencer.ComputePoolSignature(encoder, null, encoder.NumCards);
        string cacheKey = $"{baseRnet}|{poolSig}";
        lock (SyncRoot)
        {
            if (DynamicPoolCache.TryGetValue(cacheKey, out var cachedDyn))
                return cachedDyn;
        }

        // 1. 若已有精确匹配或预适配好的 .rnet，直接零开销加载
        string ready = TryResolveReadyRnet(baseRnet, encoder);
        if (!string.IsNullOrEmpty(ready))
        {
            var loaded = LoadCachedFileInferencer(ready);
            lock (SyncRoot) DynamicPoolCache[cacheKey] = loaded;
            return loaded;
        }

        // 2. 彻底方案：纯 C# 零 Python 实时运行 SymbolicAstEncoder + OrderedRuleEncoder 适配动态/DIY卡池
        string astEncPath = ResolveAstEncPath(baseRnet);
        if (!string.IsNullOrEmpty(astEncPath))
        {
            var baseInf = LoadCachedFileInferencer(baseRnet);
            var astEnc = LoadCachedAstEncoder(astEncPath);
            var adapted = astEnc.AdaptInferencer(baseInf, encoder);
            lock (SyncRoot) DynamicPoolCache[cacheKey] = adapted;
            return adapted;
        }

        // 3. 开发仓库兜底：若无 .astenc 则尝试调用 Python 适配
        if (CanAutoAdaptWithPython(baseRnet, out string repoRoot))
        {
            string baseCkpt = Path.ChangeExtension(baseRnet, ".pt");
            string aiDir = Path.GetDirectoryName(baseRnet)!;
            string astPath = Path.Combine(aiDir, $"adapted_{poolSig}_ast.json");
            if (!File.Exists(astPath))
                encoder.SaveAstBankJson(astPath);

            var (_, adaptedRnet, _) = ManagedCudaInferencer.EnsurePoolCompatibleWeightsEx(
                repoRoot, astPath, baseCkpt, baseRnet, encoder.NumCards, encoder);
            var loaded = LoadCachedFileInferencer(adaptedRnet);
            lock (SyncRoot) DynamicPoolCache[cacheKey] = loaded;
            return loaded;
        }

        return null;
    }

    private static string TryResolveReadyRnet(string baseRnet, OmegaEncoder encoder)
    {
        string baseCkpt = Path.ChangeExtension(baseRnet, ".pt");
        if (ManagedCudaInferencer.IsValidCurrentRnet(baseRnet, encoder.NumCards)
            && ManagedCudaInferencer.IsExactBaseCardOrder(baseCkpt, baseRnet, encoder))
        {
            return baseRnet;
        }

        string dir = Path.GetDirectoryName(baseRnet) ?? "";
        string poolSig = ManagedCudaInferencer.ComputePoolSignature(encoder, null, encoder.NumCards);
        string adaptedRnet = Path.Combine(dir, $"adapted_{poolSig}.rnet");
        if (File.Exists(adaptedRnet) && ManagedCudaInferencer.IsValidCurrentRnet(adaptedRnet, encoder.NumCards))
        {
            if (!File.Exists(baseCkpt) || File.GetLastWriteTimeUtc(adaptedRnet) >= File.GetLastWriteTimeUtc(baseCkpt))
                return adaptedRnet;
        }
        return null;
    }

    private static bool CanAutoAdaptWithPython(string baseRnet, out string repoRoot)
    {
        repoRoot = null;
        string baseCkpt = Path.ChangeExtension(baseRnet, ".pt");
        if (!File.Exists(baseCkpt)) return false;

        string candidateRepo = Directory.GetParent(ContentPaths.Root)?.FullName;
        if (!string.IsNullOrEmpty(candidateRepo)
            && File.Exists(Path.Combine(candidateRepo, "tools", "reshadow_omega", "omega_core.py")))
        {
            repoRoot = candidateRepo;
            return true;
        }
        return false;
    }

    private static NativeSimdInferencer LoadCachedFileInferencer(string rnetPath)
    {
        lock (SyncRoot)
        {
            if (FileInferencerCache.TryGetValue(rnetPath, out var existing))
                return existing;
            var loaded = new NativeSimdInferencer(rnetPath);
            FileInferencerCache[rnetPath] = loaded;
            return loaded;
        }
    }

    private static NativeAstEncoder LoadCachedAstEncoder(string astEncPath)
    {
        lock (SyncRoot)
        {
            if (AstEncoderCache.TryGetValue(astEncPath, out var existing))
                return existing;
            var loaded = new NativeAstEncoder(astEncPath);
            AstEncoderCache[astEncPath] = loaded;
            return loaded;
        }
    }
}
