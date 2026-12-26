using System;
using System.IO;
using ShadowverseFan.DeckSearch;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.Ui.Bridge;

/// <summary>单机对战的 AI 对手模式。</summary>
public enum OpponentAiMode
{
    /// <summary>原版内置基础规则 AI（不加载神经网络）。</summary>
    BuiltInLegacy = 2,

    /// <summary>Reshadow V10 u800 纯神经网络（2.78M，0 搜索，全 14 卡组 + AST 零样本泛化）。</summary>
    V10PureNeural = 3,

    /// <summary>Reshadow V10 u800 纯神经 + 确定性必杀求解器接管。</summary>
    V10LethalAssist = 4,
}

/// <summary>
/// 游戏客户端 AI 推理入口（V10 u800 纯神经 / +必杀求解 / 内置基础 AI）。
/// 权重缺失或不可用时优雅回退内置基础 AI，绝不阻塞玩家对局。
/// </summary>
public static class OmegaBattleAiProvider
{
    public static string ModeDisplayName(OpponentAiMode mode) => mode switch
    {
        OpponentAiMode.V10PureNeural => "V10 u800（纯神经·0搜索）",
        OpponentAiMode.V10LethalAssist => "V10 u800（+必杀求解）",
        OpponentAiMode.BuiltInLegacy => "内置基础 AI（原版）",
        _ => mode.ToString(),
    };

    /// <summary>
    /// 尝试为单机 AI 对手创建 V10 神经网络智能体。
    /// 若模式为 BuiltInLegacy、权重缺失或初始化失败，返回 null 并说明回退原因。
    /// </summary>
    internal static ITacticalAgent TryCreateAgent(
        CardPoolRuntime pool,
        ConstructedDeck foeDeck,
        OpponentAiMode mode,
        out string activeLabel,
        ConstructedDeck myDeck = null,
        ShadowverseFan.KernelV3.Battle.MatchRunner runner = null)
    {
        if (mode == OpponentAiMode.BuiltInLegacy)
        {
            activeLabel = ModeDisplayName(OpponentAiMode.BuiltInLegacy);
            return null;
        }

        string ckpt = V10BattleAgent.ResolveDefaultCheckpointPath();
        if (string.IsNullOrEmpty(ckpt))
        {
            BattleSessionController.LogAiDiag($"[V10AI] 未找到权重文件 (ContentPaths.Root={ContentPaths.Root})，回退内置基础 AI");
            activeLabel = "内置基础 AI（未找到 V10 u800 权重）";
            return null;
        }
        try
        {
            var v10 = new V10BattleAgent(
                pool,
                foeDeck,
                ckpt,
                enableLethalAssist: mode == OpponentAiMode.V10LethalAssist,
                myDeck: myDeck,
                runner: runner);
            activeLabel = ModeDisplayName(mode);
            BattleSessionController.LogAiDiag($"[V10AI] 已激活 {activeLabel} (ckpt={Path.GetFileName(ckpt)})");
            return v10;
        }
        catch (Exception ex)
        {
            BattleSessionController.LogAiDiag("[V10AI] 加载失败，回退内置 AI：" + ex);
            activeLabel = "内置基础 AI（V10 初始化异常）";
            return null;
        }
    }
}
