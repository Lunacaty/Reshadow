using System;
using System.Collections.Generic;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// UI-only conservative shortcut. BattleState.HasKeywordAura and
/// QueryDamageModifiers scan printed Board/CrestArea PassiveAura plus
/// ActiveGrants; there are no other sources in either method.
/// Any possible printed aura or public, non-silenced active PassiveAura
/// grant retains the full native path, except an empty, pure-constant aura
/// that cannot yield any keyword or damage modifier node.
/// Call once per independent synchronous UI read; never cache across callbacks.
/// </summary>
internal static class BoardKeywordReadGuard
{
    // A/B only in explicit screenshot/test mode; ordinary gameplay always
    // uses the exact empty-body shortcut. This changes no other guard branch.
    private static readonly bool LegacyEmptyAura=LegacyEmptyAuraRequested();
    private static bool LegacyEmptyAuraRequested()
    {
        var args=Godot.OS.GetCmdlineUserArgs();
        return Array.Exists(args,x=>x.StartsWith("--shot=",StringComparison.Ordinal))&&
            Array.Exists(args,x=>x=="--legacy-board-keyword-empty-aura");
    }

    internal static bool CanReadDirect(BattleState state)
    {
        bool direct = CanReadDirectCore(state);
        BattleFrameTrace.Mark(direct ? "unit.keywordDirect" : "unit.keywordFallback");
        return direct;
    }

    private static bool CanReadDirectCore(BattleState state)
    {
        if (state?.Players is not { Length: 2 } players) return false;
        for (int pid=0;pid<2;pid++)
        {
            var player=players[pid];
            if (player == null || MayContainAura(player.Board) || MayContainAura(player.CrestArea))
                return false;
        }

        // The property is a fresh snapshot of the SAME ActiveGrants window
        // as both native aura loops. Filter zone BEFORE inspecting a grant's
        // ability (or silence): never read hidden-zone ability information.
        // An absent owner/trigger is explicitly skipped by both engines.
        // Once a public passive source could affect anything, conservatively
        // retain the full engine even if turn or target would exclude it.
        var grants=state.GrantedAbilities;
        if(grants==null)return false;
        for(int i=0;i<grants.Count;i++)
        {
            var grant=grants[i];
            var owner=grant.e;
            if(owner==null||owner.Zone is not (ZoneRef.Board or ZoneRef.CrestArea or ZoneRef.Leader))
                continue;
            if(owner.IsSilenced)continue;
            if(MayAffectKeywordOrDamage(grant.ab))
            {
                BattleFrameTrace.Mark("unit.keywordPublicAuraGrantFallback");
                return false;
            }
        }
        BattleFrameTrace.Mark("unit.keywordNoPublicAuraGrant");
        return true;
    }

    private static bool MayContainAura(List<RuntimeEntity> sources)
    {
        if (sources == null) return true;
        for (int i=0;i<sources.Count;i++)
        {
            var src=sources[i];
            if (src == null || src.IsSilenced) continue;
            var abilities=src.Def?.Abilities;
            if (abilities == null) continue;
            for (int j=0;j<abilities.Count;j++)
                if (MayAffectKeywordOrDamage(abilities[j]))
                    return true;
        }
        return false;
    }

    // Native HasKeywordAura / QueryDamageModifiers skip null bodies before
    // creating a scope. A truly empty body can yield no nodes; a null or
    // ConstBoolExpr condition is read-only (EvalBool returns its value).
    // Do NOT simplify a nonempty body, nested branch, or a more complex
    // condition on an empty body: evaluation could consume RNG or throw.
    private static bool MayAffectKeywordOrDamage(AbilityDef ability)
    {
        if(ability?.Trigger?.Event!=CoreEvent.PassiveAura||ability.Body==null)return false;
        if(ability.Body.Count==0&&(ability.Condition==null||ability.Condition is ConstBoolExpr))
        {
            if(LegacyEmptyAura)return true;
            BattleFrameTrace.Mark("unit.keywordEmptyAuraSkipped");
            return false;
        }
        return true;
    }

    /// <summary>
    /// canDirect must come from CanReadDirect in this same synchronous state
    /// read. Preserve the native direct-hit-before-silence ordering and
    /// the original no-controller fallback used by standalone UI previews.
    /// </summary>
    internal static bool Has(BattleState state,RuntimeEntity entity,SymbolId<KeywordTag> key,bool canDirect)
    {
        if (entity == null) return false;
        if (state == null) return entity.Keywords.Contains(key);
        if (canDirect) return key.IsValid && entity.Keywords.Contains(key);

        BattleFrameTrace.Mark("unit.keywordEngine");
        return state.HasEffectiveKeyword(entity,key);
    }
}
