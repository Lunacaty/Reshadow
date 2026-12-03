using System;
using System.Buffers;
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

internal enum OmegaOutput { Full = 0, Value = 1, Policy = 2 }

internal interface IOmegaInferencer : IDisposable
{
    int NumCards { get; }
    string BackendName { get; }
    string WeightFingerprint => throw new NotSupportedException("This predictor has no frozen weight identity.");
    OmegaPrediction Evaluate(in EncodedObservation obs);
    OmegaPrediction[] EvaluateBatch(IReadOnlyList<EncodedObservation> batch);
    Task<OmegaPrediction> EvaluateAsync(EncodedObservation obs) => Task.FromResult(Evaluate(obs));
    Task<OmegaPrediction[]> EvaluateBatchAsync(IReadOnlyList<EncodedObservation> batch) => Task.FromResult(EvaluateBatch(batch));
    Task<OmegaPrediction> EvaluateAsync(EncodedObservation obs, OmegaOutput output) => EvaluateAsync(obs);
    Task<OmegaPrediction[]> EvaluateBatchAsync(IReadOnlyList<EncodedObservation> batch, OmegaOutput output) => EvaluateBatchAsync(batch);
}

internal sealed record OmegaInferenceCounters(long CudaItems, long SimdItems, long CudaFaults,
    int InFlightLimit = 0, int PeakInFlight = 0, long ReservedPayloadByteLimit = 0);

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
    public bool IsV2 { get; }
    public int FfnDim { get; }
    public int ActionHeads { get; }
    public int DeckQueries { get; }
    public string BackendName => $"NativeSIMD(v{(IsV2 ? 2 : 1)},d={ModelDim},L={NumLayers})";
    public string WeightFingerprint { get; }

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
        public float[] QNormGamma, KNormGamma; // V2 QK-Norm [headDim]
        public float[] Wo, Bo;             // [D * D], [D]
        public float[] Ln2Gamma, Ln2Beta;
        public float[] FfnW1, FfnB1;       // V1 [2D * D], [2D]
        public float[] FfnW2, FfnB2;       // V1 [D * 2D], [D]
        public float[] FfnGateW, FfnGateB; // V2 SwiGLU [FfnDim * D]
        public float[] FfnUpW, FfnUpB;     // V2 SwiGLU [FfnDim * D]
        public float[] FfnDownW, FfnDownB; // V2 SwiGLU [D * FfnDim]
        public float[] AdaW, AdaB;         // V3 AdaLN Conditioned RMSNorm [2D * D], [2D]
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
    private readonly float[] _belObsW, _belObsWT, _belObsB; // [D * NumCards], pre-transposed [NumCards * D], [D]
    private readonly float[] _belHidW, _belHidB;           // [D * 2D], [D]
    private readonly float[] _belDeckW, _belDeckB;         // [NumCards * D], [NumCards]
    private readonly float[] _belSlotFeatW, _belSlotFeatB; // [D * SlotFeatDim], [D]

    // V2 Extensions: SemanticBeliefV2 + DeckAttentionPool + ActionSetAttention
    private readonly float[] _belSemProjW, _belSemProjB;
    private readonly float[] _belCtxProjW, _belCtxProjB;
    private readonly float[] _deckQueries;                 // [DeckQueries * D]
    private readonly float[] _deckOutProjW, _deckOutProjB; // [D * (DeckQueries * D)]
    private readonly float[] _actAttnNormGamma;
    private readonly float[] _actAttnWqkv, _actAttnBqkv;
    private readonly float[] _actAttnQNorm, _actAttnKNorm;
    private readonly float[] _actAttnWo, _actAttnBo;
    private readonly float _actAttnGate;
    // V3 AdaLN Conditioned RMSNorm + V3.2 Bilinear src*dst + V3.3 zone_emb
    public bool HasAdaLn { get; }
    public bool HasBilinear { get; }
    public bool HasZoneEmb { get; }
    private readonly float[] _condProjW, _condProjB;         // [D * EntityFeatureDim], [D]
    private readonly float[] _biScale;                       // [D]
    private readonly float[] _zoneEmb;                       // [16 * D]

    private readonly bool[] _cardIsToken;   // [NumCards]
    private readonly bool[] _zeroShotMasked; // [NumCards] 可选零样本留出候选屏蔽（与 Python zero_shot_mask 严格一致）
    private readonly byte[] _cardClan;      // [NumCards] 0..7，0 = 中立
    internal static int SlotFeatDim => OmegaEncoder.EntityFeatureDim - OmegaEncoder.SlotFeatStart;

    private sealed class ThreadScratch(int numCards, int d, int maxTok, int ffnDim, int deckQueries)
    {
        public readonly float[] ObsFloat = new float[numCards];
        public readonly float[] ObsSem = new float[d];
        public readonly float[] BelObs = new float[d];
        public readonly float[] BelExtra = new float[d];
        public readonly float[] BelIn = new float[2 * d];
        public readonly float[] BelHid = new float[d];
        public readonly float[] DeckPostLogits = new float[numCards];
        public readonly float[] MyDeckVec = new float[d];
        public readonly float[] DeckPooled = new float[Math.Max(1, deckQueries) * d];
        public readonly float[] DeckScores = new float[numCards];
        public readonly float[] Slot4 = new float[SlotFeatDim];
        public readonly float[] SlotQuery = new float[d];
        public readonly float[] SlotLogits = new float[numCards];
        public readonly float[] X = new float[maxTok * d];
        public readonly float[] NormBuf = new float[maxTok * d];
        public readonly float[] Qkv = new float[maxTok * 3 * d];
        public readonly float[] AttnOut = new float[maxTok * d];
        public readonly float[] ProjOut = new float[d];
        public readonly float[] FfnMid = new float[Math.Max(2 * d, ffnDim)];
        public readonly float[] FfnUp = new float[Math.Max(2 * d, ffnDim)];
        public float[] Scores = new float[Math.Max(maxTok, OmegaEncoder.MaxActions)];
        public readonly float[] StateSummary = new float[2 * d];
        public readonly float[] WdlHid = new float[d];
        public readonly float[] WdlLogits = new float[3];
        public readonly float[] SrcCache = new float[maxTok * d];
        public readonly float[] DstCache = new float[maxTok * d];
        public readonly float[] CtxVec = new float[d];
        public readonly float[] ActVec = new float[d];
        public readonly float[] SumVec = new float[d];
        public float[] JointActs = new float[OmegaEncoder.MaxActions * d];
        public float[] ActNorm = new float[OmegaEncoder.MaxActions * d];
        public float[] ActQkv = new float[OmegaEncoder.MaxActions * 3 * d];
        public float[] ActAttnOut = new float[OmegaEncoder.MaxActions * d];
        public readonly float[] PolHid = new float[d / 2];
        public readonly float[] CondVec = new float[d];
        public readonly float[] AdaBuf = new float[2 * d];
        public readonly float[] EffGamma1 = new float[d];
        public readonly float[] EffGamma2 = new float[d];

        public void EnsureActionCapacity(int actN, int dim)
        {
            if (actN > Scores.Length) Scores = new float[actN];
            if (actN * dim > JointActs.Length)
            {
                JointActs = new float[actN * dim];
                ActNorm = new float[actN * dim];
                ActQkv = new float[actN * 3 * dim];
                ActAttnOut = new float[actN * dim];
            }
        }
    }

    private readonly ThreadLocal<ThreadScratch> _scratch;

    public NativeSimdInferencer(string rnetFilePath, IReadOnlyCollection<int> maskedZeroShotIndices = null)
    {
        WeightFingerprint = OmegaResearchRun.HashFile(rnetFilePath);
        using var fs = File.OpenRead(rnetFilePath);
        using var br = new BinaryReader(fs);
        string magic = new string(br.ReadChars(8));
        if (magic != "RNETv211" && magic != "RNETv212" && magic != "RNETv213" && magic != "RNETv214" && magic != "RNETv215")
            throw new InvalidDataException(
                $"不支持的模型权重头：{magic}（期望 RNETv211..215）。请重新执行导出。");
        IsV2 = magic == "RNETv212" || magic == "RNETv213" || magic == "RNETv214" || magic == "RNETv215";
        HasAdaLn = magic == "RNETv213" || magic == "RNETv214" || magic == "RNETv215";
        HasBilinear = magic == "RNETv214" || magic == "RNETv215";
        HasZoneEmb = magic == "RNETv215";

        NumCards = br.ReadInt32();
        ModelDim = br.ReadInt32();
        NumHeads = br.ReadInt32();
        NumLayers = br.ReadInt32();
        int fDim = br.ReadInt32();
        int aDim = br.ReadInt32();
        int slotFeatDim = br.ReadInt32();
        int d = ModelDim;
        if (IsV2)
        {
            FfnDim = br.ReadInt32();
            ActionHeads = br.ReadInt32();
            DeckQueries = br.ReadInt32();
        }
        else
        {
            FfnDim = 2 * d;
            ActionHeads = 4;
            DeckQueries = 1;
        }

        if (fDim != OmegaEncoder.EntityFeatureDim)
            throw new InvalidDataException(
                $"RNET 特征维度不匹配：文件 {fDim}，当前代码 {OmegaEncoder.EntityFeatureDim}。请重新训练并导出权重。");
        if (aDim != OmegaEncoder.ActionFeatureDim)
            throw new InvalidDataException(
                $"RNET 动作特征维度不匹配：文件 {aDim}，当前代码 {OmegaEncoder.ActionFeatureDim}。请重新训练并导出权重。");
        if (slotFeatDim != SlotFeatDim)
            throw new InvalidDataException(
                $"RNET 暗牌槽位特征维度不匹配：文件 {slotFeatDim}，当前代码 {SlotFeatDim}。请重新训练并导出权重。");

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
        if (maskedZeroShotIndices != null && maskedZeroShotIndices.Count > 0)
        {
            _zeroShotMasked = new bool[NumCards];
            foreach (int zi in maskedZeroShotIndices)
                if (zi >= 0 && zi < NumCards) _zeroShotMasked[zi] = true;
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

        int headDim = d / NumHeads;
        _layers = new TransformerBlockWeights[NumLayers];
        if (IsV2)
        {
            for (int i = 0; i < NumLayers; i++)
            {
                _layers[i] = new TransformerBlockWeights
                {
                    Ln1Gamma = ReadVec(d),
                    Wqkv = ReadVec(3 * d * d), Bqkv = ReadVec(3 * d),
                    QNormGamma = ReadVec(headDim), KNormGamma = ReadVec(headDim),
                    Wo = ReadVec(d * d), Bo = ReadVec(d),
                    Ln2Gamma = ReadVec(d),
                    FfnGateW = ReadVec(FfnDim * d), FfnGateB = ReadVec(FfnDim),
                    FfnUpW = ReadVec(FfnDim * d), FfnUpB = ReadVec(FfnDim),
                    FfnDownW = ReadVec(d * FfnDim), FfnDownB = ReadVec(d),
                };
            }
            _finalLnGamma = ReadVec(d);
        }
        else
        {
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
        }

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
        // 232.md 维度7 优化：加载时预转置 _belObsW -> [NumCards * D]，稀疏累加走连续 SIMD 访存，消除 Cache Miss
        _belObsWT = new float[NumCards * d];
        for (int r = 0; r < d; r++)
            for (int c = 0; c < NumCards; c++)
                _belObsWT[c * d + r] = _belObsW[r * NumCards + c];
        _belHidW = ReadVec(d * 2 * d); _belHidB = ReadVec(d);
        _belDeckW = ReadVec(NumCards * d); _belDeckB = ReadVec(NumCards);
        _belSlotFeatW = ReadVec(d * SlotFeatDim); _belSlotFeatB = ReadVec(d);
        _pureAstFullNormCardEmb = ReadVec(NumCards * d);

        if (IsV2)
        {
            int actHeadDim = d / ActionHeads;
            _belSemProjW = ReadVec(d * d); _belSemProjB = ReadVec(d);
            _belCtxProjW = ReadVec(d * fDim); _belCtxProjB = ReadVec(d);
            _deckQueries = ReadVec(DeckQueries * d);
            _deckOutProjW = ReadVec(d * DeckQueries * d); _deckOutProjB = ReadVec(d);
            _actAttnNormGamma = ReadVec(d);
            _actAttnWqkv = ReadVec(3 * d * d); _actAttnBqkv = ReadVec(3 * d);
            _actAttnQNorm = ReadVec(actHeadDim); _actAttnKNorm = ReadVec(actHeadDim);
            _actAttnWo = ReadVec(d * d); _actAttnBo = ReadVec(d);
            _actAttnGate = ReadVec(1)[0];
            if (HasAdaLn)
            {
                _condProjW = ReadVec(d * fDim); _condProjB = ReadVec(d);
                for (int i = 0; i < NumLayers; i++)
                {
                    _layers[i].AdaW = ReadVec(2 * d * d);
                    _layers[i].AdaB = ReadVec(2 * d);
                }
            }
            if (HasBilinear)
            {
                _biScale = ReadVec(d);
            }
            if (HasZoneEmb)
            {
                _zoneEmb = ReadVec(16 * d);
            }
        }

        if (fs.Position != fs.Length)
            throw new InvalidDataException(
                $"RNET 文件尾部存在 {fs.Length - fs.Position} 个未消费字节，格式与当前读取端不匹配。");

        _scratch = new ThreadLocal<ThreadScratch>(() => new ThreadScratch(NumCards, d, OmegaEncoder.MaxEntityTokens, FfnDim, DeckQueries));
    }

    public OmegaPrediction[] EvaluateBatch(IReadOnlyList<EncodedObservation> batch)
    {
        var res = new OmegaPrediction[batch.Count];
        for (int i = 0; i < batch.Count; i++)
            res[i] = Evaluate(batch[i]);
        return res;
    }

    public Task<OmegaPrediction> EvaluateAsync(EncodedObservation obs, OmegaOutput output)
        => Task.FromResult(Evaluate(obs, output));

    public Task<OmegaPrediction[]> EvaluateBatchAsync(IReadOnlyList<EncodedObservation> batch, OmegaOutput output)
    {
        var res = new OmegaPrediction[batch.Count];
        for (int i = 0; i < batch.Count; i++)
            res[i] = Evaluate(batch[i], output);
        return Task.FromResult(res);
    }

    public OmegaPrediction Evaluate(in EncodedObservation obs) => Evaluate(obs, OmegaOutput.Full);

    public OmegaPrediction Evaluate(in EncodedObservation obs, OmegaOutput output)
    {
        using var timing = OmegaTiming.Begin("simd-inference");
        var sc = _scratch.Value!;
        int d = ModelDim;
        int maxTok = OmegaEncoder.MaxEntityTokens;
        int fDim = OmegaEncoder.EntityFeatureDim;
        int aDim = OmegaEncoder.ActionFeatureDim;

        // 1. OpponentBeliefNet (+ V2 AST semantic pooling & global context)
        // 231/232.md 维度5/7 优化：ObservedOppBag 稀疏度 >95%，按预转置 _belObsWT 连续 SIMD 累加
        Array.Copy(_belObsB, 0, sc.BelObs, 0, d);
        var belObsSpan = sc.BelObs.AsSpan(0, d);
        for (int c = 0; c < NumCards; c++)
        {
            int cnt = obs.ObservedOppBag[c];
            if (cnt <= 0) continue;
            SimdOps.AddScaled(belObsSpan, _belObsWT.AsSpan(c * d, d), cnt / 3f);
        }
        if (IsV2)
        {
            Array.Clear(sc.ObsSem, 0, d);
            float obsCnt = 0f;
            for (int c = 0; c < NumCards; c++)
            {
                int cnt = obs.ObservedOppBag[c];
                if (cnt <= 0) continue;
                obsCnt += cnt;
                var aSpan = _astOnlyCardEmb.AsSpan(c * d, d);
                SimdOps.AddScaled(sc.ObsSem.AsSpan(0, d), aSpan, cnt);
            }
            if (obsCnt > 0f)
            {
                SimdOps.ScaleInPlace(sc.ObsSem.AsSpan(0, d), 1f / obsCnt);
            }
            Linear(_belSemProjW, _belSemProjB, sc.ObsSem, sc.BelExtra, d, d);
            SimdOps.Add(sc.BelObs, sc.BelExtra, sc.BelObs);
            LinearSpan(_belCtxProjW, _belCtxProjB, obs.EntityFeatures.AsSpan(0, fDim), sc.BelExtra, d, fDim);
            SimdOps.Add(sc.BelObs, sc.BelExtra, sc.BelObs);
        }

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
            if (_cardIsToken[c] || (_zeroShotMasked != null && _zeroShotMasked[c]))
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
        if (IsV2)
        {
            bool anyDeck = false;
            for (int c = 0; c < NumCards; c++) if (obs.OwnDeckBag[c] > 0) { anyDeck = true; break; }
            if (anyDeck)
            {
                float invSqrtD = 1f / MathF.Sqrt(d);
                for (int q = 0; q < DeckQueries; q++)
                {
                    var qVec = _deckQueries.AsSpan(q * d, d);
                    float maxS = -1e9f;
                    for (int c = 0; c < NumCards; c++)
                    {
                        int cnt = obs.OwnDeckBag[c];
                        if (cnt <= 0) { sc.DeckScores[c] = -1e9f; continue; }
                        float s = SimdOps.Dot(qVec, _fullCardEmb.AsSpan(c * d, d)) * invSqrtD + MathF.Log(1f + cnt);
                        sc.DeckScores[c] = s;
                        if (s > maxS) maxS = s;
                    }
                    float sumW = 0f;
                    for (int c = 0; c < NumCards; c++)
                    {
                        if (obs.OwnDeckBag[c] <= 0) { sc.DeckScores[c] = 0f; continue; }
                        float w = MathF.Exp(sc.DeckScores[c] - maxS);
                        sc.DeckScores[c] = w;
                        sumW += w;
                    }
                    float invW = sumW > 0f ? 1f / sumW : 0f;
                    var pDst = sc.DeckPooled.AsSpan(q * d, d);
                    pDst.Clear();
                    for (int c = 0; c < NumCards; c++)
                    {
                        float w = sc.DeckScores[c] * invW;
                        if (w <= 0f) continue;
                        var cSpan = _fullCardEmb.AsSpan(c * d, d);
                        SimdOps.AddScaled(pDst, cSpan, w);
                    }
                }
                Linear(_deckOutProjW, _deckOutProjB, sc.DeckPooled, sc.MyDeckVec, d, DeckQueries * d);
            }
        }
        else
        {
            int deckTotal = 0;
            for (int c = 0; c < NumCards; c++)
            {
                int cnt = obs.OwnDeckBag[c];
                if (cnt <= 0) continue;
                deckTotal += cnt;
                var cardSpan = _fullCardEmb.AsSpan(c * d, d);
                SimdOps.AddScaled(sc.MyDeckVec.AsSpan(0, d), cardSpan, cnt);
            }
            if (deckTotal > 0)
            {
                SimdOps.ScaleInPlace(sc.MyDeckVec.AsSpan(0, d), 1f / deckTotal);
            }
        }

        Span<float> fBuf = stackalloc float[fDim];
        for (int t = 0; t < activeLen; t++)
        {
            if (obs.PadMask[t]) continue;
            var dst = sc.X.AsSpan(t * d, d);
            var fSpan = obs.EntityFeatures.AsSpan(t * fDim, fDim);
            if (HasZoneEmb)
            {
                int zId = Math.Clamp((int)MathF.Round(fSpan[0]), 0, 15);
                fSpan.CopyTo(fBuf);
                fBuf[0] = 0f;
                LinearSpan(_featProjW, _featProjB, fBuf, dst, d, fDim);
                SimdOps.Add(dst, _zoneEmb.AsSpan(zId * d, d), dst);
            }
            else
            {
                LinearSpan(_featProjW, _featProjB, fSpan, dst, d, fDim);
            }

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
                float invSqrtD = 1f / MathF.Sqrt(d);
                for (int c = 0; c < NumCards; c++)
                {
                    if (deckPosterior[c] < 0.02f) { sc.SlotLogits[c] = -1e9f; continue; }
                    float dot = SimdOps.Dot(sc.SlotQuery, _astOnlyCardEmb.AsSpan(c * d, d)) * invSqrtD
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
                        SimdOps.AddScaled(dst, cVec, prob);
                    }
                }
            }
        }

        // 3. Pre-LN Multi-Head Transformer Backbone (+ V3 AdaLN Conditioned RMSNorm)
        int headDim = d / NumHeads;
        float scale = 1f / MathF.Sqrt(headDim);
        if (HasAdaLn)
        {
            LinearSpan(_condProjW, _condProjB, obs.EntityFeatures.AsSpan(0, fDim), sc.CondVec, d, fDim);
            int cOff = Math.Clamp((int)obs.OpponentClanIdx, 0, 7) * d;
            for (int i = 0; i < d; i++)
                sc.CondVec[i] = Silu(sc.CondVec[i] + _clanEmb[cOff + i]);
        }

        for (int l = 0; l < NumLayers; l++)
        {
            var lw = _layers[l];
            float[] ln1G = lw.Ln1Gamma;
            float[] ln2G = lw.Ln2Gamma;
            if (HasAdaLn)
            {
                LinearSpan(lw.AdaW, lw.AdaB, sc.CondVec, sc.AdaBuf, 2 * d, d);
                for (int i = 0; i < d; i++)
                {
                    sc.EffGamma1[i] = lw.Ln1Gamma[i] * (1f + sc.AdaBuf[i]);
                    sc.EffGamma2[i] = lw.Ln2Gamma[i] * (1f + sc.AdaBuf[d + i]);
                }
                ln1G = sc.EffGamma1;
                ln2G = sc.EffGamma2;
            }
            for (int t = 0; t < activeLen; t++)
            {
                if (obs.PadMask[t]) continue;
                if (IsV2)
                    RmsNorm(sc.X.AsSpan(t * d, d), ln1G, sc.NormBuf.AsSpan(t * d, d));
                else
                    LayerNorm(sc.X.AsSpan(t * d, d), lw.Ln1Gamma, lw.Ln1Beta, sc.NormBuf.AsSpan(t * d, d));
            }

            for (int t = 0; t < activeLen; t++)
            {
                if (obs.PadMask[t]) continue;
                LinearSpan(lw.Wqkv, lw.Bqkv, sc.NormBuf.AsSpan(t * d, d), sc.Qkv.AsSpan(t * 3 * d, 3 * d), 3 * d, d);
                if (IsV2)
                {
                    for (int h = 0; h < NumHeads; h++)
                    {
                        int hOff = h * headDim;
                        var qS = sc.Qkv.AsSpan(t * 3 * d + hOff, headDim);
                        var kS = sc.Qkv.AsSpan(t * 3 * d + d + hOff, headDim);
                        RmsNorm(qS, lw.QNormGamma, qS);
                        RmsNorm(kS, lw.KNormGamma, kS);
                    }
                }
            }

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
                        SimdOps.AddScaled(outSpan, vSpan, w);
                    }
                }
            }

            for (int t = 0; t < activeLen; t++)
            {
                if (obs.PadMask[t]) continue;
                LinearSpan(lw.Wo, lw.Bo, sc.AttnOut.AsSpan(t * d, d), sc.ProjOut, d, d);
                var xSpan = sc.X.AsSpan(t * d, d);
                SimdOps.Add(xSpan, sc.ProjOut, xSpan);

                if (IsV2)
                {
                    RmsNorm(xSpan, ln2G, sc.NormBuf.AsSpan(t * d, d));
                    LinearSiLU(lw.FfnGateW, lw.FfnGateB, sc.NormBuf.AsSpan(t * d, d), sc.FfnMid.AsSpan(0, FfnDim), FfnDim, d);
                    LinearSpan(lw.FfnUpW, lw.FfnUpB, sc.NormBuf.AsSpan(t * d, d), sc.FfnUp.AsSpan(0, FfnDim), FfnDim, d);
                    SimdOps.MulInPlace(sc.FfnMid.AsSpan(0, FfnDim), sc.FfnUp.AsSpan(0, FfnDim));
                    LinearSpan(lw.FfnDownW, lw.FfnDownB, sc.FfnMid.AsSpan(0, FfnDim), sc.ProjOut, d, FfnDim);
                }
                else
                {
                    LayerNorm(xSpan, lw.Ln2Gamma, lw.Ln2Beta, sc.NormBuf.AsSpan(t * d, d));
                    LinearGeluSpan(lw.FfnW1, lw.FfnB1, sc.NormBuf.AsSpan(t * d, d), sc.FfnMid, 2 * d, d);
                    LinearSpan(lw.FfnW2, lw.FfnB2, sc.FfnMid, sc.ProjOut, d, 2 * d);
                }
                SimdOps.Add(xSpan, sc.ProjOut, xSpan);
            }
        }

        for (int t = 0; t < activeLen; t++)
        {
            if (obs.PadMask[t]) continue;
            if (IsV2)
                RmsNorm(sc.X.AsSpan(t * d, d), _finalLnGamma, sc.X.AsSpan(t * d, d));
            else
                LayerNorm(sc.X.AsSpan(t * d, d), _finalLnGamma, _finalLnBeta, sc.X.AsSpan(t * d, d));
        }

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

        // 232.md 维度7 优化：Value-only 请求直接短路返回，跳过全部策略头投影与 O(K^2) ActionSetAttention
        if (output == OmegaOutput.Value)
            return new OmegaPrediction(Array.Empty<float>(), lossP, drawP, winP, winScore, Array.Empty<float>(), Array.Empty<float>(), Array.Empty<short>());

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
        if (IsV2 && actN > 0)
        {
            sc.EnsureActionCapacity(actN, d);
            for (int a = 0; a < actN; a++)
            {
                if (!obs.LegalActionMask[a]) continue;
                int sIdx = Math.Clamp((int)obs.ActionSrcTokens[a], 0, activeLen - 1);
                int dIdx = Math.Clamp((int)obs.ActionDstTokens[a], 0, activeLen - 1);
                int kIdx = Math.Clamp((int)obs.ActionKinds[a], 0, 15);
                LinearSpan(_actFeatProjW, _actFeatProjB, obs.ActionFeatures.AsSpan(a * aDim, aDim), sc.ActVec, d, aDim);
                var sSpan = sc.SrcCache.AsSpan(sIdx * d, d);
                var dSpan = sc.DstCache.AsSpan(dIdx * d, d);
                var kSpan = _kindEmb.AsSpan(kIdx * d, d);
                var jDst = sc.JointActs.AsSpan(a * d, d);
                if (HasBilinear)
                {
                    for (int i = 0; i < d; i++)
                        jDst[i] = Silu(sSpan[i] + dSpan[i] + sSpan[i] * dSpan[i] * _biScale[i] + kSpan[i] + sc.ActVec[i] + sc.CtxVec[i]);
                }
                else
                {
                    for (int i = 0; i < d; i++)
                        jDst[i] = Silu(sSpan[i] + dSpan[i] + kSpan[i] + sc.ActVec[i] + sc.CtxVec[i]);
                }
            }

            // V2 ActionSetAttention over legal actions
            int actHeadDim = d / ActionHeads;
            float actScale = 1f / MathF.Sqrt(actHeadDim);
            for (int a = 0; a < actN; a++)
            {
                if (!obs.LegalActionMask[a]) continue;
                RmsNorm(sc.JointActs.AsSpan(a * d, d), _actAttnNormGamma, sc.ActNorm.AsSpan(a * d, d));
                LinearSpan(_actAttnWqkv, _actAttnBqkv, sc.ActNorm.AsSpan(a * d, d), sc.ActQkv.AsSpan(a * 3 * d, 3 * d), 3 * d, d);
                for (int h = 0; h < ActionHeads; h++)
                {
                    int hOff = h * actHeadDim;
                    var qS = sc.ActQkv.AsSpan(a * 3 * d + hOff, actHeadDim);
                    var kS = sc.ActQkv.AsSpan(a * 3 * d + d + hOff, actHeadDim);
                    RmsNorm(qS, _actAttnQNorm, qS);
                    RmsNorm(kS, _actAttnKNorm, kS);
                }
            }
            Array.Clear(sc.ActAttnOut, 0, actN * d);
            for (int h = 0; h < ActionHeads; h++)
            {
                int hOff = h * actHeadDim;
                for (int qi = 0; qi < actN; qi++)
                {
                    if (!obs.LegalActionMask[qi]) continue;
                    var qSpan = sc.ActQkv.AsSpan(qi * 3 * d + hOff, actHeadDim);
                    float maxS = -1e9f;
                    for (int ki = 0; ki < actN; ki++)
                    {
                        if (!obs.LegalActionMask[ki]) { sc.Scores[ki] = -1e9f; continue; }
                        float s = SimdOps.Dot(qSpan, sc.ActQkv.AsSpan(ki * 3 * d + d + hOff, actHeadDim)) * actScale;
                        sc.Scores[ki] = s;
                        if (s > maxS) maxS = s;
                    }
                    float sumS = 0f;
                    for (int ki = 0; ki < actN; ki++)
                    {
                        if (!obs.LegalActionMask[ki]) { sc.Scores[ki] = 0f; continue; }
                        float e = MathF.Exp(sc.Scores[ki] - maxS);
                        sc.Scores[ki] = e;
                        sumS += e;
                    }
                    float invS = sumS > 0 ? 1f / sumS : 0f;
                    var outSpan = sc.ActAttnOut.AsSpan(qi * d + hOff, actHeadDim);
                    for (int ki = 0; ki < actN; ki++)
                    {
                        float w = sc.Scores[ki] * invS;
                        if (w < 1e-6f) continue;
                        var vSpan = sc.ActQkv.AsSpan(ki * 3 * d + 2 * d + hOff, actHeadDim);
                        SimdOps.AddScaled(outSpan, vSpan, w);
                    }
                }
            }
            for (int a = 0; a < actN; a++)
            {
                if (!obs.LegalActionMask[a]) { polLogits[a] = -1e9f; continue; }
                LinearSpan(_actAttnWo, _actAttnBo, sc.ActAttnOut.AsSpan(a * d, d), sc.ProjOut, d, d);
                var jSpan = sc.JointActs.AsSpan(a * d, d);
                for (int i = 0; i < d; i++) sc.SumVec[i] = jSpan[i] + _actAttnGate * sc.ProjOut[i];
                LinearSiLU(_polHidW, _polHidB, sc.SumVec, sc.PolHid, halfD, d);
                polLogits[a] = SimdOps.Dot(sc.PolHid, _polOutW) + _polOutB;
            }
        }
        else
        {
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
        }

        if (output == OmegaOutput.Policy)
            return new OmegaPrediction(polLogits, float.NaN, float.NaN, float.NaN, float.NaN, [], [], []);
        return new OmegaPrediction(polLogits, lossP, drawP, winP, winScore, deckPosterior, slotTopScore, slotTopIdx);
    }

    private static void Linear(float[] w, float[] b, ReadOnlySpan<float> x, Span<float> y, int outDim, int inDim)
        => LinearSpan(w, b, x, y, outDim, inDim);

    private static void LinearSpan(float[] w, float[] b, ReadOnlySpan<float> x, Span<float> y, int outDim, int inDim)
    {
        int o = 0;
        if (Vector.IsHardwareAccelerated && inDim >= Vector<float>.Count)
        {
            int vecLen = (inDim / Vector<float>.Count) * Vector<float>.Count;
            var vx = MemoryMarshal.Cast<float, Vector<float>>(x.Slice(0, vecLen));
            int vCount = vx.Length;
            // 4-row 寄存器分块：一次加载 vx[v] 复用计算 4 行输出，减少 4x 输入访存
            for (; o + 3 < outDim; o += 4)
            {
                int r0 = o * inDim, r1 = (o + 1) * inDim, r2 = (o + 2) * inDim, r3 = (o + 3) * inDim;
                var w0 = MemoryMarshal.Cast<float, Vector<float>>(w.AsSpan(r0, vecLen));
                var w1 = MemoryMarshal.Cast<float, Vector<float>>(w.AsSpan(r1, vecLen));
                var w2 = MemoryMarshal.Cast<float, Vector<float>>(w.AsSpan(r2, vecLen));
                var w3 = MemoryMarshal.Cast<float, Vector<float>>(w.AsSpan(r3, vecLen));
                var a0 = Vector<float>.Zero;
                var a1 = Vector<float>.Zero;
                var a2 = Vector<float>.Zero;
                var a3 = Vector<float>.Zero;
                for (int v = 0; v < vCount; v++)
                {
                    var xv = vx[v];
                    a0 += w0[v] * xv;
                    a1 += w1[v] * xv;
                    a2 += w2[v] * xv;
                    a3 += w3[v] * xv;
                }
                float s0 = Vector.Sum(a0) + b[o];
                float s1 = Vector.Sum(a1) + b[o + 1];
                float s2 = Vector.Sum(a2) + b[o + 2];
                float s3 = Vector.Sum(a3) + b[o + 3];
                for (int i = vecLen; i < inDim; i++)
                {
                    float xi = x[i];
                    s0 += w[r0 + i] * xi;
                    s1 += w[r1 + i] * xi;
                    s2 += w[r2 + i] * xi;
                    s3 += w[r3 + i] * xi;
                }
                y[o] = s0;
                y[o + 1] = s1;
                y[o + 2] = s2;
                y[o + 3] = s3;
            }
        }
        for (; o < outDim; o++)
            y[o] = SimdOps.Dot(w.AsSpan(o * inDim, inDim), x) + b[o];
    }

    private static void LinearSiLU(float[] w, float[] b, ReadOnlySpan<float> x, Span<float> y, int outDim, int inDim)
    {
        // 232.md 维度7 优化：SwiGLU 门控最热循环补齐 4-row SIMD 寄存器分块
        int o = 0;
        if (Vector.IsHardwareAccelerated && inDim >= Vector<float>.Count)
        {
            int vecLen = (inDim / Vector<float>.Count) * Vector<float>.Count;
            var vx = MemoryMarshal.Cast<float, Vector<float>>(x.Slice(0, vecLen));
            int vCount = vx.Length;
            for (; o + 3 < outDim; o += 4)
            {
                int r0 = o * inDim, r1 = (o + 1) * inDim, r2 = (o + 2) * inDim, r3 = (o + 3) * inDim;
                var w0 = MemoryMarshal.Cast<float, Vector<float>>(w.AsSpan(r0, vecLen));
                var w1 = MemoryMarshal.Cast<float, Vector<float>>(w.AsSpan(r1, vecLen));
                var w2 = MemoryMarshal.Cast<float, Vector<float>>(w.AsSpan(r2, vecLen));
                var w3 = MemoryMarshal.Cast<float, Vector<float>>(w.AsSpan(r3, vecLen));
                var a0 = Vector<float>.Zero;
                var a1 = Vector<float>.Zero;
                var a2 = Vector<float>.Zero;
                var a3 = Vector<float>.Zero;
                for (int v = 0; v < vCount; v++)
                {
                    var xv = vx[v];
                    a0 += w0[v] * xv;
                    a1 += w1[v] * xv;
                    a2 += w2[v] * xv;
                    a3 += w3[v] * xv;
                }
                float s0 = Vector.Sum(a0) + b[o];
                float s1 = Vector.Sum(a1) + b[o + 1];
                float s2 = Vector.Sum(a2) + b[o + 2];
                float s3 = Vector.Sum(a3) + b[o + 3];
                for (int i = vecLen; i < inDim; i++)
                {
                    float xi = x[i];
                    s0 += w[r0 + i] * xi;
                    s1 += w[r1 + i] * xi;
                    s2 += w[r2 + i] * xi;
                    s3 += w[r3 + i] * xi;
                }
                y[o] = Silu(s0);
                y[o + 1] = Silu(s1);
                y[o + 2] = Silu(s2);
                y[o + 3] = Silu(s3);
            }
        }
        for (; o < outDim; o++)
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

    private static void RmsNorm(ReadOnlySpan<float> x, float[] gamma, Span<float> y)
    {
        int n = x.Length;
        float sq = SimdOps.Dot(x, x);
        float invRms = 1f / MathF.Sqrt(sq / n + 1e-5f);
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            int vecLen = (n / Vector<float>.Count) * Vector<float>.Count;
            var vx = MemoryMarshal.Cast<float, Vector<float>>(x.Slice(0, vecLen));
            var vg = MemoryMarshal.Cast<float, Vector<float>>(gamma.AsSpan(0, vecLen));
            var vy = MemoryMarshal.Cast<float, Vector<float>>(y.Slice(0, vecLen));
            var vScale = new Vector<float>(invRms);
            for (int v = 0; v < vx.Length; v++) vy[v] = vx[v] * vScale * vg[v];
            i = vecLen;
        }
        for (; i < n; i++) y[i] = x[i] * invRms * gamma[i];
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

    public static void AddScaled(Span<float> dst, ReadOnlySpan<float> src, float scale)
    {
        int n = Math.Min(dst.Length, src.Length);
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            int vecLen = (n / Vector<float>.Count) * Vector<float>.Count;
            var vd = MemoryMarshal.Cast<float, Vector<float>>(dst.Slice(0, vecLen));
            var vs = MemoryMarshal.Cast<float, Vector<float>>(src.Slice(0, vecLen));
            var vScale = new Vector<float>(scale);
            for (int v = 0; v < vd.Length; v++) vd[v] += vs[v] * vScale;
            i = vecLen;
        }
        for (; i < n; i++) dst[i] += src[i] * scale;
    }

    public static void ScaleInPlace(Span<float> dst, float scale)
    {
        int n = dst.Length;
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            int vecLen = (n / Vector<float>.Count) * Vector<float>.Count;
            var vd = MemoryMarshal.Cast<float, Vector<float>>(dst.Slice(0, vecLen));
            var vScale = new Vector<float>(scale);
            for (int v = 0; v < vd.Length; v++) vd[v] *= vScale;
            i = vecLen;
        }
        for (; i < n; i++) dst[i] *= scale;
    }

    public static void MulInPlace(Span<float> dst, ReadOnlySpan<float> b)
    {
        int n = Math.Min(dst.Length, b.Length);
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            int vecLen = (n / Vector<float>.Count) * Vector<float>.Count;
            var vd = MemoryMarshal.Cast<float, Vector<float>>(dst.Slice(0, vecLen));
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b.Slice(0, vecLen));
            for (int v = 0; v < vd.Length; v++) vd[v] *= vb[v];
            i = vecLen;
        }
        for (; i < n; i++) dst[i] *= b[i];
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
    private readonly int _pipelines;
    private readonly object _workerInitLock = new();
    private Channel<(EncodedObservation Obs, OmegaOutput Output, TaskCompletionSource<OmegaPrediction> Tcs)> _channel;
    private readonly CancellationTokenSource _cts = new();
    private Task[] _workerTasks;
    private readonly ConcurrentDictionary<TaskCompletionSource<OmegaPrediction>, byte> _pending = new();
    private readonly SemaphoreSlim _admission;
    private int _inFlight, _peakInFlight;
    internal int InFlightLimit { get; }
    internal long ReservedPayloadByteLimit { get; }
    internal int PeakInFlight => Volatile.Read(ref _peakInFlight);

    public CudaTcpBatchClient(string host, int port, int numCards, int maxBatch = 128, double batchWaitUs = 250,
        int maxInFlight = 0, long maxPayloadBytes = 64 * 1024 * 1024, int pipelines = 1)
    {
        if (maxBatch is < 1 or > 128 || numCards < 1 || batchWaitUs < 0 || maxInFlight < 0)
            throw new ArgumentException("Invalid CUDA broker limits.");
        _host = host;
        _port = port;
        NumCards = numCards;
        _maxBatch = maxBatch;
        _batchWaitUs = batchWaitUs;
        _pipelines = Math.Clamp(pipelines, 1, 8);
        // Reserve the largest wire contract, even for reduced-output requests.
        long payloadPerRequest = ReservationPerRequest(numCards);
        if (maxPayloadBytes < payloadPerRequest) throw new ArgumentException("CUDA byte budget cannot hold one request.");
        InFlightLimit = (int)Math.Min(maxInFlight == 0 ? maxBatch * 8 : maxInFlight, maxPayloadBytes / payloadPerRequest);
        ReservedPayloadByteLimit = InFlightLimit * payloadPerRequest;
        _admission = new SemaphoreSlim(InFlightLimit, InFlightLimit);
    }

    internal static long ReservationPerRequest(int numCards) => 3L * OmegaEncoder.MaxEntityTokens +
            4L * OmegaEncoder.MaxEntityTokens * OmegaEncoder.EntityFeatureDim + 2L * numCards + 2 +
            4L * OmegaEncoder.MaxActions * (1 + OmegaEncoder.ActionFeatureDim) +
            4L * (3 + OmegaEncoder.MaxActions + numCards + 2 * OmegaEncoder.MaxEntityTokens);

    private void EnsureWorkerStarted()
    {
        if (_workerTasks != null) return;
        lock (_workerInitLock)
        {
            if (_workerTasks != null) return;
            _channel = Channel.CreateBounded<(EncodedObservation, OmegaOutput, TaskCompletionSource<OmegaPrediction>)>(_maxBatch * 8);
            int pipelines = int.TryParse(Environment.GetEnvironmentVariable("OMEGA_CUDA_PIPELINES"), out int p) ? Math.Clamp(p, 1, 8) : _pipelines;
            _workerTasks = new Task[pipelines];
            for (int i = 0; i < pipelines; i++)
                _workerTasks[i] = Task.Run(DispatchLoopAsync);
        }
    }

    public OmegaPrediction Evaluate(in EncodedObservation obs)
    {
        using var timing = OmegaTiming.Begin("cuda-queue-and-request");
        EnsureWorkerStarted();
        return SubmitAsync(obs).GetAwaiter().GetResult();
    }

    internal async Task<OmegaPrediction> SubmitAsync(EncodedObservation obs, OmegaOutput output = OmegaOutput.Full)
    {
        EnsureWorkerStarted();
        using (OmegaTiming.Begin("cuda-admission-wait"))
            await _admission.WaitAsync(_cts.Token).ConfigureAwait(false);
        var tcs = new TaskCompletionSource<OmegaPrediction>(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = Interlocked.Increment(ref _inFlight);
        int peak;
        do { peak = Volatile.Read(ref _peakInFlight); }
        while (active > peak && Interlocked.CompareExchange(ref _peakInFlight, active, peak) != peak);
        _pending.TryAdd(tcs, 0);
        try
        {
            await _channel.Writer.WriteAsync((obs, output, tcs), _cts.Token).ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(tcs, out _);
            Interlocked.Decrement(ref _inFlight);
            _admission.Release();
        }
    }

    public Task<OmegaPrediction> EvaluateAsync(EncodedObservation obs) => SubmitAsync(obs);
    public Task<OmegaPrediction[]> EvaluateBatchAsync(IReadOnlyList<EncodedObservation> batch)
        => Task.WhenAll(batch.Select(obs => SubmitAsync(obs)));

    public Task<OmegaPrediction> EvaluateAsync(EncodedObservation obs, OmegaOutput output) => SubmitAsync(obs, output);
    public Task<OmegaPrediction[]> EvaluateBatchAsync(IReadOnlyList<EncodedObservation> batch, OmegaOutput output)
        => Task.WhenAll(batch.Select(obs => SubmitAsync(obs, output)));

    public OmegaPrediction[] EvaluateBatch(IReadOnlyList<EncodedObservation> batch)
    {
        if (batch.Count == 0) return Array.Empty<OmegaPrediction>();
        // Enqueue every leaf before waiting, so independent games share the same GPU batch.
        return Task.WhenAll(batch.Select(obs => SubmitAsync(obs))).GetAwaiter().GetResult();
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
        var list = new List<(EncodedObservation Obs, OmegaOutput Output, TaskCompletionSource<OmegaPrediction> Tcs)>(_maxBatch);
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
                    foreach (var group in list.GroupBy(item => item.Output))
                    {
                        var requests = group.ToArray();
                        var preds = await SendBatchOverStreamAsync(stream!, requests.Select(x => x.Obs).ToArray(), NumCards, group.Key, _cts.Token).ConfigureAwait(false);
                        for (int i = 0; i < requests.Length; i++) requests[i].Tcs.TrySetResult(preds[i]);
                    }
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
            _channel.Writer.TryComplete();
            foreach (var item in list) item.Tcs.TrySetCanceled();
            client?.Dispose();
            while (_channel.Reader.TryRead(out var pending))
                pending.Tcs.TrySetCanceled();
        }
    }

    private static async Task<OmegaPrediction[]> SendBatchOverStreamAsync(
        NetworkStream stream, IReadOnlyList<EncodedObservation> batch, int numCards, OmegaOutput output, CancellationToken ct)
    {
        using var timing = OmegaTiming.Begin("cuda-socket", batch.Count);
        OmegaTiming.Batch(batch.Count);
        int b = batch.Count;
        int maxTok = OmegaEncoder.MaxEntityTokens;
        int maxAct = OmegaEncoder.MaxActions;

        int itemBytes = maxTok * sizeof(short) + maxTok + maxTok * OmegaEncoder.EntityFeatureDim * sizeof(float)
            + 2 * numCards + 2 + 3 * maxAct + maxAct * OmegaEncoder.ActionFeatureDim * sizeof(float) + maxAct;
        int reqTotalBytes = 12 + b * itemBytes;
        int respFloatsPerItem = output == OmegaOutput.Value ? 3 : output == OmegaOutput.Policy ? maxAct : 3 + maxAct + numCards + 2 * maxTok;
        int totalBytes = 4 + b * respFloatsPerItem * sizeof(float);

        byte[] reqBuf = ArrayPool<byte>.Shared.Rent(reqTotalBytes);
        byte[] respBuf = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            int pos = PackBatchRequest(reqBuf, batch, b, numCards, maxTok, maxAct, output);
            // 235.md 维度2 修复：async Stream I/O 不受 TcpClient SendTimeout/ReceiveTimeout 约束，必须显式挂每批 15s 超时防无限挂死
            using var ioTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioTimeout.CancelAfter(15000);
            var ioCt = ioTimeout.Token;
            await stream.WriteAsync(reqBuf.AsMemory(0, pos), ioCt).ConfigureAwait(false);
            await stream.FlushAsync(ioCt).ConfigureAwait(false);
            await stream.ReadExactlyAsync(respBuf.AsMemory(0, totalBytes), ioCt).ConfigureAwait(false);
            return UnpackBatchResponse(respBuf, totalBytes, batch, b, numCards, maxTok, maxAct, respFloatsPerItem, output);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reqBuf);
            ArrayPool<byte>.Shared.Return(respBuf);
        }
    }

    private static int PackBatchRequest(
        byte[] reqBuf, IReadOnlyList<EncodedObservation> batch, int b, int numCards, int maxTok, int maxAct, OmegaOutput output)
    {
        int pos = 0;
        BinaryPrimitives.WriteInt32LittleEndian(reqBuf.AsSpan(pos, 4), output == OmegaOutput.Full ? 0x4F4D4732 : output == OmegaOutput.Value ? 0x4F4D4733 : 0x4F4D4734); pos += 4;
        BinaryPrimitives.WriteInt32LittleEndian(reqBuf.AsSpan(pos, 4), b); pos += 4;
        BinaryPrimitives.WriteInt32LittleEndian(reqBuf.AsSpan(pos, 4), numCards); pos += 4;

        for (int i = 0; i < b; i++)
        {
            var o = batch[i];
            if (o.ActionCount > maxAct || o.ActionKinds.Length > maxAct)
                throw new InvalidOperationException($"PackBatchRequest overflow: ActionCount={o.ActionCount}, ActionKinds={o.ActionKinds.Length} > maxAct={maxAct}");
            var cardBytes = MemoryMarshal.AsBytes(o.CardIndices.AsSpan());
            cardBytes.CopyTo(reqBuf.AsSpan(pos)); pos += cardBytes.Length;
            for (int t = 0; t < maxTok; t++) reqBuf[pos++] = o.PadMask[t] ? (byte)1 : (byte)0;
            var entBytes = MemoryMarshal.AsBytes(o.EntityFeatures.AsSpan());
            entBytes.CopyTo(reqBuf.AsSpan(pos)); pos += entBytes.Length;
            o.OwnDeckBag.CopyTo(reqBuf, pos); pos += o.OwnDeckBag.Length;
            o.ObservedOppBag.CopyTo(reqBuf, pos); pos += o.ObservedOppBag.Length;
            reqBuf[pos++] = o.OpponentClanIdx;
            reqBuf[pos++] = (byte)o.ActionCount;
            o.ActionKinds.CopyTo(reqBuf, pos); pos += o.ActionKinds.Length;
            o.ActionSrcTokens.CopyTo(reqBuf, pos); pos += o.ActionSrcTokens.Length;
            o.ActionDstTokens.CopyTo(reqBuf, pos); pos += o.ActionDstTokens.Length;
            var actBytes = MemoryMarshal.AsBytes(o.ActionFeatures.AsSpan());
            actBytes.CopyTo(reqBuf.AsSpan(pos)); pos += actBytes.Length;
            for (int a = 0; a < maxAct; a++) reqBuf[pos++] = o.LegalActionMask[a] ? (byte)1 : (byte)0;
        }
        return pos;
    }

    private static OmegaPrediction[] UnpackBatchResponse(
        byte[] respBuf, int totalBytes, IReadOnlyList<EncodedObservation> batch, int b, int numCards, int maxTok, int maxAct, int respFloatsPerItem, OmegaOutput output)
    {
        int respB = BinaryPrimitives.ReadInt32LittleEndian(respBuf.AsSpan(0, 4));
        if (respB != b) throw new InvalidDataException($"批大小不匹配：{respB} != {b}");

        var floats = MemoryMarshal.Cast<byte, float>(respBuf.AsSpan(4, totalBytes - 4));
        var results = new OmegaPrediction[b];
        for (int i = 0; i < b; i++)
        {
            int baseIdx = i * respFloatsPerItem;
            if (output != OmegaOutput.Full)
            {
                float[] policy = output == OmegaOutput.Policy ? floats.Slice(baseIdx, batch[i].ActionCount).ToArray() : [];
                float loss = output == OmegaOutput.Value ? floats[baseIdx] : float.NaN;
                float draw = output == OmegaOutput.Value ? floats[baseIdx + 1] : float.NaN;
                float win = output == OmegaOutput.Value ? floats[baseIdx + 2] : float.NaN;
                results[i] = new(policy, loss, draw, win, win + .5f * draw, [], [], []);
                continue;
            }
            float lossP = floats[baseIdx + 0];
            float drawP = floats[baseIdx + 1];
            float winP = floats[baseIdx + 2];
            int actN = batch[i].ActionCount;
            var logits = new float[actN];
            floats.Slice(baseIdx + 3, actN).CopyTo(logits);
            var deckPost = new float[numCards];
            floats.Slice(baseIdx + 3 + maxAct, numCards).CopyTo(deckPost);
            int slotScoreOff = baseIdx + 3 + maxAct + numCards;
            var slotScores = new float[maxTok];
            floats.Slice(slotScoreOff, maxTok).CopyTo(slotScores);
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
        try { _cts.Cancel(); } catch { }
        foreach (var request in _pending.Keys) request.TrySetCanceled();
        try { if (_workerTasks != null) Task.WaitAll(_workerTasks, 500); } catch { }
        try { _admission.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}

/// <summary>
/// 混合异构推理器（Hybrid CPU-SIMD + 按需懒启动 CUDA-FP16-TensorCore）：
///   单条和批量请求共享 CUDA 队列，等待预测时释放执行线程。
///   OMEGA_CUDA_AGGREGATE=0 时小批走 SIMD；启动或连接故障记录计数并熔断回退。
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
    private readonly bool _cudaGraphs = Environment.GetEnvironmentVariable("OMEGA_CUDA_GRAPHS") != "0";
    private readonly object _daemonLock = new();
    private Process _daemon;
    private int _port;
    private volatile CudaTcpBatchClient _cudaClient;
    private volatile bool _cudaStartFailed;
    private readonly NativeSimdInferencer _simdFast;
    private readonly long _maxPayloadBytes;
    private readonly int _fixedPolicyBatch;
    private readonly int _fixedInferenceBatch;
    internal bool HasFixedCudaPolicyShape => !_allowCuda || _fixedPolicyBatch > 0 || _fixedInferenceBatch > 0;
    public int NumCards => _simdFast.NumCards;
    public string WeightFingerprint { get; }
    public string BackendName => _cudaClient != null
        ? $"Hybrid(CUDA-FP16:{_port},graphs={_cudaGraphs} + {_simdFast.BackendName})"
        : (_allowCuda ? $"Hybrid(LazyCUDA,graphs={_cudaGraphs} + {_simdFast.BackendName})" : _simdFast.BackendName);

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
        string policyBatch = Environment.GetEnvironmentVariable("OMEGA_POLICY_FIXED_BATCH");
        if (policyBatch != null && (!int.TryParse(policyBatch, out _fixedPolicyBatch) || _fixedPolicyBatch is < 0 or > 128))
            throw new ArgumentException("OMEGA_POLICY_FIXED_BATCH must be in [0,128].");
        string inferenceBatch = Environment.GetEnvironmentVariable("OMEGA_INFERENCE_FIXED_BATCH");
        if (inferenceBatch != null && (!int.TryParse(inferenceBatch, out _fixedInferenceBatch) || _fixedInferenceBatch is < 0 or > 128))
            throw new ArgumentException("OMEGA_INFERENCE_FIXED_BATCH must be in [0,128].");
        _maxPayloadBytes = 64L * 1024 * 1024;
        string byteSetting = Environment.GetEnvironmentVariable("OMEGA_CUDA_MAX_INFLIGHT_BYTES");
        if (allowCuda && byteSetting != null && (!long.TryParse(byteSetting, out _maxPayloadBytes) ||
            _maxPayloadBytes < CudaTcpBatchClient.ReservationPerRequest(simdFast.NumCards)))
            throw new ArgumentException("OMEGA_CUDA_MAX_INFLIGHT_BYTES must hold at least one complete request.");
        WeightFingerprint = OmegaEvidence.Fingerprint(new { native = simdFast.WeightFingerprint,
            checkpoint = OmegaResearchRun.HashFile(ckptPath), bank = OmegaResearchRun.HashFile(astBankPath),
            forward = OmegaResearchRun.HashFile(scriptPath), allowCuda, _aggregateSingles, _cudaGraphs, _fixedPolicyBatch, _fixedInferenceBatch });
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
                // 首次懒启动是「GPU 真的在用」的唯一证据；此前一条日志都没有，
                // 只能靠外部 nvidia-smi 猜，且在 Colab 上很难分辨是没启动还是启动后熔断。
                Console.Error.WriteLine($"[Omega] 启动 CUDA 守护进程：port={_port} ast={Path.GetFileName(_astBankPath)} ckpt={Path.GetFileName(_ckptPath)}");
                _daemon = Stage3SelfTest.StartDaemon(_scriptPath, _astBankPath, _ckptPath, _port, fp16: true,
                    line => Console.Error.WriteLine($"[Omega-daemon] {line}"));
                Console.Error.WriteLine($"[Omega] CUDA 守护进程已就绪：port={_port}");
                int maxBatch = int.TryParse(Environment.GetEnvironmentVariable("OMEGA_CUDA_MAX_BATCH"), out int n)
                    ? Math.Clamp(n, 1, 128) : 128;
                double wait = int.TryParse(Environment.GetEnvironmentVariable("OMEGA_CUDA_WAIT_US"), out int us)
                    ? Math.Clamp(us, 0, 2000) : 250;
                int pipes = int.TryParse(Environment.GetEnvironmentVariable("OMEGA_CUDA_PIPELINES"), out int pCnt)
                    ? Math.Clamp(pCnt, 1, 8) : 2;
                _cudaClient = new CudaTcpBatchClient("127.0.0.1", _port, NumCards, maxBatch, wait, maxPayloadBytes: _maxPayloadBytes, pipelines: pipes);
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

    private void DisableFaultedCudaClient(CudaTcpBatchClient faulted, Exception cause = null)
    {
        lock (_daemonLock)
        {
            if (!ReferenceEquals(_cudaClient, faulted)) return;
            _cudaStartAttempts++;
            bool permanent = _cudaStartAttempts >= CudaStartMaxAttempts;
            // 235.md 维度2 修复：允许瞬时超时/断连后最多重启 CudaStartMaxAttempts 次，避免单次抖动把数小时任务永久打回 CPU
            Console.Error.WriteLine($"[Omega] CUDA 守护进程故障（第 {_cudaStartAttempts}/{CudaStartMaxAttempts} 次，{(permanent ? "永久退回 " + _simdFast.BackendName : "下次调用将尝试重启")}）：{cause?.GetType().Name}: {cause?.Message}");
            if (permanent) _cudaStartFailed = true;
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
        => EvaluateAsync(obs).GetAwaiter().GetResult();

    public OmegaPrediction[] EvaluateBatch(IReadOnlyList<EncodedObservation> batch)
        => EvaluateBatchAsync(batch).GetAwaiter().GetResult();

    private long _cudaItems, _simdItems, _faults;
    internal OmegaInferenceCounters Counters => new(Interlocked.Read(ref _cudaItems),
        Interlocked.Read(ref _simdItems), Interlocked.Read(ref _faults),
        _cudaClient?.InFlightLimit ?? 0, _cudaClient?.PeakInFlight ?? 0, _cudaClient?.ReservedPayloadByteLimit ?? 0);

    public Task<OmegaPrediction> EvaluateAsync(EncodedObservation obs) => EvaluateAsync(obs, OmegaOutput.Full);

    public async Task<OmegaPrediction> EvaluateAsync(EncodedObservation obs, OmegaOutput output)
    {
        if (obs.ActionCount <= OmegaEncoder.MaxActions && _aggregateSingles && TryGetOrStartCudaClient() is { } client)
        {
            try
            {
                var prediction = await client.EvaluateAsync(obs, output).ConfigureAwait(false);
                Interlocked.Increment(ref _cudaItems);
                return prediction;
            }
            catch (Exception ex) { Interlocked.Increment(ref _faults); DisableFaultedCudaClient(client, ex); }
        }
        Interlocked.Increment(ref _simdItems);
        return _simdFast.Evaluate(obs, output);
    }

    public Task<OmegaPrediction[]> EvaluateBatchAsync(IReadOnlyList<EncodedObservation> batch) => EvaluateBatchAsync(batch, OmegaOutput.Full);

    public async Task<OmegaPrediction[]> EvaluateBatchAsync(IReadOnlyList<EncodedObservation> batch, OmegaOutput output)
    {
        if (batch.Count == 0) return [];
        if (batch.Any(obs => obs.ActionCount > OmegaEncoder.MaxActions))
        {
            // The fixed-width CUDA transport cannot represent a wide action set.
            var predictions = new OmegaPrediction[batch.Count];
            var small = new List<EncodedObservation>();
            var smallIndices = new List<int>();
            for (int i = 0; i < batch.Count; i++)
            {
                if (batch[i].ActionCount > OmegaEncoder.MaxActions)
                {
                    predictions[i] = _simdFast.Evaluate(batch[i], output);
                    Interlocked.Increment(ref _simdItems);
                }
                else
                {
                    small.Add(batch[i]);
                    smallIndices.Add(i);
                }
            }
            var smallPredictions = await EvaluateBatchAsync(small, output).ConfigureAwait(false);
            for (int i = 0; i < smallIndices.Count; i++)
                predictions[smallIndices[i]] = smallPredictions[i];
            return predictions;
        }
        if ((_aggregateSingles || batch.Count >= CudaBatchThreshold) && TryGetOrStartCudaClient() is { } client)
        {
            try
            {
                var predictions = await client.EvaluateBatchAsync(batch, output).ConfigureAwait(false);
                Interlocked.Add(ref _cudaItems, batch.Count);
                return predictions;
            }
            catch (Exception ex) { Interlocked.Increment(ref _faults); DisableFaultedCudaClient(client, ex); }
        }
        Interlocked.Add(ref _simdItems, batch.Count);
        return await _simdFast.EvaluateBatchAsync(batch, output).ConfigureAwait(false);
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
            if (magic != "RNETv211" && magic != "RNETv212" && magic != "RNETv213" && magic != "RNETv214" && magic != "RNETv215") return false;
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
