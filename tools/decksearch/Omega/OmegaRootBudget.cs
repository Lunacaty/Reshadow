namespace ShadowverseFan.DeckSearch.Omega;

internal sealed record OmegaRootBudget(int Simulations, bool PolicyLabel, double DeepSelectionProbability, string Reason)
{
    internal static OmegaRootBudget Choose(float[] prior, bool threatened, bool resourceDecision, int seed,
        int uniformBudget, bool training)
    {
        string mode = Environment.GetEnvironmentVariable("OMEGA_ROOT_BUDGET") ?? "uniform";
        if (mode is not ("uniform" or "adaptive")) throw new ArgumentException("OMEGA_ROOT_BUDGET must be uniform or adaptive.");
        if (!training || mode == "uniform") return new(uniformBudget, true, 1, "uniform");
        int shallow = Setting("OMEGA_ROOT_SHALLOW", 2, 1, 1024), deep = Setting("OMEGA_ROOT_DEEP", 16, 2, 1024);
        if (deep < shallow) throw new ArgumentException("Deep root budget must cover the shallow budget.");
        var ranked = prior.OrderDescending().Take(2).ToArray();
        bool uncertain = ranked.Length > 1 && ranked[0] - ranked[1] < .15;
        double probability = uncertain || threatened || resourceDecision ? 1 : .1;
        bool selected = new Random(Seeds.Combine(seed, 59137)).NextDouble() < probability;
        return new(selected ? deep : shallow, selected, probability,
            uncertain ? "prior-uncertainty" : threatened ? "visible-lethal-threat" : resourceDecision ? "resource-decision" : "random-audit");
    }

    private static int Setting(string name, int fallback, int low, int high)
    {
        string value = Environment.GetEnvironmentVariable(name);
        if (value == null) return fallback;
        if (!int.TryParse(value, out int result) || result < low || result > high)
            throw new ArgumentException($"{name} must be in [{low},{high}].");
        return result;
    }
}
