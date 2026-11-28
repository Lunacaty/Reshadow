using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record OmegaPrediction(
    float[] PolicyLogits,              // [ActionCount]
    float LossProb,
    float DrawProb,
    float WinProb,
    float WinScore,                    // WinProb + 0.5 * DrawProb in [0, 1]
    float[] OpponentDeckPosterior,     // [NumCards] expected remaining copies in [0, 3]
    float[] HiddenSlotTopCardScores,   // [MaxEntityTokens] optional belief confidence
    short[] HiddenSlotTopCardIdx);     // [MaxEntityTokens] predicted cardIdx per opp hand slot

internal interface IOmegaInferencer : IDisposable
{
    int NumCards { get; }
    string BackendName { get; }
    OmegaPrediction Evaluate(in EncodedObservation obs);
    OmegaPrediction[] EvaluateBatch(IReadOnlyList<EncodedObservation> batch);
}

/// <summary>
/// 纯 C# 零外部依赖原生 SIMD 推理引擎（System.Numerics.Vector 硬件加速 + 线程本地零分配缓冲）。
/// 直接读取 PyTorch 导出的 RNETv210 权重文件，与 PyTorch FP32 逐算子误差 &lt; 1e-4。
/// </summary>
internal sealed class NativeSimdInferencer : IOmegaInferencer
{
    public int NumCards { get; }
    public int ModelDim { get; }
    public int NumHeads { get; }
    public int NumLayers { get; }
    public string BackendName => $"NativeSIMD(d={ModelDim},L={NumLayers})";

    private readonly float[] _astOnlyCardEmb;
    private readonly float[] _pureAstFullNormCardEmb;
    private readonly float[] _fullCardEmb;
    private readonly float[] _featProjW;   // [D * EntityFeatureDim]
    private readonly float[] _featProjB;   // [D]
    private readonly float[] _clanEmb;     // [8 * D]

    private sealed class TransformerBlockWeights
    {
        public float[] Ln1Gamma, Ln1Beta;
        public float[] Wqkv, Bqkv;         // [3D * D], [3D]
        public float[] Wo, Bo;             // [D * D], [D]
        public float[] Ln2Gamma, Ln2Beta;
        public float[] FfnW1, FfnB1;       // [2D * D], [2D]
        public float[] FfnW2, FfnB2;       // [D * 2D], [D]
    }

    private readonly TransformerBlockWeights[] _layers;
    private readonly float[] _finalLnGamma, _finalLnBeta;

    // Pointer + Tactical Edge Policy Head
    private readonly float[] _srcProjW, _srcProjB;         // [D * D], [D]
    private readonly float[] _dstProjW, _dstProjB;         // [D * D], [D]
    private readonly float[] _ctxProjW, _ctxProjB;         // [D * D], [D]
    private readonly float[] _actFeatProjW, _actFeatProjB; // [D * ActionFeatureDim], [D]
    private readonly float[] _kindEmb;                     // [16 * D]
    private readonly float[] _polHidW, _polHidB;           // [(D/2) * D], [D/2]
    private readonly float[] _polOutW;                     // [D/2]
    private readonly float _polOutB;

    // WDL Value Head
    private readonly float[] _wdlHidW, _wdlHidB;           // [D * 2D], [D]
    private readonly float[] _wdlOutW, _wdlOutB;           // [3 * D], [3]

    // Opponent Belief Net
    private readonly float[] _belObsW, _belObsB;           // [D * NumCards], [D]
    private readonly float[] _belHidW, _belHidB;           // [D * 2D], [D]
    private readonly float[] _belDeckW, _belDeckB;         // [NumCards * D], [NumCards]
    private readonly float[] _belSlotFeatW, _belSlotFeatB; // [D * SlotFeatDim], [D]

    // 每卡静态元数据（RNETv211 头部携带）：用于与 PyTorch 侧完全一致的合法构筑卡掩码
    private readonly bool[] _cardIsToken;   // [NumCards]
    private readonly byte[] _cardClan;      // [NumCards] 0..7，0 = 中立
    /// <summary>
    /// 暗牌槽位头的输入维度 = 槽位特征区（从 SlotFeatStart 到 FEAT_DIM 末尾）的长度。
    /// 必须与 omega_core.py 的 (FEAT_DIM - SLOT_FEAT_START) 严格一致 ——
    /// 写死 4 会在扩维后让整条权重流错位（读少 2 列，后面所有字段整体偏移）。
    /// </summary>
    internal static int SlotFeatDim => OmegaEncoder.EntityFeatureDim - OmegaEncoder.SlotFeatStart;

    private sealed class ThreadScratch(int numCards, int d, int maxTok)
    {
        public readonly float[] ObsFloat = new float[numCards];
        public readonly float[] BelObs = new float[d];
        public readonly float[] BelIn = new float[2 * d];
        public readonly float[] BelHid = new float[d];
        public readonly float[] DeckPostLogits = new float[numCards];
        public readonly float[] MyDeckVec = new float[d];
        public readonly float[] Slot4 = new float[SlotFeatDim];
        public readonly float[] SlotQuery = new float[d];
        public readonly float[] SlotLogits = new float[numCards];
        public readonly float[] X = new float[maxTok * d];
        public readonly float[] NormBuf = new float[maxTok * d];
        public readonly float[] Qkv = new float[maxTok * 3 * d];
        public readonly float[] AttnOut = new float[maxTok * d];
        public readonly float[] ProjOut = new float[d];
        public readonly float[] FfnMid = new float[2 * d];
        public readonly float[] Scores = new float[maxTok];
        public readonly float[] StateSummary = new float[2 * d];
        public readonly float[] WdlHid = new float[d];
        public readonly float[] WdlLogits = new float[3];
        public readonly float[] SrcCache = new float[maxTok * d];
        public readonly float[] DstCache = new float[maxTok * d];
        public readonly float[] CtxVec = new float[d];
        public readonly float[] ActVec = new float[d];
        public readonly float[] SumVec = new float[d];
        public readonly float[] PolHid = new float[d / 2];
    }

    private readonly ThreadLocal<ThreadScratch> _scratch;

    public NativeSimdInferencer(string rnetFilePath)
    {
        using var fs = File.OpenRead(rnetFilePath);
        using var br = new BinaryReader(fs);
        string magic = new string(br.ReadChars(8));
        if (magic != "RNETv211")
            throw new InvalidDataException(
                $"不支持的模型权重头：{magic}（期望 RNETv211）。旧版 RNETv210 不含特征维度契约与卡牌元数据，" +
                "请重新执行导出（omega_core.py --mode adapt/daemon 或 train_omega.py）。");

        NumCards = br.ReadInt32();
        ModelDim = br.ReadInt32();
        NumHeads = br.ReadInt32();
        NumLayers = br.ReadInt32();
        int fDim = br.ReadInt32();
        int aDim = br.ReadInt32();
        int slotFeatDim = br.ReadInt32();
        int d = ModelDim;

        // 维度契约必须与编译期常量逐一比对：只校验 num_cards 挡不住 28->30 这类特征扩维，
        // 那会让 _featProjW 之后的所有张量整体字节错位，读出一堆垃圾浮点数却静默跑下去。
        if (fDim != OmegaEncoder.EntityFeatureDim)
            throw new InvalidDataException(
                $"RNET 特征维度不匹配：文件 {fDim}，当前代码 {OmegaEncoder.EntityFeatureDim}。请重新训练并导出权重。");
        if (aDim != OmegaEncoder.ActionFeatureDim)
            throw new InvalidDataException(
                $"RNET 动作特征维度不匹配：文件 {aDim}，当前代码 {OmegaEncoder.ActionFeatureDim}。请重新训练并导出权重。");
        if (slotFeatDim != SlotFeatDim)
            throw new InvalidDataException(
                $"RNET 暗牌槽位特征维度不匹配：文件 {slotFeatDim}，当前代码 {SlotFeatDim}。请重新训练并导出权重。");

        // 每卡 1 字节元数据：bit0..3 = clanIdx，bit7 = isToken
        var metaBytes = new byte[NumCards];
        int metaRead = br.Read(metaBytes, 0, NumCards);
        if (metaRead != NumCards)
            throw new InvalidDataException("RNET 卡牌元数据区意外提前结束。");
        _cardIsToken = new bool[NumCards];
        _cardClan = new byte[NumCards];
        for (int i = 0; i < NumCards; i++)
        {
            _cardClan[i] = (byte)(metaBytes[i] & 0x0F);
            _cardIsToken[i] = (metaBytes[i] & 0x80) != 0;
        }

        float[] ReadVec(int len)
        {
            var arr = new float[len];
            var bytes = br.ReadBytes(len * sizeof(float));
            if (bytes.Length != len * sizeof(float))
                throw new InvalidDataException(
                    $"RNET 文件意外结束：期望读取 {len * sizeof(float)} 字节，实际只读到 {bytes.Length} 字节。");
            Buffer.BlockCopy(bytes, 0, arr, 0, bytes.Length);
            return arr;
        }

        _astOnlyCardEmb = ReadVec(NumCards * d);
        _fullCardEmb = ReadVec(NumCards * d);
        _featProjW = ReadVec(d * fDim);
        _featProjB = ReadVec(d);
        _clanEmb = ReadVec(8 * d);

        _layers = new TransformerBlockWeights[NumLayers];
        for (int i = 0; i < NumLayers; i++)
        {
            _layers[i] = new TransformerBlockWeights
            {
                Ln1Gamma = ReadVec(d), Ln1Beta = ReadVec(d),
                Wqkv = ReadVec(3 * d * d), Bqkv = ReadVec(3 * d),
                Wo = ReadVec(d * d), Bo = ReadVec(d),
                Ln2Gamma = ReadVec(d), Ln2Beta = ReadVec(d),
                FfnW1 = ReadVec(2 * d * d), FfnB1 = ReadVec(2 * d),
                FfnW2 = ReadVec(d * 2 * d), FfnB2 = ReadVec(d),
            };
        }
        _finalLnGamma = ReadVec(d);
        _finalLnBeta = ReadVec(d);

        _srcProjW = ReadVec(d * d); _srcProjB = ReadVec(d);
        _dstProjW = ReadVec(d * d); _dstProjB = ReadVec(d);
        _ctxProjW = ReadVec(d * d); _ctxProjB = ReadVec(d);
        _actFeatProjW = ReadVec(d * aDim); _actFeatProjB = ReadVec(d);
        _kindEmb = ReadVec(16 * d);
        _polHidW = ReadVec((d / 2) * d); _polHidB = ReadVec(d / 2);
        _polOutW = ReadVec(d / 2);
        _polOutB = ReadVec(1)[0];

        _wdlHidW = ReadVec(d * 2 * d); _wdlHidB = ReadVec(d);
        _wdlOutW = ReadVec(3 * d); _wdlOutB = ReadVec(3);

        _belObsW = ReadVec(d * NumCards); _belObsB = ReadVec(d);
        _belHidW = ReadVec(d * 2 * d); _belHidB = ReadVec(d);
        _belDeckW = ReadVec(NumCards * d); _belDeckB = ReadVec(NumCards);
        _belSlotFeatW = ReadVec(d * SlotFeatDim); _belSlotFeatB = ReadVec(d);
        // v211 起尾部纯 AST 表是格式契约的一部分，必须存在（不再静默回退到 _astOnlyCardEmb，
        // 那会让零样本卡在推理期用到带 ID 残差的表征，悄悄破坏 Gate 5C 的前提）。
        _pureAstFullNormCardEmb = ReadVec(NumCards * d);

        // 读完必须恰好到文件末尾：多出的字节说明格式与代码不匹配（例如写入了新字段但读取端未更新），
        // 静默忽略会让后续任何格式演进都变成「看起来能跑」的假象。
        if (fs.Position != fs.Length)
            throw new InvalidDataException(
                $"RNET 文件尾部存在 {fs.Length - fs.Position} 个未消费字节，格式与当前读取端不匹配。");

        _scratch = new ThreadLocal<ThreadScratch>(() => new ThreadScratch(NumCards, d, OmegaEncoder.MaxEntityTokens));
    }

    public OmegaPrediction[] EvaluateBatch(IReadOnlyList<EncodedObservation> batch)
    {
        var res = new OmegaPrediction[batch.Count];
        for (int i = 0; i < batch.Count; i++)
            res[i] = Evaluate(batch[i]);
        return res;
    }

    public OmegaPrediction Evaluate(in EncodedObservation obs)
    {
        using var timing = OmegaTiming.Begin("simd-inference");
        var sc = _scratch.Value!;
        int d = ModelDim;
        int maxTok = OmegaEncoder.MaxEntityTokens;
        int fDim = OmegaEncoder.EntityFeatureDim;
        int aDim = OmegaEncoder.ActionFeatureDim;

        // 1. OpponentBeliefNet
        for (int c = 0; c < NumCards; c++) sc.ObsFloat[c] = obs.ObservedOppBag[c] / 3f;
        Linear(_belObsW, _belObsB, sc.ObsFloat, sc.BelObs, d, NumCards);

        int clanOff = Math.Clamp((int)obs.OpponentClanIdx, 0, 7) * d;
        Array.Copy(_clanEmb, clanOff, sc.BelIn, 0, d);
        Array.Copy(sc.BelObs, 0, sc.BelIn, d, d);

        LinearSiLU(_belHidW, _belHidB, sc.BelIn, sc.BelHid, d, 2 * d);
        Linear(_belDeckW, _belDeckB, sc.BelHid, sc.DeckPostLogits, NumCards, d);

        // 合法构筑卡掩码，必须与 omega_core.py forward 中的 constructible_mask 逐位一致：
        //   · 衍生卡（isToken）永远剔除；
        //   · oppClan == 0 表示职业未知，不按职业裁剪；否则只保留中立(0)与该职业。
        // 训练损失只在合法列上回传梯度，若这里不同步施加掩码，那些零梯度列会带着
        // 随机 bias 进入 slot_probs / exp_emb，污染暗牌表征并与 Python 侧产生差异。
        int oppClan = Math.Clamp((int)obs.OpponentClanIdx, 0, 7);
        var deckPosterior = new float[NumCards];
        for (int c = 0; c < NumCards; c++)
        {
            if (_cardIsToken[c])
            {
                deckPosterior[c] = 0f;
                continue;
            }
            if (oppClan != 0 && _cardClan[c] != 0 && _cardClan[c] != oppClan)
            {
                deckPosterior[c] = 0f;
                continue;
            }
            float maxRem = Math.Max(0f, 3f - obs.ObservedOppBag[c]);
            float sig = 1f / (1f + MathF.Exp(-sc.DeckPostLogits[c]));
            deckPosterior[c] = sig * maxRem;
        }

        // 2. Active Entity Tokens
        int activeLen = 3;
        for (int t = maxTok - 1; t >= 3; t--)
            if (!obs.PadMask[t]) { activeLen = t + 1; break; }

        Array.Clear(sc.X, 0, activeLen * d);
        var slotTopIdx = new short[maxTok];
        Array.Fill(slotTopIdx, (short)-1);
        var slotTopScore = new float[maxTok];

        Array.Clear(sc.MyDeckVec, 0, d);
        int deckTotal = 0;
        for (int c = 0; c < NumCards; c++)
        {
            int cnt = obs.OwnDeckBag[c];
            if (cnt <= 0) continue;
            deckTotal += cnt;
            var cardSpan = _fullCardEmb.AsSpan(c * d, d);
            for (int k = 0; k < d; k++) sc.MyDeckVec[k] += cardSpan[k] * cnt;
        }
        if (deckTotal > 0)
        {
            float inv = 1f / deckTotal;
            for (int k = 0; k < d; k++) sc.MyDeckVec[k] *= inv;
        }

        for (int t = 0; t < activeLen; t++)
        {
            if (obs.PadMask[t]) continue;
            var dst = sc.X.AsSpan(t * d, d);
            var fSpan = obs.EntityFeatures.AsSpan(t * fDim, fDim);
            LinearSpan(_featProjW, _featProjB, fSpan, dst, d, fDim);

            if (t == 2)
            {
                SimdOps.Add(dst, sc.MyDeckVec, dst);
                continue;
            }

            short cIdx = obs.CardIndices[t];
            if (cIdx >= 0 && cIdx < NumCards)
            {
                SimdOps.Add(dst, _fullCardEmb.AsSpan(cIdx * d, d), dst);
            }
            else if (cIdx <= -2)
            {
                int rawIdx = -2 - cIdx;
                if (rawIdx >= 0 && rawIdx < NumCards)
                    SimdOps.Add(dst, _pureAstFullNormCardEmb.AsSpan(rawIdx * d, d), dst);
            }
            else if (MathF.Abs(fSpan[0] - 5f) < 0.1f)
            {
                // 按 SlotFeatStart 之后**全部**槽位特征整段搬运，
                // 不再逐个枚举 24..27 —— 那样扩维后新槽位会被静默丢掉。
                for (int k = 0; k < SlotFeatDim; k++) sc.Slot4[k] = fSpan[OmegaEncoder.SlotFeatStart + k];
                LinearSiLU(_belSlotFeatW, _belSlotFeatB, sc.Slot4, sc.SlotQuery, d, SlotFeatDim);
                SimdOps.Add(sc.SlotQuery, sc.BelHid, sc.SlotQuery);

                float maxLogit = -1e9f;
                int bestCard = 0;
                for (int c = 0; c < NumCards; c++)
                {
                    if (deckPosterior[c] < 0.02f) { sc.SlotLogits[c] = -1e9f; continue; }
                    float dot = SimdOps.Dot(sc.SlotQuery, _astOnlyCardEmb.AsSpan(c * d, d)) / MathF.Sqrt(d)
                                + MathF.Log(deckPosterior[c] + 1e-4f);
                    sc.SlotLogits[c] = dot;
                    if (dot > maxLogit) { maxLogit = dot; bestCard = c; }
                }
                float sumExp = 0f;
                for (int c = 0; c < NumCards; c++)
                {
                    if (sc.SlotLogits[c] <= -1e8f) { sc.SlotLogits[c] = 0f; continue; }
                    float p = MathF.Exp(sc.SlotLogits[c] - maxLogit);
                    sc.SlotLogits[c] = p;
                    sumExp += p;
                }
                if (sumExp > 0f)
                {
                    float invZ = 1f / sumExp;
                    slotTopIdx[t] = (short)bestCard;
                    slotTopScore[t] = sc.SlotLogits[bestCard] * invZ;
                    for (int c = 0; c < NumCards; c++)
                    {
                        float prob = sc.SlotLogits[c] * invZ;
                        if (prob <= 0f) continue;
                        var cVec = _fullCardEmb.AsSpan(c * d, d);
                        for (int k = 0; k < d; k++) dst[k] += prob * cVec[k];
                    }
                }
            }
        }

        // 3. Pre-LN Multi-Head Transformer Backbone
        int headDim = d / NumHeads;
        float scale = 1f / MathF.Sqrt(headDim);

        for (int l = 0; l < NumLayers; l++)
        {
            var lw = _layers[l];
            for (int t = 0; t < activeLen; t++)
                if (!obs.PadMask[t])
                    LayerNorm(sc.X.AsSpan(t * d, d), lw.Ln1Gamma, lw.Ln1Beta, sc.NormBuf.AsSpan(t * d, d));

            for (int t = 0; t < activeLen; t++)
                if (!obs.PadMask[t])
                    LinearSpan(lw.Wqkv, lw.Bqkv, sc.NormBuf.AsSpan(t * d, d), sc.Qkv.AsSpan(t * 3 * d, 3 * d), 3 * d, d);

            Array.Clear(sc.AttnOut, 0, activeLen * d);
            for (int h = 0; h < NumHeads; h++)
            {
                int hOff = h * headDim;
                for (int qi = 0; qi < activeLen; qi++)
                {
                    if (obs.PadMask[qi]) continue;
                    var qSpan = sc.Qkv.AsSpan(qi * 3 * d + hOff, headDim);
                    float maxS = -1e9f;
                    for (int ki = 0; ki < activeLen; ki++)
                    {
                        if (obs.PadMask[ki]) { sc.Scores[ki] = -1e9f; continue; }
                        float s = SimdOps.Dot(qSpan, sc.Qkv.AsSpan(ki * 3 * d + d + hOff, headDim)) * scale;
                        sc.Scores[ki] = s;
                        if (s > maxS) maxS = s;
                    }
                    float sumS = 0f;
                    for (int ki = 0; ki < activeLen; ki++)
                    {
                        if (obs.PadMask[ki]) { sc.Scores[ki] = 0f; continue; }
                        float e = MathF.Exp(sc.Scores[ki] - maxS);
                        sc.Scores[ki] = e;
                        sumS += e;
                    }
                    float invS = sumS > 0 ? 1f / sumS : 0f;
                    var outSpan = sc.AttnOut.AsSpan(qi * d + hOff, headDim);
                    for (int ki = 0; ki < activeLen; ki++)
                    {
                        float w = sc.Scores[ki] * invS;
                        if (w < 1e-6f) continue;
                        var vSpan = sc.Qkv.AsSpan(ki * 3 * d + 2 * d + hOff, headDim);
                        for (int m = 0; m < headDim; m++) outSpan[m] += w * vSpan[m];
                    }
                }
            }

            for (int t = 0; t < activeLen; t++)
            {
                if (obs.PadMask[t]) continue;
                LinearSpan(lw.Wo, lw.Bo, sc.AttnOut.AsSpan(t * d, d), sc.ProjOut, d, d);
                var xSpan = sc.X.AsSpan(t * d, d);
                SimdOps.Add(xSpan, sc.ProjOut, xSpan);

                LayerNorm(xSpan, lw.Ln2Gamma, lw.Ln2Beta, sc.NormBuf.AsSpan(t * d, d));
                LinearGeluSpan(lw.FfnW1, lw.FfnB1, sc.NormBuf.AsSpan(t * d, d), sc.FfnMid, 2 * d, d);
                LinearSpan(lw.FfnW2, lw.FfnB2, sc.FfnMid, sc.ProjOut, d, 2 * d);
                SimdOps.Add(xSpan, sc.ProjOut, xSpan);
            }
        }

        for (int t = 0; t < activeLen; t++)
            if (!obs.PadMask[t])
                LayerNorm(sc.X.AsSpan(t * d, d), _finalLnGamma, _finalLnBeta, sc.X.AsSpan(t * d, d));

        // 4. WDL Value Head
        Array.Copy(sc.X, 0, sc.StateSummary, 0, d);
        Array.Copy(sc.X, 2 * d, sc.StateSummary, d, d);
        LinearSiLU(_wdlHidW, _wdlHidB, sc.StateSummary, sc.WdlHid, d, 2 * d);
        Linear(_wdlOutW, _wdlOutB, sc.WdlHid, sc.WdlLogits, 3, d);
        float maxW = Math.Max(sc.WdlLogits[0], Math.Max(sc.WdlLogits[1], sc.WdlLogits[2]));
        float e0 = MathF.Exp(sc.WdlLogits[0] - maxW);
        float e1 = MathF.Exp(sc.WdlLogits[1] - maxW);
        float e2 = MathF.Exp(sc.WdlLogits[2] - maxW);
        float wSum = e0 + e1 + e2;
        float lossP = e0 / wSum, drawP = e1 / wSum, winP = e2 / wSum;
        float winScore = winP + 0.5f * drawP;

        // 5. Pointer + Tactical Edge Policy Head
        int actN = obs.ActionCount;
        var polLogits = new float[actN];
        for (int t = 0; t < activeLen; t++)
        {
            if (obs.PadMask[t]) continue;
            LinearSpan(_srcProjW, _srcProjB, sc.X.AsSpan(t * d, d), sc.SrcCache.AsSpan(t * d, d), d, d);
            LinearSpan(_dstProjW, _dstProjB, sc.X.AsSpan(t * d, d), sc.DstCache.AsSpan(t * d, d), d, d);
        }
        LinearSpan(_ctxProjW, _ctxProjB, sc.X.AsSpan(0, d), sc.CtxVec, d, d);

        int halfD = d / 2;
        for (int a = 0; a < actN; a++)
        {
            if (!obs.LegalActionMask[a]) { polLogits[a] = -1e9f; continue; }
            int sIdx = Math.Clamp((int)obs.ActionSrcTokens[a], 0, activeLen - 1);
            int dIdx = Math.Clamp((int)obs.ActionDstTokens[a], 0, activeLen - 1);
            int kIdx = Math.Clamp((int)obs.ActionKinds[a], 0, 15);

            LinearSpan(_actFeatProjW, _actFeatProjB, obs.ActionFeatures.AsSpan(a * aDim, aDim), sc.ActVec, d, aDim);
            var sSpan = sc.SrcCache.AsSpan(sIdx * d, d);
            var dSpan = sc.DstCache.AsSpan(dIdx * d, d);
            var kSpan = _kindEmb.AsSpan(kIdx * d, d);
            for (int i = 0; i < d; i++)
                sc.SumVec[i] = Silu(sSpan[i] + dSpan[i] + kSpan[i] + sc.ActVec[i] + sc.CtxVec[i]);

            LinearSiLU(_polHidW, _polHidB, sc.SumVec, sc.PolHid, halfD, d);
            polLogits[a] = SimdOps.Dot(sc.PolHid, _polOutW) + _polOutB;
        }

        return new OmegaPrediction(polLogits, lossP, drawP, winP, winScore, deckPosterior, slotTopScore, slotTopIdx);
    }

    private static void Linear(float[] w, float[] b, ReadOnlySpan<float> x, Span<float> y, int outDim, int inDim)
        => LinearSpan(w, b, x, y, outDim, inDim);

    private static void LinearSpan(float[] w, float[] b, ReadOnlySpan<float> x, Span<float> y, int outDim, int inDim)
    {
        for (int o = 0; o < outDim; o++)
            y[o] = SimdOps.Dot(w.AsSpan(o * inDim, inDim), x) + b[o];
    }

    private static void LinearSiLU(float[] w, float[] b, ReadOnlySpan<float> x, Span<float> y, int outDim, int inDim)
    {
        for (int o = 0; o < outDim; o++)
            y[o] = Silu(SimdOps.Dot(w.AsSpan(o * inDim, inDim), x) + b[o]);
    }

    private static void LinearGeluSpan(float[] w, float[] b, ReadOnlySpan<float> x, Span<float> y, int outDim, int inDim)
    {
        for (int o = 0; o < outDim; o++)
        {
            float v = SimdOps.Dot(w.AsSpan(o * inDim, inDim), x) + b[o];
            float inner = 0.79788456f * (v + 0.044715f * v * v * v);
            y[o] = 0.5f * v * (1f + MathF.Tanh(inner));
        }
    }

    private static float Silu(float v) => v / (1f + MathF.Exp(-v));

    private static void LayerNorm(ReadOnlySpan<float> x, float[] gamma, float[] beta, Span<float> y)
    {
        int n = x.Length;
        float sum = SimdOps.Sum(x);
        float mean = sum / n;
        float varSum = 0f;
        for (int i = 0; i < n; i++) { float d = x[i] - mean; varSum += d * d; }
        float invStd = 1f / MathF.Sqrt(varSum / n + 1e-5f);
        for (int i = 0; i < n; i++) y[i] = (x[i] - mean) * invStd * gamma[i] + beta[i];
    }

    public void Dispose() => _scratch.Dispose();
}

internal static class SimdOps
{
    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = Math.Min(a.Length, b.Length);
        int i = 0;
        float sum = 0f;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a.Slice(0, n));
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b.Slice(0, n));
            var acc = Vector<float>.Zero;
            for (int v = 0; v < va.Length; v++) acc += va[v] * vb[v];
            sum = Vector.Sum(acc);
            i = va.Length * Vector<float>.Count;
        }
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    public static void Add(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> dst)
    {
        int n = Math.Min(a.Length, Math.Min(b.Length, dst.Length));
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            int vecLen = (n / Vector<float>.Count) * Vector<float>.Count;
            var va = MemoryMarshal.Cast<float, Vector<float>>(a.Slice(0, vecLen));
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b.Slice(0, vecLen));
            var vd = MemoryMarshal.Cast<float, Vector<float>>(dst.Slice(0, vecLen));
            for (int v = 0; v < va.Length; v++) vd[v] = va[v] + vb[v];
            i = vecLen;
        }
        for (; i < n; i++) dst[i] = a[i] + b[i];
    }

    public static float Sum(ReadOnlySpan<float> a)
    {
        int n = a.Length;
        int i = 0;
        float sum = 0f;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a);
            var acc = Vector<float>.Zero;
            for (int v = 0; v < va.Length; v++) acc += va[v];
            sum = Vector.Sum(acc);
            i = va.Length * Vector<float>.Count;
        }
        for (; i < n; i++) sum += a[i];
        return sum;
    }
}

/// <summary>
/// 常驻 PyTorch CUDA FP16 守护进程高速二进制批处理客户端（支持多线程并发自动拼批与单步批量叶节点评估）。
/// </summary>
internal sealed class CudaTcpBatchClient : IOmegaInferencer
{
    public int NumCards { get; }
    public string BackendName => $"CudaBatchDaemon({_host}:{_port})";
    private readonly string _host;
    private readonly int _port;
    private readonly int _maxBatch;
    private readonly double _batchWaitUs;
    private readonly object _workerInitLock = new();
    private Channel<(EncodedObservation Obs, TaskCompletionSource<OmegaPrediction> Tcs)> _channel;
    private readonly CancellationTokenSource _cts = new();
    private Task _workerTask;
    private readonly ConcurrentBag<TcpClient> _socketPool = new();

    public CudaTcpBatchClient(string host, int port, int numCards, int maxBatch = 128, double batchWaitUs = 250)
    {
        _host = host;
        _port = port;
        NumCards = numCards;
        _maxBatch = maxBatch;
        _batchWaitUs = batchWaitUs;
    }

    private void EnsureWorkerStarted()
    {
        if (_workerTask != null) return;
        lock (_workerInitLock)
        {
            if (_workerTask != null) return;
            _channel = Channel.CreateBounded<(EncodedObservation, TaskCompletionSource<OmegaPrediction>)>(_maxBatch * 8);
            _workerTask = Task.Run(DispatchLoopAsync);
        }
    }

    public OmegaPrediction Evaluate(in EncodedObservation obs)
    {
        using var timing = OmegaTiming.Begin("cuda-queue-and-request");
        EnsureWorkerStarted();
        var tcs = new TaskCompletionSource<OmegaPrediction>(TaskCreationOptions.RunContinuationsAsynchronously);
        _channel.Writer.WriteAsync((obs, tcs)).AsTask().GetAwaiter().GetResult();
        return tcs.Task.GetAwaiter().GetResult();
    }

    public OmegaPrediction[] EvaluateBatch(IReadOnlyList<EncodedObservation> batch)
    {
        if (batch.Count == 0) return Array.Empty<OmegaPrediction>();
        if (!_socketPool.TryTake(out var client) || !client.Connected)
        {
            client?.Dispose();
            client = ConnectSocket();
        }
        try
        {
            var res = SendBatchOverStream(client.GetStream(), batch, NumCards);
            _socketPool.Add(client);
            return res;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private TcpClient ConnectSocket()
    {
        var c = new TcpClient { NoDelay = true, SendBufferSize = 1 << 20, ReceiveBufferSize = 1 << 20,
            SendTimeout = 15000, ReceiveTimeout = 15000 };
        c.Connect(_host, _port);
        return c;
    }

    private async Task DispatchLoopAsync()
    {
        TcpClient client = null;
        NetworkStream stream = null;
        var list = new List<(EncodedObservation Obs, TaskCompletionSource<OmegaPrediction> Tcs)>(_maxBatch);
        try
        {
            while (await _channel.Reader.WaitToReadAsync(_cts.Token))
            {
                list.Clear();
                while (list.Count < _maxBatch && _channel.Reader.TryRead(out var item))
                    list.Add(item);
                if (list.Count < _maxBatch && _batchWaitUs > 0)
                {
                    long started = Stopwatch.GetTimestamp();
                    while (list.Count < _maxBatch && Stopwatch.GetElapsedTime(started).TotalMicroseconds < _batchWaitUs)
                    {
                        if (_channel.Reader.TryRead(out var more)) list.Add(more);
                        else Thread.SpinWait(32);
                    }
                }

                try
                {
                    if (client == null || !client.Connected)
                    {
                        client?.Dispose();
                        client = ConnectSocket();
                        stream = client.GetStream();
                    }
                    var preds = SendBatchOverStream(stream!, list.Select(x => x.Obs).ToArray(), NumCards);
                    for (int i = 0; i < list.Count; i++)
                        list[i].Tcs.TrySetResult(preds[i]);
                }
                catch (Exception ex)
                {
                    client?.Dispose();
                    client = null;
                    foreach (var item in list) item.Tcs.TrySetException(ex);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            client?.Dispose();
            while (_channel.Reader.TryRead(out var pending))
                pending.Tcs.TrySetCanceled();
        }
    }

    private static OmegaPrediction[] SendBatchOverStream(NetworkStream stream, IReadOnlyList<EncodedObservation> batch, int numCards)
    {
        using var timing = OmegaTiming.Begin("cuda-socket", batch.Count);
        OmegaTiming.Batch(batch.Count);
        int b = batch.Count;
        int maxTok = OmegaEncoder.MaxEntityTokens;
        int maxAct = OmegaEncoder.MaxActions;

        using var ms = new MemoryStream(b * 8500 + 16);
        using var bw = new BinaryWriter(ms);
        bw.Write(0x4F4D4732); // Magic 'OMG2'
        bw.Write(b);
        bw.Write(numCards);

        Span<byte> boolScratch = stackalloc byte[Math.Max(maxTok, maxAct)];
        for (int i = 0; i < b; i++)
        {
            var o = batch[i];
            ms.Write(MemoryMarshal.AsBytes(o.CardIndices.AsSpan()));
            for (int t = 0; t < maxTok; t++) boolScratch[t] = o.PadMask[t] ? (byte)1 : (byte)0;
            ms.Write(boolScratch.Slice(0, maxTok));
            ms.Write(MemoryMarshal.AsBytes(o.EntityFeatures.AsSpan()));
            ms.Write(o.OwnDeckBag);
            ms.Write(o.ObservedOppBag);
            ms.WriteByte(o.OpponentClanIdx);
            ms.WriteByte((byte)o.ActionCount);
            ms.Write(o.ActionKinds);
            ms.Write(o.ActionSrcTokens);
            ms.Write(o.ActionDstTokens);
            ms.Write(MemoryMarshal.AsBytes(o.ActionFeatures.AsSpan()));
            for (int a = 0; a < maxAct; a++) boolScratch[a] = o.LegalActionMask[a] ? (byte)1 : (byte)0;
            ms.Write(boolScratch.Slice(0, maxAct));
        }
        bw.Flush();
        var buf = ms.GetBuffer();
        stream.Write(buf, 0, (int)ms.Length);
        stream.Flush();

        int respFloatsPerItem = 3 + maxAct + numCards + 2 * maxTok;
        int totalBytes = 4 + b * respFloatsPerItem * sizeof(float);
        var respBuf = new byte[totalBytes];
        int read = 0;
        while (read < totalBytes)
        {
            int n = stream.Read(respBuf, read, totalBytes - read);
            if (n <= 0) throw new EndOfStreamException("CUDA 推理守护进程连接断开。");
            read += n;
        }

        int respB = BinaryPrimitives.ReadInt32LittleEndian(respBuf.AsSpan(0, 4));
        if (respB != b) throw new InvalidDataException($"批大小不匹配：{respB} != {b}");

        var floats = new float[b * respFloatsPerItem];
        Buffer.BlockCopy(respBuf, 4, floats, 0, respBuf.Length - 4);

        var results = new OmegaPrediction[b];
        for (int i = 0; i < b; i++)
        {
            int baseIdx = i * respFloatsPerItem;
            float lossP = floats[baseIdx + 0];
            float drawP = floats[baseIdx + 1];
            float winP = floats[baseIdx + 2];
            int actN = batch[i].ActionCount;
            var logits = new float[actN];
            Array.Copy(floats, baseIdx + 3, logits, 0, actN);
            var deckPost = new float[numCards];
            Array.Copy(floats, baseIdx + 3 + maxAct, deckPost, 0, numCards);
            int slotScoreOff = baseIdx + 3 + maxAct + numCards;
            var slotScores = new float[maxTok];
            Array.Copy(floats, slotScoreOff, slotScores, 0, maxTok);
            int slotIdxOff = slotScoreOff + maxTok;
            var slotIndices = new short[maxTok];
            for (int t = 0; t < maxTok; t++)
                slotIndices[t] = (short)MathF.Round(floats[slotIdxOff + t]);
            results[i] = new OmegaPrediction(
                logits, lossP, drawP, winP, winP + 0.5f * drawP,
                deckPost, slotScores, slotIndices);
        }
        return results;
    }

    public void Dispose()
    {
        _channel?.Writer.TryComplete();
        _cts.Cancel();
        try { _workerTask?.Wait(500); } catch { }
        while (_socketPool.TryTake(out var c)) c.Dispose();
        _cts.Dispose();
    }
}

/// <summary>
/// 混合异构推理器（Hybrid CPU-SIMD + 按需懒启动 CUDA-FP16-TensorCore）：
///   - 单状态低延迟查询 Evaluate(obs) 直接走多核无锁零分配 NativeSimdInferencer（&lt;0.3ms，零 Socket/GIL 阻塞）；
///   - 多叶节点批量查询 EvaluateBatch(batch &gt;= 6) 按需懒启动并直通常驻 CUDA FP16 守护进程（并发拼批支持多线程吞吐），
///     在低预算/纯单步模式下零显存占用、绝不启动闲置 Python 守护进程！
/// </summary>
internal sealed class ManagedCudaInferencer : IOmegaInferencer
{
    public const int CudaBatchThreshold = 6;
    private readonly string _scriptPath;
    private readonly string _astBankPath;
    private readonly string _ckptPath;
    private readonly bool _allowCuda;
    // GPU 优先：默认把单条推理也聚合进 CUDA 守护进程批次。
    // 只有显式设置 OMEGA_CUDA_AGGREGATE=0 才退回纯 SIMD。
    // 旧版默认 false，导致守护进程从不启动、GPU 全程 0 MiB —— 那是配置失误而非设计意图。
    private readonly bool _aggregateSingles = Environment.GetEnvironmentVariable("OMEGA_CUDA_AGGREGATE") != "0";
    private readonly object _daemonLock = new();
    private Process _daemon;
    private int _port;
    private CudaTcpBatchClient _cudaClient;
    private bool _cudaStartFailed;
    private readonly NativeSimdInferencer _simdFast;
    public int NumCards => _simdFast.NumCards;
    public string BackendName => _cudaClient != null
        ? $"Hybrid(CUDA-FP16:{_port} + {_simdFast.BackendName})"
        : (_allowCuda ? $"Hybrid(LazyCUDA>=6 + {_simdFast.BackendName})" : _simdFast.BackendName);

    private ManagedCudaInferencer(
        string scriptPath,
        string astBankPath,
        string ckptPath,
        bool allowCuda,
        NativeSimdInferencer simdFast)
    {
        _scriptPath = scriptPath;
        _astBankPath = astBankPath;
        _ckptPath = ckptPath;
        _allowCuda = allowCuda;
        _simdFast = simdFast;
    }

    /// <summary>冷启动失败后允许的额外重试次数（避免一次显存抖动就永久降级 CPU）。</summary>
    private int _cudaStartAttempts;
    private const int CudaStartMaxAttempts = 3;

    private CudaTcpBatchClient TryGetOrStartCudaClient()
    {
        if (!_allowCuda) return null;
        if (_cudaClient != null) return _cudaClient;
        lock (_daemonLock)
        {
            if (_cudaClient != null) return _cudaClient;
            if (_cudaStartFailed) return null;
            try
            {
                _port = PickFreePort();
                _daemon = Stage3SelfTest.StartDaemon(_scriptPath, _astBankPath, _ckptPath, _port, fp16: true);
                int maxBatch = int.TryParse(Environment.GetEnvironmentVariable("OMEGA_CUDA_MAX_BATCH"), out int n)
                    ? Math.Clamp(n, 1, 128) : 128;
                double wait = int.TryParse(Environment.GetEnvironmentVariable("OMEGA_CUDA_WAIT_US"), out int us)
                    ? Math.Clamp(us, 0, 2000) : 250;
                _cudaClient = new CudaTcpBatchClient("127.0.0.1", _port, NumCards, maxBatch, wait);
                _cudaStartAttempts = 0;
                return _cudaClient;
            }
            catch (Exception ex)
            {
                // 冷启动可能因显存瞬时被占而失败；只在前几次尝试后放弃，
                // 否则一次抖动会让整场训练自对弈 / 演化静默退回 CPU。
                _cudaStartAttempts++;
                Console.Error.WriteLine($"[Omega] CUDA 守护进程启动失败（第 {_cudaStartAttempts}/{CudaStartMaxAttempts} 次）：{ex.Message}");
                if (_cudaStartAttempts >= CudaStartMaxAttempts)
                    _cudaStartFailed = true;
                return null;
            }
        }
    }

    private void DisableFaultedCudaClient(CudaTcpBatchClient faulted)
    {
        lock (_daemonLock)
        {
            if (!ReferenceEquals(_cudaClient, faulted)) return;
            _cudaStartFailed = true;
            _cudaClient = null;
            try { faulted.Dispose(); } catch { }
            if (_daemon != null)
            {
                Stage3SelfTest.StopDaemon(_port, _daemon);
                _daemon = null;
            }
        }
    }

    public OmegaPrediction Evaluate(in EncodedObservation obs)
    {
        if (_aggregateSingles && TryGetOrStartCudaClient() is { } client)
        {
            try { return client.Evaluate(obs); }
            catch { DisableFaultedCudaClient(client); }
        }
        return _simdFast.Evaluate(obs);
    }

    public OmegaPrediction[] EvaluateBatch(IReadOnlyList<EncodedObservation> batch)
    {
        if (batch.Count == 0) return Array.Empty<OmegaPrediction>();
        if (batch.Count >= CudaBatchThreshold && TryGetOrStartCudaClient() is { } client)
        {
            try
            {
                return client.EvaluateBatch(batch);
            }
            catch
            {
                // 守护进程断开或异常退出时立即熔断清理，杜绝后续每次批推理重复触发本地端口 TCP 超时重连！
                DisableFaultedCudaClient(client);
                return _simdFast.EvaluateBatch(batch);
            }
        }
        return _simdFast.EvaluateBatch(batch);
    }

    public void Dispose()
    {
        lock (_daemonLock)
        {
            _cudaClient?.Dispose();
            _cudaClient = null;
            if (_daemon != null)
            {
                Stage3SelfTest.StopDaemon(_port, _daemon);
                _daemon = null;
            }
        }
        _simdFast.Dispose();
    }

    public static IOmegaInferencer CreateBestAvailable(
        string repoRoot,
        string astBankPath,
        string ckptPath,
        string rnetPath,
        int numCards,
        bool preferCuda = true,
        OmegaEncoder encoder = null,
        CancellationToken cancellation = default)
    {
        var (effectiveCkpt, effectiveRnet, effectiveAst) = EnsurePoolCompatibleWeightsEx(repoRoot, astBankPath, ckptPath, rnetPath, numCards, encoder, cancellation);
        var simd = new NativeSimdInferencer(effectiveRnet);
        string envCuda = Environment.GetEnvironmentVariable("OMEGA_USE_CUDA");
        string scriptPath = Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py");
        // 必须用**适配后**的 AST 词表启动守护进程：旧卡池的 ast 文件卡数对不上，
        // Python 侧会在 c_cnt 校验处直接断连，进而触发熔断静默退回 CPU。
        bool canUseCuda = preferCuda
            && envCuda != "0"
            && !string.IsNullOrEmpty(effectiveCkpt) && File.Exists(effectiveCkpt)
            && !string.IsNullOrEmpty(effectiveAst) && File.Exists(effectiveAst)
            && File.Exists(scriptPath);
        return canUseCuda
            ? new ManagedCudaInferencer(scriptPath, effectiveAst, effectiveCkpt, allowCuda: true, simd)
            : simd;
    }

    public static (string CkptPath, string RnetPath, string AstBankPath) EnsurePoolCompatibleWeightsEx(
        string repoRoot,
        string astBankPath,
        string ckptPath,
        string rnetPath,
        int numCards,
        OmegaEncoder encoder = null,
        CancellationToken cancellation = default)
    {
        // 复用缓存的 .rnet 必须同时满足四条，缺一条就会用上过期/错维/错卡序的权重：
        //   ① 魔数与三个特征维度契约匹配（挡 28->30 这类扩维）；
        //   ② 卡数匹配；
        //   ③ 卡片顺序与当前卡池一致；
        //   ④ 不比源 .pt 旧（.pt 刚被重训过时，旧 .rnet 仍是上一版权重）。
        bool rnetMatches = false;
        if (File.Exists(rnetPath))
        {
            rnetMatches = IsValidCurrentRnet(rnetPath, numCards)
                && IsExactBaseCardOrder(ckptPath, rnetPath, encoder)
                && (!File.Exists(ckptPath)
                    || File.GetLastWriteTimeUtc(rnetPath) >= File.GetLastWriteTimeUtc(ckptPath));
        }
        if (rnetMatches)
            return (ckptPath, rnetPath, astBankPath);

        if (string.IsNullOrEmpty(ckptPath) || !File.Exists(ckptPath))
            throw new InvalidOperationException($"当前卡池共 {numCards} 张卡，与静态模型 {rnetPath} 不一致，且缺少基础 PyTorch 权重 {ckptPath} 无法执行零样本 AST 适配。");

        string workDir = !string.IsNullOrEmpty(astBankPath)
            ? Path.GetDirectoryName(Path.GetFullPath(astBankPath))!
            : Path.Combine(repoRoot, "game", ".omega-work");
        Directory.CreateDirectory(workDir);

        string poolSig = ComputePoolSignature(encoder, astBankPath, numCards);
        string adaptedAst = encoder != null
            ? Path.Combine(workDir, $"adapted_{poolSig}_ast.json")
            : (!string.IsNullOrEmpty(astBankPath) && File.Exists(astBankPath)
                ? astBankPath
                : Path.Combine(workDir, $"adapted_{poolSig}_ast.json"));
        if (encoder != null && !File.Exists(adaptedAst))
            encoder.SaveAstBankJson(adaptedAst);

        // 走到这里说明「静态权重与当前卡池不匹配」。若没有 encoder 可重建词表，
        // 而 astBankPath 仍指向旧卡池文件，它就和适配后的 .rnet 卡数对不上 ——
        // 拿它启动守护进程必然被 c_cnt 校验拒绝。此时宁可明确不带 AST（纯 SIMD），
        // 也不能给守护进程一份错卡数的词表。
        if (encoder == null)
        {
            bool astMatchesTarget = AdaptedAstMatchesCardCount(adaptedAst, numCards);
            if (!astMatchesTarget)
                adaptedAst = null;
        }

        string adaptedRnet = Path.Combine(workDir, $"adapted_{poolSig}.rnet");
        string adaptedCkpt = Path.Combine(workDir, $"adapted_{poolSig}.pt");
        DateTime srcTime = File.GetLastWriteTimeUtc(ckptPath);

        // 复用缓存必须同时满足：文件在、格式是当前 RNET 契约、且不比源 .pt 旧。
        // 只查存在性 + 时间戳是不够的 —— .omega-work 下可能残留旧魔数/旧特征维、
        // 或上一次被中断写了一半的 adapted_*.rnet，直接拿来 new NativeSimdInferencer
        // 会在任务最深处抛 InvalidDataException。
        bool adaptedUsable = File.Exists(adaptedRnet) && File.Exists(adaptedCkpt)
            && IsValidCurrentRnet(adaptedRnet, numCards)
            && File.GetLastWriteTimeUtc(adaptedRnet) >= srcTime;

        if (!adaptedUsable)
        {
            // 重导出必须有可用的 AST 词表：omega_core.py --mode adapt 需要它来确定目标卡池
            // 的卡数与卡序。当 encoder == null 且词表卡数不匹配时，adaptedAst 会是 null ——
            // 若直接把它塞进 ArgumentList，ProcessStartInfo.ArgumentList.Add(null)
            // 会当场抛 ArgumentNullException（不是 Python 报错，而是 C# 侧崩溃）。
            // 这里显式给出可诊断的失败，而不是把 null 传下去。
            if (adaptedAst == null || !File.Exists(adaptedAst))
                throw new InvalidOperationException(
                    $"跨卡池零样本适配需要目标卡池的 OmegaEncoder 或卡数匹配的 astBankPath（目标 {numCards} 张卡）。" +
                    $"当前 astBankPath=\"{astBankPath}\" 与目标卡池不匹配，且未提供 encoder，无法重建 AST 词表。");

            string scriptPath = Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py");
            Stage3SelfTest.RunPython([
                scriptPath,
                "--mode", "adapt",
                "--ast-bank", adaptedAst,
                "--ckpt", ckptPath,
                "--out-ckpt", adaptedCkpt,
                "--rnet", adaptedRnet
            ], cancellation);
        }
        // 适配后的 AST 词表必须一起返回：CUDA 守护进程按 ast-bank 决定 num_cards，
        // 沿用旧卡池的 ast 文件会让它在收到新卡池 c_cnt 时校验失败并立即断连（静默退回 CPU）。
        return (adaptedCkpt, adaptedRnet, adaptedAst);
    }

    /// <summary>兼容旧调用点：只取权重路径。</summary>
    public static (string CkptPath, string RnetPath) EnsurePoolCompatibleWeights(
        string repoRoot, string astBankPath, string ckptPath, string rnetPath, int numCards,
        OmegaEncoder encoder = null, CancellationToken cancellation = default)
    {
        var (ckpt, rnet, _) = EnsurePoolCompatibleWeightsEx(repoRoot, astBankPath, ckptPath, rnetPath, numCards, encoder, cancellation);
        return (ckpt, rnet);
    }

    /// <summary>
    /// 判断 .rnet 是否是「当前代码能正确读取」的格式：魔数必须是 RNETv211，
    /// 卡数必须匹配，且三个特征维度必须与编译期常量逐一相等。
    /// 只比卡数是不够的 —— 特征扩维后卡数不变，但后续所有张量都会字节错位。
    /// </summary>
    /// <param name="expectedNumCards">期望卡数；传 -1 表示只校验格式与特征维度契约，不比对卡数。</param>
    internal static bool IsValidCurrentRnet(string rnetPath, int expectedNumCards)
    {
        if (string.IsNullOrEmpty(rnetPath) || !File.Exists(rnetPath)) return false;
        try
        {
            using var fs = File.OpenRead(rnetPath);
            using var br = new BinaryReader(fs);
            if (fs.Length < 8 + 7 * 4) return false;
            string magic = new string(br.ReadChars(8));
            if (magic != "RNETv211") return false;
            int cards = br.ReadInt32();
            br.ReadInt32();     // d_model
            br.ReadInt32();     // n_heads
            br.ReadInt32();     // n_layers
            int fDim = br.ReadInt32();
            int aDim = br.ReadInt32();
            int sDim = br.ReadInt32();
            return (expectedNumCards < 0 || cards == expectedNumCards)
                && fDim == OmegaEncoder.EntityFeatureDim
                && aDim == OmegaEncoder.ActionFeatureDim
                && sDim == OmegaEncoder.EntityFeatureDim - OmegaEncoder.SlotFeatStart;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>该 AST 词表文件里的卡片数是否等于目标卡数（不足或多余都算不匹配）。</summary>
    private static bool AdaptedAstMatchesCardCount(string astPath, int numCards)
    {
        if (string.IsNullOrEmpty(astPath) || !File.Exists(astPath)) return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(astPath));
            return doc.RootElement.TryGetProperty("cards", out var cards)
                && cards.ValueKind == System.Text.Json.JsonValueKind.Array
                && cards.GetArrayLength() == numCards;
        }
        catch { return false; }
    }

    internal static bool IsExactBaseCardOrder(string ckptPath, string rnetPath, OmegaEncoder encoder)
    {
        if (encoder == null) return true;
        string dir = Path.GetDirectoryName(Path.GetFullPath(!string.IsNullOrEmpty(ckptPath) ? ckptPath : rnetPath))!;
        // 优先按 .pt 基名找配套词表：train_omega.py 是按 {ckpt_stem}_base_vocab.json 写出的。
        // 硬编码单一文件名会让权重改名（如 standard_omega.pt）后找不到配套词表，
        // 进而误判为「卡序不一致」而白跑一次跨域 adapt。
        string baseMeta = null;
        if (!string.IsNullOrEmpty(ckptPath))
            baseMeta = Path.Combine(dir, Path.GetFileNameWithoutExtension(ckptPath) + "_base_vocab.json");
        if (string.IsNullOrEmpty(baseMeta) || !File.Exists(baseMeta))
        {
            var stemMeta = Path.Combine(dir, "sv2_01_base_vocab.json");
            baseMeta = File.Exists(stemMeta) ? stemMeta : null;
        }
        if (baseMeta == null) return true;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(baseMeta));
            if (!doc.RootElement.TryGetProperty("baseCardIds", out var arr) || arr.GetArrayLength() != encoder.NumCards)
                return false;
            int idx = 0;
            foreach (var el in arr.EnumerateArray())
                if (el.GetInt32() != encoder.IndexToCardId[idx++])
                    return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string ComputePoolSignature(OmegaEncoder encoder, string astBankPath, int numCards)
    {
        string raw = encoder != null
            ? string.Join(",", encoder.IndexToCardId)
            : $"{numCards}:{astBankPath}";
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }

    internal static int PickFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
