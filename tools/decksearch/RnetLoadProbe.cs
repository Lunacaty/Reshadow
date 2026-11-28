using System;
using System.Linq;
using ShadowverseFan.DeckSearch.Omega;

namespace ShadowverseFan.DeckSearch;

internal static class RnetLoadProbe
{
    internal static int Run(string rnetPath)
    {
        try
        {
            using var inf = new NativeSimdInferencer(rnetPath);
            Console.WriteLine($"LOAD_OK numCards={inf.NumCards} backend={inf.BackendName}");
            // 造一个最小观测，验证前向不崩且数值有限
            int numCards = inf.NumCards;
            int maxTok = OmegaEncoder.MaxEntityTokens;
            int fDim = OmegaEncoder.EntityFeatureDim;
            int aDim = OmegaEncoder.ActionFeatureDim;
            int maxAct = OmegaEncoder.MaxActions;
            var cardIdx = new short[maxTok];
            var padMask = new bool[maxTok];
            var feats = new float[maxTok * fDim];
            for (int t = 0; t < maxTok; t++) { cardIdx[t] = -1; padMask[t] = true; }
            for (int t = 0; t < 3; t++) padMask[t] = false;
            var ownBag = new byte[numCards];
            var oppBag = new byte[numCards];
            var kinds = new byte[maxAct]; var src = new byte[maxAct]; var dst = new byte[maxAct];
            var actFeats = new float[maxAct * aDim]; var legal = new bool[maxAct];
            legal[0] = true;
            var obs = new EncodedObservation(cardIdx, padMask, feats, ownBag, oppBag, 1, 1,
                kinds, src, dst, actFeats, legal);
            var pred = inf.Evaluate(obs);
            bool finite = float.IsFinite(pred.WinScore)
                && pred.PolicyLogits.All(x => float.IsFinite(x))
                && pred.OpponentDeckPosterior.All(x => float.IsFinite(x));
            Console.WriteLine($"FORWARD_OK finite={finite} win={pred.WinScore:F4} deckSum={pred.OpponentDeckPosterior.Sum():F4}");
            return finite ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"LOAD_FAIL {ex.GetType().Name}: {ex.Message}");
            return 2;
        }
    }
}
