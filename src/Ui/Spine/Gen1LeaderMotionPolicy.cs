using System.Globalization;

namespace ShadowverseFan.Ui.Spine;

/// <summary>
/// Gen1 authored emotion routing, independent of animation availability.
/// Source: original ClassCharaPrm.MotionType/FaceType/EmotionType,
/// Wizard.Emotion rows, EnemyEmotionBase.PlayEmotion role redirect,
/// EmotionBase.PlayEmotion evolved-state redirect, EvolveVfx and
/// HighRankEvolveVfx cumulative evolution selection.
/// No first-available or inferred animation substitutes.
/// </summary>
internal static class Gen1LeaderMotionPolicy
{
    internal sealed record MotionRequest(
        int EmotionId,int MotionId,int ResolvedMotionId,int FaceId,
        string MotionName,string FaceName,string IdleAfterMotion)
    {
        internal bool IsIdle => ResolvedMotionId is 1 or 24;
    }

    // Original ClassCharaPrm.MotionType values; preserve original spelling
    // "damege_a" (14), not a corrected label guessed from the English word.
    private static readonly string[] MotionNames =
    {
        "",
        "idle","positive","negative","extra","damage","think","greet","shock",
        "positive_2","negative_2","extra_2","extra_3","negative_2_a","damege_a",
        "extra_1_a","extra_1_b","extra_1_c","extra_2_a","extra_2_b","extra_2_c",
        "z_extra_2","z_damage","z_greet","z_idle","z_negative","z_negative_2",
        "z_negative_2_a","z_positive","z_positive_2","z_shock","z_think"
    };

    // Native EvolveVfx.cs:94-107 / HighRankEvolveVfx.cs:80-94.
    // Count is cumulative and one-based. Normal/super callers share it.
    internal static int ResolveEvolutionIndex(int cumulativeEvolutionCount,bool isEvolveSkin)
    {
        if(cumulativeEvolutionCount<1)return 0;
        if(isEvolveSkin&&cumulativeEvolutionCount>1)return cumulativeEvolutionCount%2+2;
        return (cumulativeEvolutionCount-1)%3+1;
    }

    internal static MotionRequest ResolveEvolution(Gen1BattlePrefabParam prefab,
        int cumulativeEvolutionCount,bool isEnemy,bool isEvolveSkin,bool wasSkinEvolved)
    {
        int index=ResolveEvolutionIndex(cumulativeEvolutionCount,isEvolveSkin);
        if(index==0)return null;
        // EVOLUTION_1/_2/_3 are authored emotion IDs 17/18/19, not motion IDs.
        var requested=ResolveEmote(prefab,16+index,isEnemy,wasSkinEvolved&&isEvolveSkin);
        return requested==null?null:requested with
        {
            // Persistent return idle belongs to the skin after a successful
            // evolution. The caller commits that presentation state only for
            // a real evolution event (not merely a preview or failed motion).
            IdleAfterMotion=isEvolveSkin?"z_idle":"idle"
        };
    }

    internal static MotionRequest ResolveEmote(Gen1BattlePrefabParam prefab,
        int emotionId,bool isEnemy,bool isSkinEvolved)
    {
        if(emotionId<=0||prefab?.Emotes==null||
            !prefab.Emotes.TryGetValue(emotionId.ToString(CultureInfo.InvariantCulture),out var row))
            return null;
        int original=row.MotionId;
        if(original<=0||original>=MotionNames.Length)return null;
        int motion=original;

        // EnemyEmotionBase performs this redirect BEFORE EmotionBase checks
        // the evolved skin. Do not map any other role or indexed motion.
        if(isEnemy)motion=motion switch
        {
            4=>11,15=>18,16=>19,17=>20,_=>motion
        };
        if(isSkinEvolved)motion=motion switch
        {
            11=>21,5=>22,7=>23,1=>24,3=>25,10=>26,13=>27,
            2=>28,9=>29,8=>30,6=>31,_=>motion
        };

        // FaceType is skin_01..skin_10. Original SpineObject.WaitChangeFace
        // sets it only when that exact skin exists; a missing/unknown skin
        // must leave the current one unchanged, not pick a substitute.
        string face=row.FaceId is >=1 and <=10
            ?"skin_"+row.FaceId.ToString("D2",CultureInfo.InvariantCulture):null;
        return new MotionRequest(emotionId,original,motion,row.FaceId,MotionNames[motion],face,
            isSkinEvolved?"z_idle":"idle");
    }
}
