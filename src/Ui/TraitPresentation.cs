using System;

namespace ShadowverseFan.Ui;

/// <summary>
/// User-facing names and filtering only. Never call from rules, schema,
/// card compilation, or model inputs: those keep their exact trait identity.
/// </summary>
internal static class TraitPresentation
{
    internal static string Canonical(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        if (name is "安纳提玛" or "弑灭者" || name.Equals("Anathema", StringComparison.OrdinalIgnoreCase))
            return "安纳提玛";
        if (name is "马纳历亚" or "玛纳利亚" || name.Equals("Mysteria", StringComparison.OrdinalIgnoreCase))
            return "玛纳利亚";
        return name;
    }

    internal static bool Matches(string actual, string selection)
        => string.Equals(Canonical(actual), Canonical(selection), StringComparison.OrdinalIgnoreCase);
}
