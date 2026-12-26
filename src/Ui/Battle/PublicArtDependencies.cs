using System;
using System.Collections.Generic;
using System.Linq;
using ShadowverseFan.KernelV3.Ast;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Cosmetic prefetch hints from static, already-known card definitions only.
/// No runtime entity, hand order, random choice, model or game action access.
/// Explicit generated/alternate card IDs are potential art, not predicted play.
/// Unknown dynamic pool queries, copies of a hidden target and macros are
/// deliberately not expanded. The ordinary visible-demand path remains exact.
/// </summary>
internal static class PublicArtDependencies
{
    internal const int MaxExtra=48;
    private const int MaxLayers=2, MaxNodes=4096;

    internal static IReadOnlyList<CardDef> Collect(IEnumerable<CardDef> known,Func<int,CardDef> resolve)
    {
        var roots=known.Where(d=>d!=null).DistinctBy(d=>d.CardId).OrderBy(d=>d.CardId).Take(80).ToArray();
        var seenArt=new HashSet<(int id,string pack)>(roots.Select(d=>Key(d)));
        var expanded=new HashSet<CardDef>(ReferenceEqualityComparer.Instance);
        var pending=new Queue<(CardDef def,int layer)>(roots.Select(d=>(d,0)));
        var result=new List<CardDef>();int remaining=MaxNodes;
        while(pending.Count>0&&result.Count<MaxExtra&&remaining>0)
        {
            var (def,layer)=pending.Dequeue();
            if(def==null||!expanded.Add(def)||layer>=MaxLayers)continue;
            void AddDef(CardDef candidate)
            {
                if(candidate==null||result.Count>=MaxExtra)return;
                var key=Key(candidate);
                if(key.id>0&&seenArt.Add(key))result.Add(candidate);
                if(layer+1<MaxLayers&&!expanded.Contains(candidate))pending.Enqueue((candidate,layer+1));
            }
            void Id(int id){if(id>0)AddDef(resolve(id));}
            AddDef(def.CrestDef);AddDef(def.FaithDef);
            foreach(var variant in def.PlayVariants??Array.Empty<PlayVariant>())Id(variant.CardId);
            var visitedAbilities=new HashSet<AbilityDef>(ReferenceEqualityComparer.Instance);
            void Ability(AbilityDef a,int depth)
            {
                if(a!=null&&depth<12&&visitedAbilities.Add(a))Walk(a.Body,depth+1);
            }
            void Walk(IReadOnlyList<EffectNode> nodes,int depth)
            {
                if(nodes==null||depth>12)return;
                foreach(var node in nodes)
                {
                    if(--remaining<0||result.Count>=MaxExtra)return;
                    switch(node)
                    {
                        case SpawnCardNode spawn:
                            if(spawn.SourceKind==CardSourceKind.CardId)Id(spawn.CardId);
                            AddDef(spawn.CrestDef);
                            break;
                        case TransformNode transform:Id(transform.IntoCardId);break;
                        case MergeBoardNode merge:Id(merge.ResultCardId);break;
                        case DuplicateHandAdditionsNode duplicate:Id(duplicate.CardId);break;
                        case ConditionalNode condition:Walk(condition.Then,depth+1);Walk(condition.Else,depth+1);break;
                        case LoopNode loop:Walk(loop.Body,depth+1);break;
                        case BranchModeNode branch:
                            foreach(var option in branch.Options??Array.Empty<IReadOnlyList<EffectNode>>())Walk(option,depth+1);
                            break;
                        case GrantAbilityNode grant:Ability(grant.Granted,depth+1);break;
                        case GrantCounterAbilityNode counter:Ability(counter.Granted,depth+1);break;
                    }
                }
            }
            foreach(var a in def.Abilities??Array.Empty<AbilityDef>())Ability(a,0);
        }
        return result;
    }

    private static (int id,string pack) Key(CardDef d)=>(d.ArtCardId>0?d.ArtCardId:d.CardId,d.PackId??"");
}
