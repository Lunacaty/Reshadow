using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Godot;

namespace ShadowverseFan.Ui.Spine;

/// <summary>
/// The original Gen2 Unity prefab graph, not inferred from file names or
/// first-frame bounds. Runtime use is bound to the exact extracted skel bytes.
/// Metadata contains no texture bytes or decryption material.
/// </summary>
internal static class Gen2NativePrefabCatalog
{
    internal sealed record Rig(string FileName,string Sha256,string Skin,float TimeScale,
        bool FlipX,bool FlipY,bool UseClipping,string InitialAnimation,float AssetScale,float DefaultMix,
        Transform3D IdleTransform,Transform3D CutInTransform)
    {
        internal Vector2 Project(Vector2 point,Vector2 origin,float pixelsPerUnit,bool cutIn)
        {
            var m=cutIn?CutInTransform:IdleTransform;
            Vector3 world=m*new Vector3(point.X*AssetScale,point.Y*AssetScale,0);
            return origin+new Vector2(world.X,-world.Y)*pixelsPerUnit;
        }
        internal Vector2 ScaleXY(bool cutIn=false)
        {
            var m=cutIn?CutInTransform:IdleTransform;
            return new Vector2(m.Basis.X.Length(),m.Basis.Y.Length())*AssetScale;
        }
    }
    internal sealed record Prefab(string ClassId,Rig Front,Rig Back,bool HasBackRole,bool SkipAdjustment,
        bool IsOppoExcite,bool IsSkipOpponentEvolveTimeline,IReadOnlyList<string> ShowBackSpineList);

    private static readonly object Gate=new();
    private static Dictionary<string,Prefab> _rows;
    private static Host _allyHost,_opponentHost;
    private static bool _hostsLoaded;
    private static Dictionary<string,(Host Ally,Host Opponent)> _specialHosts=new(StringComparer.OrdinalIgnoreCase);
    internal static int LoadedCount { get { Ensure(); return _rows.Count; } }

    internal static void Invalidate()
    {
        lock(Gate){_rows=null;_hostsLoaded=false;_allyHost=null;_opponentHost=null;_specialHosts.Clear();}
    }

    internal static Prefab Find(string classId)
    {
        if(string.IsNullOrWhiteSpace(classId))return null;
        Ensure();
        lock(Gate)return _rows.TryGetValue(classId,out var row)?row:null;
    }
    internal static Rig Bind(Rig rig,string skelPath)
    {
        if(rig==null || string.IsNullOrWhiteSpace(skelPath) || !File.Exists(skelPath))return null;
        try
        {
            // The original exporter sometimes renamed native TextAsset names.
            // The verified exact bytes define identity, not a guessed suffix.
            using var stream=File.OpenRead(skelPath);
            string hash=Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            return string.Equals(hash,rig.Sha256,StringComparison.OrdinalIgnoreCase)?rig:null;
        }
        catch{return null;}
    }

    private static void Ensure()
    {
        lock(Gate)
        {
            if(_rows!=null)return;
            _rows=new(StringComparer.OrdinalIgnoreCase);
            string root=ContentPaths.Root??"";
            const string name="gen2_battle_prefab_exact.json";
            string[] candidates=
            {
                Path.Combine(root,"leaders","spine",name),
                Path.Combine(root,"..","leaders","spine",name),
                Path.Combine(Directory.GetCurrentDirectory(),"leaders","spine",name),
            };
            foreach(var path in candidates)
            {
                if(!File.Exists(path))continue;
                try
                {
                    using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
                    var raw=doc.RootElement;
                    if(raw.GetProperty("schema").GetString()!="reshadow-gen2-battle-prefab-exact/v1")continue;
                    var tmp=new Dictionary<string,Prefab>(StringComparer.OrdinalIgnoreCase);
                    foreach(var entry in raw.GetProperty("rows").EnumerateObject())
                    {
                        try
                        {
                            var settings=entry.Value.GetProperty("settings");
                            if(settings.GetArrayLength()!=1)continue;
                            var setting=settings[0].GetProperty("fields");
                            var rigs=entry.Value.GetProperty("rigs");
                            bool skip=ReadBool(setting,"IsSkipAdjustment");
                            var front=ParseRig(rigs,"front",false);
                            if(front==null)continue;
                            var back=ParseRig(rigs,"back",skip);
                            var show=new List<string>();
                            if(setting.TryGetProperty("_showBackSpineList",out var items)&&items.ValueKind==JsonValueKind.Array)
                                foreach(var item in items.EnumerateArray())
                                    if(item.ValueKind==JsonValueKind.String&&!string.IsNullOrEmpty(item.GetString()))show.Add(item.GetString());
                            bool hasBack=setting.TryGetProperty("_back",out var br)&&br.TryGetProperty("pathId",out var bi)&&bi.ValueKind==JsonValueKind.String;
                            tmp[entry.Name]=new Prefab(entry.Name,front,back,hasBack,skip,ReadBool(setting,"IsOppoExcite"),
                                ReadBool(setting,"IsSkipOpponentEvolveTimeline"),show);
                        }
                        catch{ /* malformed or unresolved role, keep existing marked fallback */ }
                    }
                    if(tmp.Count>0){_rows=tmp;return;}
                }
                catch(Exception ex){GD.PushWarning("[leader-native-prefab] metadata load: "+ex.Message);}
            }
        }
    }
    internal readonly record struct Projection(Vector2 X,Vector2 Y,Vector2 Origin)
    {
        internal Vector2 Map(float x,float y)=>Origin+X*x+Y*y;
    }
    internal sealed record Host(Transform3D Attach,Transform3D MaskToParent,Vector2 MaskCenter,Vector2 MaskSize)
    {
        internal Projection MakeProjection(Rig rig,Vector2 viewport)
        {
            // Parent-relative native placement, calibrated only to our custom
            // existing arch. No per-character bounding-box or head re-fit.
            float pp=MathF.Min(viewport.X/MaskSize.X,viewport.Y/MaskSize.Y);
            var m=Attach*rig.IdleTransform;
            var origin=viewport*.5f+new Vector2(m.Origin.X-MaskCenter.X,MaskCenter.Y-m.Origin.Y)*pp;
            var x=new Vector2(m.Basis.X.X,-m.Basis.X.Y)*rig.AssetScale*pp;
            var y=new Vector2(m.Basis.Y.X,-m.Basis.Y.Y)*rig.AssetScale*pp;
            return new Projection(x,y,origin);
        }
    }

    internal static Host GetHost(bool foe,string classId=null)
    {
        lock(Gate)
        {
            if(!_hostsLoaded)
            {
                _hostsLoaded=true;
                string root=ContentPaths.Root??"";
                const string name="gen2_encampment_hosts.json";
                string[] files={Path.Combine(root,"leaders","spine",name),Path.Combine(root,"..","leaders","spine",name),Path.Combine(Directory.GetCurrentDirectory(),"leaders","spine",name)};
                foreach(var file in files)
                {
                    if(!File.Exists(file))continue;
                    try
                    {
                        using var doc=JsonDocument.Parse(File.ReadAllBytes(file));
                        var source=doc.RootElement;
                        if(source.GetProperty("schema").GetString()!="reshadow-gen2-encampment-host-exact/v1")continue;
                        var rows=source.GetProperty("rows");
                        _allyHost=ParseHost(rows.GetProperty("ally"));
                        _opponentHost=ParseHost(rows.GetProperty("opponent"));
                        if(_allyHost!=null&&_opponentHost!=null)
                        {
                            LoadSpecialMasks(Path.GetDirectoryName(file)??"");
                            break;
                        }
                    }
                    catch(Exception ex){GD.PushWarning("[leader-native-host] metadata load: "+ex.Message);}
                }
            }
            if(classId!=null&&_specialHosts.TryGetValue(classId,out var special))return foe?special.Opponent:special.Ally;
            return foe?_opponentHost:_allyHost;
        }
    }
    private static Host ParseHost(JsonElement row)
    {
        var attach=ReadMatrix(row.GetProperty("attachToCommonParentMatrix"));
        var mask=ReadMatrix(row.GetProperty("maskToCommonParentMatrix"));
        return HostWithSprite(attach,mask,row.GetProperty("maskSprite"));
    }
    private static Host HostWithSprite(Transform3D attach,Transform3D mask,JsonElement sprite)
    {
        var rect=sprite.GetProperty("rect");
        float width=ReadFloat(rect,"width",0),height=ReadFloat(rect,"height",0),ppu=ReadFloat(sprite,"pixelsPerUnit",0);
        if(width<=0||height<=0||ppu<=0)return null;
        var pivot=sprite.GetProperty("pivot");
        var box=sprite.GetProperty("logicalAlphaBboxTopLeft").GetProperty("127");
        if(pivot.GetArrayLength()!=2||box.GetArrayLength()!=4)return null;
        float x0=(box[0].GetSingle()-width*pivot[0].GetSingle())/ppu;
        float x1=(box[2].GetSingle()-width*pivot[0].GetSingle())/ppu;
        float y0=(height*pivot[1].GetSingle()-box[3].GetSingle())/ppu;
        float y1=(height*pivot[1].GetSingle()-box[1].GetSingle())/ppu;
        var p0=mask*new Vector3(x0,y0,0);var p1=mask*new Vector3(x0,y1,0);
        var p2=mask*new Vector3(x1,y0,0);var p3=mask*new Vector3(x1,y1,0);
        var min=new Vector2(MathF.Min(MathF.Min(p0.X,p1.X),MathF.Min(p2.X,p3.X)),MathF.Min(MathF.Min(p0.Y,p1.Y),MathF.Min(p2.Y,p3.Y)));
        var max=new Vector2(MathF.Max(MathF.Max(p0.X,p1.X),MathF.Max(p2.X,p3.X)),MathF.Max(MathF.Max(p0.Y,p1.Y),MathF.Max(p2.Y,p3.Y)));
        var size=max-min;
        if(!size.IsFinite()||size.X<=0||size.Y<=0)return null;
        return new Host(attach,mask,(min+max)*.5f,size);
    }
    private static void LoadSpecialMasks(string dir)
    {
        string file=Path.Combine(dir,"gen2_encampment_masks.json");
        if(!File.Exists(file))return;
        try
        {
            using var doc=JsonDocument.Parse(File.ReadAllBytes(file));
            var source=doc.RootElement;
            if(source.GetProperty("schema").GetString()!="reshadow-gen2-individual-encampment-masks/v1")return;
            var rows=source.GetProperty("masks");
            foreach(var entry in source.GetProperty("byClass").EnumerateObject())
            {
                string id=entry.Value.ValueKind==JsonValueKind.String?entry.Value.GetString():entry.Value.GetRawText();
                if(!rows.TryGetProperty(id,out var row))continue;
                try
                {
                    var sprite=row.TryGetProperty("sprite",out var sp)?sp:row;
                    var ally=HostWithSprite(_allyHost.Attach,_allyHost.MaskToParent,sprite);
                    var foe=HostWithSprite(_opponentHost.Attach,_opponentHost.MaskToParent,sprite);
                    if(ally!=null&&foe!=null)_specialHosts[entry.Name]=(ally,foe);
                }
                catch{/* native fallback if specific Sprite was missing/invalid */}
            }
        }
        catch(Exception ex){GD.PushWarning("[leader-native-host] special mask metadata: "+ex.Message);}
    }
    private static Transform3D ReadMatrix(JsonElement j)
    {
        if(j.GetArrayLength()!=4)throw new FormatException("4x4 matrix");
        float F(int a,int b)=>j[a][b].GetSingle();
        var x=new Vector3(F(0,0),F(1,0),F(2,0));var y=new Vector3(F(0,1),F(1,1),F(2,1));
        var z=new Vector3(F(0,2),F(1,2),F(2,2));var p=new Vector3(F(0,3),F(1,3),F(2,3));
        if(!x.IsFinite()||!y.IsFinite()||!z.IsFinite()||!p.IsFinite())throw new FormatException("nonfinite matrix");
        return new Transform3D(new Basis(x,y,z),p);
    }

    private static bool ReadBool(JsonElement e,string name)
        => e.TryGetProperty(name,out var v)&&(v.ValueKind==JsonValueKind.True||(v.ValueKind==JsonValueKind.Number&&v.GetInt32()!=0));
    private static float ReadFloat(JsonElement e,string name,float fallback)
        => e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetSingle(out float n)&&float.IsFinite(n)?n:fallback;
    private static Vector3 Vec3(JsonElement e)
    {
        if(e.ValueKind!=JsonValueKind.Array||e.GetArrayLength()!=3)throw new FormatException("TRS vector");
        var v=new Vector3(e[0].GetSingle(),e[1].GetSingle(),e[2].GetSingle());
        if(!v.IsFinite())throw new FormatException("nonfinite TRS");
        return v;
    }
    private static Rig ParseRig(JsonElement rigs,string name,bool preserveRolePosition)
    {
        if(!rigs.TryGetProperty(name,out var r)||r.ValueKind!=JsonValueKind.Object||
            !ReadBool(r,"extractedSkelMatches"))return null;
        string sha=r.GetProperty("extractedSkelSha256").GetString();
        if(sha==null||sha.Length!=64||sha!=r.GetProperty("skeletonTextAssetSha256").GetString())return null;
        var chain=r.GetProperty("chain");
        int role=r.GetProperty("roleChainIndex").GetInt32();
        if(chain.ValueKind!=JsonValueKind.Array||role<0||role>=chain.GetArrayLength()||chain.GetArrayLength()>32)return null;
        string parent=r.GetProperty("rootPathId").GetString();
        var idle=Transform3D.Identity;
        var cutIn=Transform3D.Identity;
        int index=0;
        foreach(var node in chain.EnumerateArray())
        {
            if(node.GetProperty("parentPathId").GetString()!=parent)return null;
            parent=node.GetProperty("pathId").GetString();
            if(index==role&&parent!=r.GetProperty("rolePathId").GetString())return null;
            var pos=Vec3(node.GetProperty("position"));
            var scale=Vec3(node.GetProperty("scale"));
            var qv=node.GetProperty("rotation");
            if(qv.GetArrayLength()!=4)return null;
            var q=new Quaternion(qv[0].GetSingle(),qv[1].GetSingle(),qv[2].GetSingle(),qv[3].GetSingle());
            if(!q.IsFinite()||q.LengthSquared()<.0001f)return null;
            q=q.Normalized();
            var basis=new Basis((q*Vector3.Right)*scale.X,(q*Vector3.Up)*scale.Y,(q*Vector3.Back)*scale.Z);
            idle=idle*new Transform3D(basis,pos);
            // Native OutFrame overwrites role-local position with the common
            // EvolveStartPosition, except the original skip-adjustment back.
            // The flat renderer places this common anchor separately; retain
            // all other authored positions/scales/rotations from the chain.
            cutIn=cutIn*new Transform3D(basis,index==role&&!preserveRolePosition?Vector3.Zero:pos);
            index++;
        }
        float s=ReadFloat(r,"scale",0f),time=ReadFloat(r,"timeScale",1f),mix=ReadFloat(r,"defaultMix",.2f);
        if(s<=0f||time<=0f||mix<0f)return null;
        return new Rig(r.GetProperty("extractedSkelName").GetString(),sha,r.GetProperty("skin").GetString()??"",
            time,ReadBool(r,"flipX"),ReadBool(r,"flipY"),ReadBool(r,"useClipping"),
            r.GetProperty("initialAnimation").GetString()??"",s,mix,idle,cutIn);
    }
}
