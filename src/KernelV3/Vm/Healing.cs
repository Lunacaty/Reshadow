using System;
using ShadowverseFan.KernelV3.Core;

namespace ShadowverseFan.KernelV3.Vm;

internal static class Healing
{
    internal static int Apply(IVmWorld world, RuntimeEntity target, int amount)
    {
        if (target == null || amount <= 0 || target.Life >= target.MaxLife) return 0;
        if (world.HasEffectiveKeyword(target, world.Schema.Keyword("heal_cap_one")))
            amount = Math.Min(amount, 1);

        int healed = Math.Min(amount, target.MaxLife - target.Life);
        target.Life += healed;
        if (target.Zone == ZoneRef.Leader)
        {
            var key = world.Schema.Counter("leader_healed_this_turn");
            world.WriteCounter(target.PlayerId, key, world.ReadCounter(target.PlayerId, key) + 1);
        }
        return healed;
    }
}
