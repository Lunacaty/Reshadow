using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ShadowverseFan.DeckSearch.Omega;

namespace ShadowverseFan.Ui.Bridge;

/// <summary>
/// 纯 C# 零 Python 符号 AST 编码器（读取 ASTENC01 伴随权重文件）。
/// 与 PyTorch SymbolicAstEncoder + OrderedRuleEncoder 逐算子等价（FP32 误差 &lt; 1e-4），
/// 使独立发布包在玩家 DIY 新增/修改卡牌时可 100% 离线实时重算全卡池嵌入并零样本推理。
/// </summary>
internal sealed class NativeAstEncoder
{
    public int ModelDim { get; }
    public int AstHeads { get; }
    public int NumLayers { get; }
    public int FfnDim { get; }
    public int VocabSize { get; }
    public int BaseNumCards { get; }
    public bool UseDeepTreeBias { get; }
    public bool UseMetaRoot { get; }
    public bool UseMetaRootOutput { get; }
    public bool HasRelPosBias { get; }
    public bool HasOrdered { get; }
    public bool ExplicitParents { get; }
    public float DefaultBelBias { get; }

    private readonly Dictionary<string, int> _baseTokenVocab;
    private readonly Dictionary<int, int> _baseCardIdToIdx;

    private readonly float[] _tokEmb;           // [VocabSize, D]
    private readonly float[] _depthEmb;         // [16, D]
    private readonly float[] _valProjW, _valProjB;   // [D, 2], [D]
    private readonly float[] _metaProjW, _metaProjB; // [D, 17], [D]
    private readonly float _treeGate;
    private readonly float[] _treeRelDepthBias; // [31, H]
    private readonly float[] _treeEdgeBias;     // [5, H]
    private readonly float[] _treeRelPosBias;   // [33, H] or null
    private readonly float[] _treeNormW, _treeNormB; // [D]
    private readonly float[] _treeQkvW, _treeQkvB;   // [3D, D], [3D]
    private readonly float[] _treeOutW, _treeOutB;   // [D, D], [D]

    private sealed class AstLayerWeights
    {
        public float[] Norm1W, Norm1B;
        public float[] InProjW, InProjB;   // [3D, D], [3D]
        public float[] OutProjW, OutProjB; // [D, D], [D]
        public float[] Norm2W, Norm2B;
        public float[] Lin1W, Lin1B;       // [Ffn, D], [Ffn]
        public float[] Lin2W, Lin2B;       // [D, Ffn], [D]
    }

    private readonly AstLayerWeights[] _layers;
    private readonly float[] _poolQueries;      // [4, D]
    private readonly float[] _poolProjW, _poolProjB; // [D, 4D], [D]
    private readonly float[] _astNormW, _astNormB;   // [D]
    private readonly float[] _fullNormW, _fullNormB; // [D]
    private readonly float[] _idResidual;       // [BaseNumCards, D]

    private readonly float[] _ordEmb;           // [4096, 48]
    private readonly float[] _ordConvW, _ordConvB;   // [48, 48, 5], [48]
    private readonly float[] _ordProjW;         // [D, 96]

    private static readonly Regex OrderedWordRegex = new(@"[^\S\n]+|\n|\w+|[^\w\s]", RegexOptions.Compiled);

    public NativeAstEncoder(string astEncPath)
    {
        using var fs = File.OpenRead(astEncPath);
        using var br = new BinaryReader(fs, Encoding.UTF8);
        string magic = new string(br.ReadChars(8));
        if (magic != "ASTENC01")
            throw new InvalidDataException($"不支持的 ASTENC 文件头：{magic}");

        ModelDim = br.ReadInt32();
        AstHeads = br.ReadInt32();
        NumLayers = br.ReadInt32();
        FfnDim = br.ReadInt32();
        VocabSize = br.ReadInt32();
        BaseNumCards = br.ReadInt32();
        int flags = br.ReadInt32();
        DefaultBelBias = br.ReadSingle();

        UseDeepTreeBias = (flags & 1) != 0;
        UseMetaRoot = (flags & 2) != 0;
        UseMetaRootOutput = (flags & 4) != 0;
        HasRelPosBias = (flags & 8) != 0;
        HasOrdered = (flags & 16) != 0;
        ExplicitParents = (flags & 32) != 0;

        int vocabCount = br.ReadInt32();
        _baseTokenVocab = new Dictionary<string, int>(vocabCount, StringComparer.Ordinal);
        for (int i = 0; i < vocabCount; i++)
        {
            int len = br.ReadInt32();
            int tid = br.ReadInt32();
            string name = Encoding.UTF8.GetString(br.ReadBytes(len));
            _baseTokenVocab[name] = tid;
        }

        _baseCardIdToIdx = new Dictionary<int, int>(BaseNumCards);
        for (int i = 0; i < BaseNumCards; i++)
            _baseCardIdToIdx[br.ReadInt32()] = i;

        float[] ReadVec(int count)
        {
            var raw = br.ReadBytes(count * 4);
            if (raw.Length != count * 4) throw new EndOfStreamException("ASTENC 文件截断。");
            var arr = new float[count];
            Buffer.BlockCopy(raw, 0, arr, 0, raw.Length);
            return arr;
        }

        int d = ModelDim;
        _tokEmb = ReadVec(VocabSize * d);
        _depthEmb = ReadVec(16 * d);
        _valProjW = ReadVec(d * 2); _valProjB = ReadVec(d);
        _metaProjW = ReadVec(d * 17); _metaProjB = ReadVec(d);
        _treeGate = br.ReadSingle();
        _treeRelDepthBias = ReadVec(31 * AstHeads);
        _treeEdgeBias = ReadVec(5 * AstHeads);
        if (HasRelPosBias) _treeRelPosBias = ReadVec(33 * AstHeads);
        _treeNormW = ReadVec(d); _treeNormB = ReadVec(d);
        _treeQkvW = ReadVec(3 * d * d); _treeQkvB = ReadVec(3 * d);
        _treeOutW = ReadVec(d * d); _treeOutB = ReadVec(d);

        _layers = new AstLayerWeights[NumLayers];
        for (int l = 0; l < NumLayers; l++)
        {
            _layers[l] = new AstLayerWeights
            {
                Norm1W = ReadVec(d), Norm1B = ReadVec(d),
                InProjW = ReadVec(3 * d * d), InProjB = ReadVec(3 * d),
                OutProjW = ReadVec(d * d), OutProjB = ReadVec(d),
                Norm2W = ReadVec(d), Norm2B = ReadVec(d),
                Lin1W = ReadVec(FfnDim * d), Lin1B = ReadVec(FfnDim),
                Lin2W = ReadVec(d * FfnDim), Lin2B = ReadVec(d),
            };
        }

        _poolQueries = ReadVec(4 * d);
        _poolProjW = ReadVec(d * 4 * d); _poolProjB = ReadVec(d);
        _astNormW = ReadVec(d); _astNormB = ReadVec(d);
        _fullNormW = ReadVec(d); _fullNormB = ReadVec(d);
        _idResidual = ReadVec(BaseNumCards * d);

        if (HasOrdered)
        {
            _ordEmb = ReadVec(4096 * 48);
            _ordConvW = ReadVec(48 * 48 * 5);
            _ordConvB = ReadVec(48);
            _ordProjW = ReadVec(d * 96);
        }
    }

    public NativeSimdInferencer AdaptInferencer(NativeSimdInferencer baseModel, OmegaEncoder targetEncoder)
    {
        var bank = targetEncoder.BuildAstBank();
        var cards = bank.Cards;
        int n = cards.Length;
        int d = ModelDim;

        // Map target token IDs -> base token IDs (unknown -> UNK = 1, PAD = 0)
        int maxTargetTid = bank.TokenVocab.Count > 0 ? bank.TokenVocab.Values.Max() : 1;
        var tidMap = new int[maxTargetTid + 2];
        Array.Fill(tidMap, VocabSize > 1 ? 1 : 0);
        tidMap[0] = 0;
        foreach (var kv in bank.TokenVocab)
        {
            if (kv.Value >= 0 && kv.Value < tidMap.Length &&
                _baseTokenVocab.TryGetValue(kv.Key, out int oldTid) &&
                oldTid >= 0 && oldTid < VocabSize)
            {
                tidMap[kv.Value] = oldTid;
            }
        }

        // Threat token IDs (matching omega_core.py lines 612-616)
        var threatIds = new HashSet<int>();
        foreach (var kv in bank.TokenVocab)
        {
            string lk = kv.Key.ToLowerInvariant();
            if (lk is "kw_storm" or "act_kw_grant_storm"
                || lk.StartsWith("act_damage_opponent_", StringComparison.Ordinal)
                || lk.StartsWith("act_damage_any_all", StringComparison.Ordinal)
                || lk.StartsWith("act_move_banished_", StringComparison.Ordinal)
                || (lk.StartsWith("act_move_", StringComparison.Ordinal) && lk.EndsWith("_true", StringComparison.Ordinal)))
            {
                threatIds.Add(kv.Value);
            }
        }

        var newCardClan = new byte[n];
        var newCardIsToken = new bool[n];
        var newAstOnly = new float[n * d];
        var newPureAstFullNorm = new float[n * d];
        var newFullEmb = new float[n * d];
        var oldIdxForNewCard = new int[n];
        var newCardThreat = new float[n];

        Parallel.For(0, n, i =>
        {
            var card = cards[i];
            newCardClan[i] = (byte)Math.Clamp(card.ClanIdx, 0, 7);
            newCardIsToken[i] = card.IsToken;
            int oldIdx = _baseCardIdToIdx.TryGetValue(card.CardId, out int found) ? found : -1;
            oldIdxForNewCard[i] = oldIdx;
            if (card.Tokens != null)
            {
                foreach (var tk in card.Tokens)
                {
                    if (threatIds.Contains(tk.TypeId)) { newCardThreat[i] = 1f; break; }
                }
            }

            EncodeSingleCard(card, tidMap, oldIdx,
                newAstOnly.AsSpan(i * d, d),
                newPureAstFullNorm.AsSpan(i * d, d),
                newFullEmb.AsSpan(i * d, d));
        });

        string sig = ManagedCudaInferencer.ComputePoolSignature(targetEncoder, null, n);
        string fp = $"{baseModel.WeightFingerprint[..Math.Min(16, baseModel.WeightFingerprint.Length)]}-csast-{sig}";
        return baseModel.CreateAdaptedForPool(
            n, newCardClan, newCardIsToken,
            newAstOnly, newPureAstFullNorm, newFullEmb,
            oldIdxForNewCard, DefaultBelBias, newCardThreat, fp);
    }

    private void EncodeSingleCard(
        ExportedCardEntry card,
        int[] tidMap,
        int oldCardIdx,
        Span<float> outAstOnly,
        Span<float> outPureAstFullNorm,
        Span<float> outFullEmb)
    {
        int d = ModelDim;
        int heads = AstHeads;
        int hd = d / heads;

        // 1. Metadata projection (17-dim)
        Span<float> meta = stackalloc float[17];
        meta[Math.Clamp(card.ClanIdx, 0, 7)] = 1f;
        meta[8 + Math.Clamp(card.KindIdx, 0, 4)] = 1f;
        meta[13] = card.BaseCost / 10f;
        meta[14] = card.BaseAtk / 10f;
        meta[15] = card.BaseLife / 10f;
        meta[16] = card.IsToken ? 1f : 0f;

        var semantic = new float[d];
        LinearVec(meta, _metaProjW, _metaProjB, semantic, 17, d);

        var tokens = card.Tokens ?? Array.Empty<ExportedAstToken>();
        int tLen = tokens.Length;
        bool hasTokens = tLen > 0;
        int effT = hasTokens ? tLen : 1;

        // 2. Build token embeddings h [effT, d] + tree biases
        var h = new float[effT * d];
        var parents = new int[effT];
        var depths = new int[effT];
        var treeBias = new float[heads * effT * effT]; // [head, i, j]

        if (hasTokens)
        {
            var lastAtDepth = new Dictionary<int, int>();
            Span<float> nv = stackalloc float[2];
            var vp = new float[d];
            for (int t = 0; t < tLen; t++)
            {
                var tk = tokens[t];
                int mappedTid = tk.TypeId >= 0 && tk.TypeId < tidMap.Length ? tidMap[tk.TypeId] : (VocabSize > 1 ? 1 : 0);
                int depClamp = Math.Clamp(tk.Depth, 0, 15);
                int rawDepth = ExplicitParents ? tk.Depth : depClamp;
                int parent = ExplicitParents
                    ? tk.ParentIdx
                    : (lastAtDepth.TryGetValue(rawDepth - 1, out int lp) ? lp : -1);
                if (parent == t && (rawDepth == 0 || t == 0)) parent = -1;
                if (parent < -1 || parent >= t) parent = lastAtDepth.TryGetValue(rawDepth - 1, out int fallbackP) ? fallbackP : -1;
                parents[t] = parent;
                depths[t] = rawDepth;
                lastAtDepth[rawDepth] = t;

                float vRaw = tk.Value;
                nv[0] = vRaw != 0f ? MathF.CopySign(MathF.Log(1f + MathF.Abs(vRaw)), vRaw) / 3.5f : 0f;
                nv[1] = vRaw != 0f ? 1f : 0f;
                LinearVec(nv, _valProjW, _valProjB, vp, 2, d);

                int tokOff = mappedTid * d;
                int depOff = depClamp * d;
                int hOff = t * d;
                for (int k = 0; k < d; k++)
                    h[hOff + k] = _tokEmb[tokOff + k] + _depthEmb[depOff + k] + vp[k];
            }

            // Compute directed tree edge + rel depth bias
            for (int i = 0; i < tLen; i++)
            {
                for (int j = 0; j < tLen; j++)
                {
                    int edge = 0;
                    if (parents[j] == i) edge = 1;
                    else if (parents[i] == j) edge = 2;
                    else if (parents[i] == parents[j] && j < i) edge = 3;
                    else if (parents[i] == parents[j] && j > i) edge = 4;

                    int rd = Math.Clamp(depths[i] - depths[j] + 15, 0, 30);
                    for (int hdIdx = 0; hdIdx < heads; hdIdx++)
                    {
                        treeBias[(hdIdx * tLen + i) * tLen + j] =
                            _treeRelDepthBias[rd * heads + hdIdx] + _treeEdgeBias[edge * heads + hdIdx];
                    }
                }
            }

            // Tree-Aware Structural Attention residual
            var normH = new float[tLen * d];
            for (int t = 0; t < tLen; t++)
                LayerNormVec(h.AsSpan(t * d, d), _treeNormW, _treeNormB, normH.AsSpan(t * d, d));

            var treeCtx = MultiHeadAttn(normH, tLen, d, heads, _treeQkvW, _treeQkvB, treeBias, padLast: false);
            var treeOut = new float[d];
            for (int t = 0; t < tLen; t++)
            {
                LinearVec(treeCtx.AsSpan(t * d, d), _treeOutW, _treeOutB, treeOut, d, d);
                int off = t * d;
                for (int k = 0; k < d; k++) h[off + k] += _treeGate * treeOut[k];
            }
        }

        // 3. 2-layer AST TransformerEncoder (with meta_root prepended when UseMetaRoot)
        int seqLen = UseMetaRoot ? (1 + effT) : effT;
        var seq = new float[seqLen * d];
        if (UseMetaRoot)
        {
            Array.Copy(semantic, 0, seq, 0, d);
            Array.Copy(h, 0, seq, d, effT * d);
        }
        else
        {
            Array.Copy(h, 0, seq, 0, effT * d);
        }

        var deepBias = new float[heads * seqLen * seqLen];
        if (hasTokens)
        {
            int off0 = UseMetaRoot ? 1 : 0;
            for (int hdIdx = 0; hdIdx < heads; hdIdx++)
            {
                for (int i = 0; i < effT; i++)
                {
                    for (int j = 0; j < effT; j++)
                    {
                        float b = 0f;
                        if (UseDeepTreeBias)
                            b += treeBias[(hdIdx * effT + i) * effT + j];
                        if (HasRelPosBias && _treeRelPosBias != null)
                        {
                            int dist = Math.Clamp(i - j, -16, 16) + 16;
                            b += _treeRelPosBias[dist * heads + hdIdx];
                        }
                        deepBias[(hdIdx * seqLen + (i + off0)) * seqLen + (j + off0)] = b;
                    }
                }
            }
        }
        else if (UseMetaRoot)
        {
            // Tokenless card: mask padded slot 1 in all attention columns
            for (int hdIdx = 0; hdIdx < heads; hdIdx++)
                for (int i = 0; i < seqLen; i++)
                    deepBias[(hdIdx * seqLen + i) * seqLen + 1] = -1e9f;
        }

        for (int l = 0; l < NumLayers; l++)
        {
            var lw = _layers[l];
            // Pre-LN Self-Attention
            var ln1 = new float[seqLen * d];
            for (int s = 0; s < seqLen; s++)
                LayerNormVec(seq.AsSpan(s * d, d), lw.Norm1W, lw.Norm1B, ln1.AsSpan(s * d, d));

            var attnCtx = MultiHeadAttn(ln1, seqLen, d, heads, lw.InProjW, lw.InProjB, deepBias, padLast: false);
            var outProj = new float[d];
            for (int s = 0; s < seqLen; s++)
            {
                LinearVec(attnCtx.AsSpan(s * d, d), lw.OutProjW, lw.OutProjB, outProj, d, d);
                int off = s * d;
                for (int k = 0; k < d; k++) seq[off + k] += outProj[k];
            }

            // Pre-LN FFN (GELU)
            var ln2 = new float[d];
            var f1 = new float[FfnDim];
            var f2 = new float[d];
            for (int s = 0; s < seqLen; s++)
            {
                LayerNormVec(seq.AsSpan(s * d, d), lw.Norm2W, lw.Norm2B, ln2);
                LinearVec(ln2, lw.Lin1W, lw.Lin1B, f1, d, FfnDim);
                for (int k = 0; k < FfnDim; k++) f1[k] = Gelu(f1[k]);
                LinearVec(f1, lw.Lin2W, lw.Lin2B, f2, FfnDim, d);
                int off = s * d;
                for (int k = 0; k < d; k++) seq[off + k] += f2[k];
            }
        }

        if (UseMetaRoot && UseMetaRootOutput)
            Array.Copy(seq, 0, semantic, 0, d);

        // 4. 4-Query Attention Pooling over token outputs
        var pooled4 = new float[4 * d];
        if (hasTokens)
        {
            int tokStart = UseMetaRoot ? 1 : 0;
            float invSqrtD = 1f / MathF.Sqrt(d);
            var weights = new float[effT];
            for (int q = 0; q < 4; q++)
            {
                int qOff = q * d;
                float maxS = float.NegativeInfinity;
                for (int t = 0; t < effT; t++)
                {
                    int sOff = (tokStart + t) * d;
                    float dot = 0f;
                    for (int k = 0; k < d; k++) dot += _poolQueries[qOff + k] * seq[sOff + k];
                    float sc = dot * invSqrtD;
                    weights[t] = sc;
                    if (sc > maxS) maxS = sc;
                }
                float sumE = 0f;
                for (int t = 0; t < effT; t++) { weights[t] = MathF.Exp(weights[t] - maxS); sumE += weights[t]; }
                float invSum = 1f / sumE;
                for (int t = 0; t < effT; t++)
                {
                    float w = weights[t] * invSum;
                    int sOff = (tokStart + t) * d;
                    for (int k = 0; k < d; k++) pooled4[qOff + k] += w * seq[sOff + k];
                }
            }
        }
        var rules = new float[d];
        LinearVec(pooled4, _poolProjW, _poolProjB, rules, 4 * d, d);
        for (int k = 0; k < d; k++) semantic[k] += rules[k];

        // 5. OrderedRuleEncoder (Conv1d(48,48,5,pad=2) + GELU + mean/pos-weighted pool + Linear(96->D))
        if (HasOrdered && _ordEmb != null && !string.IsNullOrEmpty(card.OrderedRules))
        {
            var matches = OrderedWordRegex.Matches(card.OrderedRules);
            int wLen = matches.Count;
            if (wLen > 0)
            {
                var wordIds = new int[wLen];
                for (int w = 0; w < wLen; w++)
                    wordIds[w] = 1 + (int)(Blake2s32(Encoding.UTF8.GetBytes(matches[w].Value)) % 4095u);

                var mean48 = new float[48];
                var ord48 = new float[48];
                float invLen = 1f / wLen;
                for (int pos = 0; pos < wLen; pos++)
                {
                    float posRatio = (pos + 1f) * invLen;
                    for (int oc = 0; oc < 48; oc++)
                    {
                        float acc = _ordConvB[oc];
                        int ocBase = oc * 48 * 5;
                        for (int kIdx = 0; kIdx < 5; kIdx++)
                        {
                            int srcPos = pos + kIdx - 2;
                            if (srcPos < 0 || srcPos >= wLen) continue;
                            int embOff = wordIds[srcPos] * 48;
                            for (int ic = 0; ic < 48; ic++)
                                acc += _ordConvW[ocBase + ic * 5 + kIdx] * _ordEmb[embOff + ic];
                        }
                        float act = Gelu(acc);
                        mean48[oc] += act * invLen;
                        ord48[oc] += act * posRatio * invLen;
                    }
                }
                Span<float> cat96 = stackalloc float[96];
                mean48.CopyTo(cat96.Slice(0, 48));
                ord48.CopyTo(cat96.Slice(48, 48));
                for (int row = 0; row < d; row++)
                {
                    int wOff = row * 96;
                    float sum = 0f;
                    for (int k = 0; k < 96; k++) sum += _ordProjW[wOff + k] * cat96[k];
                    semantic[row] += sum;
                }
            }
        }

        // 6. ast_norm -> pure_ast_full_norm & full_emb (+ id_residual for known base cards)
        LayerNormVec(semantic, _astNormW, _astNormB, outAstOnly);
        LayerNormVec(outAstOnly, _fullNormW, _fullNormB, outPureAstFullNorm);
        if (oldCardIdx >= 0 && oldCardIdx < BaseNumCards)
        {
            var combined = new float[d];
            int resOff = oldCardIdx * d;
            for (int k = 0; k < d; k++) combined[k] = outAstOnly[k] + _idResidual[resOff + k];
            LayerNormVec(combined, _fullNormW, _fullNormB, outFullEmb);
        }
        else
        {
            outPureAstFullNorm.CopyTo(outFullEmb);
        }
    }

    private static float[] MultiHeadAttn(
        float[] x, int len, int d, int heads,
        float[] qkvW, float[] qkvB, float[] bias, bool padLast)
    {
        int hd = d / heads;
        float scale = 1f / MathF.Sqrt(hd);
        var qkv = new float[len * 3 * d];
        for (int i = 0; i < len; i++)
            LinearVec(x.AsSpan(i * d, d), qkvW, qkvB, qkv.AsSpan(i * 3 * d, 3 * d), d, 3 * d);

        var outBuf = new float[len * d];
        var scores = new float[len];
        for (int h = 0; h < heads; h++)
        {
            int hOff = h * hd;
            for (int i = 0; i < len; i++)
            {
                int qOff = i * 3 * d + hOff;
                float maxS = float.NegativeInfinity;
                for (int j = 0; j < len; j++)
                {
                    int kOff = j * 3 * d + d + hOff;
                    float dot = 0f;
                    for (int k = 0; k < hd; k++) dot += qkv[qOff + k] * qkv[kOff + k];
                    float sc = dot * scale + bias[(h * len + i) * len + j];
                    if (padLast && j == len - 1) sc = -1e9f;
                    scores[j] = sc;
                    if (sc > maxS) maxS = sc;
                }
                float sumE = 0f;
                for (int j = 0; j < len; j++) { scores[j] = MathF.Exp(scores[j] - maxS); sumE += scores[j]; }
                float invSum = 1f / sumE;
                int oOff = i * d + hOff;
                for (int j = 0; j < len; j++)
                {
                    float w = scores[j] * invSum;
                    int vOff = j * 3 * d + 2 * d + hOff;
                    for (int k = 0; k < hd; k++) outBuf[oOff + k] += w * qkv[vOff + k];
                }
            }
        }
        return outBuf;
    }

    private static void LinearVec(ReadOnlySpan<float> input, float[] w, float[] b, Span<float> output, int inDim, int outDim)
    {
        for (int o = 0; o < outDim; o++)
        {
            int wOff = o * inDim;
            float sum = b[o];
            for (int i = 0; i < inDim; i++) sum += w[wOff + i] * input[i];
            output[o] = sum;
        }
    }

    private static void LayerNormVec(ReadOnlySpan<float> input, float[] gamma, float[] beta, Span<float> output)
    {
        int d = input.Length;
        float mean = 0f;
        for (int i = 0; i < d; i++) mean += input[i];
        mean /= d;
        float varSum = 0f;
        for (int i = 0; i < d; i++) { float diff = input[i] - mean; varSum += diff * diff; }
        float invStd = 1f / MathF.Sqrt(varSum / d + 1e-5f);
        for (int i = 0; i < d; i++) output[i] = (input[i] - mean) * invStd * gamma[i] + beta[i];
    }

    private static float Gelu(float x)
        => 0.5f * x * (1f + Erf(x * 0.7071067811865475f));

    private static float Erf(float x)
    {
        // Abramowitz & Stegun 7.1.26 (max error < 1.5e-7)
        float sign = x < 0f ? -1f : 1f;
        float ax = MathF.Abs(x);
        float t = 1f / (1f + 0.3275911f * ax);
        float y = 1f - (((((1.061405429f * t - 1.453152027f) * t) + 1.421413741f) * t - 0.284496736f) * t + 0.254829592f) * t * MathF.Exp(-ax * ax);
        return sign * y;
    }

    // RFC 7693 BLAKE2s with 4-byte digest (exact match to Python hashlib.blake2s(data, digest_size=4))
    private static readonly uint[] Blake2sIv =
    {
        0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
        0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u,
    };

    private static readonly byte[,] Blake2sSigma =
    {
        { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
        { 14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3 },
        { 11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4 },
        { 7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8 },
        { 9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13 },
        { 2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9 },
        { 12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11 },
        { 13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10 },
        { 6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5 },
        { 10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0 },
    };

    internal static uint Blake2s32(ReadOnlySpan<byte> data)
    {
        Span<uint> h = stackalloc uint[8];
        for (int i = 0; i < 8; i++) h[i] = Blake2sIv[i];
        h[0] ^= 0x01010004u; // fanout=1, depth=1, digest_len=4

        Span<uint> m = stackalloc uint[16];
        Span<uint> v = stackalloc uint[16];
        int offset = 0;
        uint t0 = 0, t1 = 0;

        if (data.Length == 0)
        {
            Blake2sCompress(h, m, v, ref t0, ref t1, ReadOnlySpan<byte>.Empty, 0, true);
        }
        else
        {
            while (offset + 64 < data.Length)
            {
                Blake2sCompress(h, m, v, ref t0, ref t1, data.Slice(offset, 64), 64, false);
                offset += 64;
            }
            Blake2sCompress(h, m, v, ref t0, ref t1, data.Slice(offset), data.Length - offset, true);
        }
        return h[0];
    }

    private static void Blake2sCompress(
        Span<uint> h, Span<uint> m, Span<uint> v,
        ref uint t0, ref uint t1,
        ReadOnlySpan<byte> block, int blockLen, bool last)
    {
        t0 += (uint)blockLen;
        if (t0 < (uint)blockLen) t1++;
        m.Clear();
        for (int i = 0; i < blockLen; i++)
            m[i >> 2] |= (uint)block[i] << ((i & 3) << 3);

        for (int i = 0; i < 8; i++) { v[i] = h[i]; v[i + 8] = Blake2sIv[i]; }
        v[12] ^= t0;
        v[13] ^= t1;
        if (last) v[14] = ~v[14];

        for (int r = 0; r < 10; r++)
        {
            Blake2sG(v, 0, 4, 8, 12, m[Blake2sSigma[r, 0]], m[Blake2sSigma[r, 1]]);
            Blake2sG(v, 1, 5, 9, 13, m[Blake2sSigma[r, 2]], m[Blake2sSigma[r, 3]]);
            Blake2sG(v, 2, 6, 10, 14, m[Blake2sSigma[r, 4]], m[Blake2sSigma[r, 5]]);
            Blake2sG(v, 3, 7, 11, 15, m[Blake2sSigma[r, 6]], m[Blake2sSigma[r, 7]]);
            Blake2sG(v, 0, 5, 10, 15, m[Blake2sSigma[r, 8]], m[Blake2sSigma[r, 9]]);
            Blake2sG(v, 1, 6, 11, 12, m[Blake2sSigma[r, 10]], m[Blake2sSigma[r, 11]]);
            Blake2sG(v, 2, 7, 8, 13, m[Blake2sSigma[r, 12]], m[Blake2sSigma[r, 13]]);
            Blake2sG(v, 3, 4, 9, 14, m[Blake2sSigma[r, 14]], m[Blake2sSigma[r, 15]]);
        }
        for (int i = 0; i < 8; i++) h[i] ^= v[i] ^ v[i + 8];
    }

    private static void Blake2sG(Span<uint> v, int a, int b, int c, int d, uint x, uint y)
    {
        v[a] += v[b] + x; v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] += v[d]; v[b] = BitOperations.RotateRight(v[b] ^ v[c], 12);
        v[a] += v[b] + y; v[d] = BitOperations.RotateRight(v[d] ^ v[a], 8);
        v[c] += v[d]; v[b] = BitOperations.RotateRight(v[b] ^ v[c], 7);
    }
}
