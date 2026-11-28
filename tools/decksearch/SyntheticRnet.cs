using System;
using System.IO;
using System.Text;

namespace ShadowverseFan.DeckSearch;

/// <summary>
/// 生成一个格式合法、数值任意的合成 RNETv211 权重文件。
///
/// 存在的理由：--self-test 曾经硬编码去读 models/sv2_01_omega.rnet。
/// 那意味着「删掉过时旧权重」会让自检直接抛 FileNotFoundException，
/// 而「保留旧权重」则会拿历史版本的维度去跑当前代码的契约校验 ——
/// 自检的结论因此取决于磁盘上恰好躺着什么文件，而不是代码本身是否正确。
/// 这里按当前格式契约现场写出一个最小模型，让 --self-test 在任何干净仓库里都能独立通过。
/// 注意：这是**格式与加载路径**的测试，不是数值正确性测试；数值正确性由 --stage3-test 负责。
/// </summary>
internal static class SyntheticRnet
{
    private const string Magic = "RNETv211";

    /// <summary>按当前 RNETv211 契约写出一份合成权重，返回文件路径。</summary>
    internal static string Create(string path, int numCards, int[] cardIds, bool[] isToken, int[] clanIdx,
        int dModel = 32, int nHeads = 4, int nLayers = 1, int seed = 20260413)
    {
        int d = dModel;
        int fDim = Omega.OmegaEncoder.EntityFeatureDim;
        int aDim = Omega.OmegaEncoder.ActionFeatureDim;
        int sDim = fDim - Omega.OmegaEncoder.SlotFeatStart;

        var rng = new Random(seed);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);

        bw.Write(Encoding.ASCII.GetBytes(Magic));
        bw.Write(numCards);
        bw.Write(d);
        bw.Write(nHeads);
        bw.Write(nLayers);
        bw.Write(fDim);
        bw.Write(aDim);
        bw.Write(sDim);

        // 每卡 1 字节元数据：bit0..3 = clanIdx，bit7 = isToken
        for (int i = 0; i < numCards; i++)
        {
            int b = (clanIdx != null && i < clanIdx.Length ? clanIdx[i] : 0) & 0x0F;
            if (isToken != null && i < isToken.Length && isToken[i]) b |= 0x80;
            bw.Write((byte)b);
        }

        // 小随机数而非 0：全 0 会让 LayerNorm 的方差为 0，掩盖潜在的除零问题。
        void Vec(int len)
        {
            for (int i = 0; i < len; i++)
                bw.Write((float)((rng.NextDouble() - 0.5) * 0.2));
        }

        Vec(numCards * d);      // ast_only
        Vec(numCards * d);      // full_emb
        Vec(d * fDim); Vec(d);  // feat_proj
        Vec(8 * d);             // clan_emb

        for (int l = 0; l < nLayers; l++)
        {
            Vec(d); Vec(d);
            Vec(3 * d * d); Vec(3 * d);
            Vec(d * d); Vec(d);
            Vec(d); Vec(d);
            Vec(2 * d * d); Vec(2 * d);
            Vec(d * 2 * d); Vec(d);
        }
        Vec(d); Vec(d);         // final_ln

        Vec(d * d); Vec(d);
        Vec(d * d); Vec(d);
        Vec(d * d); Vec(d);
        Vec(d * aDim); Vec(d);
        Vec(16 * d);
        Vec((d / 2) * d); Vec(d / 2);
        Vec(d / 2); Vec(1);

        Vec(d * 2 * d); Vec(d);
        Vec(3 * d); Vec(3);

        Vec(d * numCards); Vec(d);
        Vec(d * 2 * d); Vec(d);
        Vec(numCards * d); Vec(numCards);
        Vec(d * sDim); Vec(d);

        Vec(numCards * d);      // 尾部纯 AST full_norm 表（v211 起为必需）

        bw.Flush();
        return path;
    }

    /// <summary>按卡池实际内容生成合成权重，卡片顺序与 OmegaEncoder 的排序一致（按 CardId 升序）。</summary>
    internal static string CreateForPool(string path, KernelV3.Packs.CardPoolRuntime pool,
        int dModel = 32, int nHeads = 4, int nLayers = 1, int seed = 20260413)
    {
        var cards = new System.Collections.Generic.List<KernelV3.Ast.CardDef>(pool.AllCards.Values);
        cards.Sort((x, y) => x.CardId.CompareTo(y.CardId));
        int n = cards.Count;
        var ids = new int[n];
        var isTok = new bool[n];
        var clan = new int[n];
        string[] canonical = Omega.OmegaEncoder.CanonicalClans;
        for (int i = 0; i < n; i++)
        {
            ids[i] = cards[i].CardId;
            isTok[i] = cards[i].IsToken;
            string clanName = cards[i].Clan.IsValid ? (cards[i].Clan.Name ?? "中立") : "中立";
            int ci = Array.FindIndex(canonical, x => string.Equals(x, clanName, StringComparison.OrdinalIgnoreCase));
            clan[i] = Math.Max(0, ci);
        }
        return Create(path, n, ids, isTok, clan, dModel, nHeads, nLayers, seed);
    }
}
