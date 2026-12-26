using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Godot;
using ShadowverseFan.KernelV3.Ast;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Cosmetic metadata travels alongside its exact card pack. No AST, neural
/// observations, deck save, network action or game rule references this file.
/// Preload once before the game menu; hot lookup is an in-memory dictionary.
/// </summary>
internal static class DiyFxProfiles
{
    private const string FileName="vfx_profiles.json";
    internal static readonly DiyVfxDraft Empty=new(null,null);
    private static readonly Dictionary<(string pack,int id),DiyVfxDraft> Cached=new();
    private static bool _warm;

    internal static void Warm()
    {
        if(_warm)return;
        _warm=true;
        string root=ContentPaths.DataRoot;
        if(!Directory.Exists(root))return;
        foreach(string pool in Directory.GetDirectories(root))
        foreach(string dir in Directory.GetDirectories(pool))
        {
            if(!File.Exists(Path.Combine(dir,"pack.json")) || !File.Exists(Path.Combine(dir,FileName)))continue;
            string pack=Path.GetFileName(dir);
            try
            {
                foreach(var (id,draft) in Read(Path.Combine(dir,FileName)))
                    if(!Cached.TryAdd((pack,id),draft)) throw new FormatException("duplicate pack/card");
            }
            catch(Exception ex)
            {
                foreach(var key in Cached.Keys.Where(k=>k.pack==pack).ToArray())Cached.Remove(key);
                GD.PushWarning("[DIY VFX] invalid cosmetic metadata for "+pack+": "+ex.GetType().Name);
            }
        }
    }

    internal static DiyVfxDraft Get(string pack,int id)
    {
        Warm();
        return id>0 && !string.IsNullOrEmpty(pack) && Cached.TryGetValue((pack,id),out var d)?d:Empty;
    }

    internal static DiyVfxDraft ForKind(DiyVfxDraft d,CardKind kind)
    {
        d??=Empty;
        return kind switch
        {
            CardKind.Follower=>d,
            CardKind.Amulet=>new(null,d.Entry),
            CardKind.Spell=>new(null,d.Entry is {FullScreen:true}?d.Entry:null),
            _=>Empty,
        };
    }

    private static AttackFxProfile ParseAttack(JsonElement obj)
    {
        var (template,primary,secondary,strength,duration)=BattleFxProfiles.ParseFx(obj);
        if(!BattleFxProfiles.AttackTemplates.Contains(template)||duration<.50f||duration>.70f)
            throw new FormatException("attack template/duration");
        return new(template,primary,secondary,strength,duration);
    }
    private static EntryFxProfile ParseEntry(JsonElement obj)
    {
        var (template,primary,secondary,strength,duration)=BattleFxProfiles.ParseFx(obj);
        bool full=BattleFxProfiles.IsFullTemplate(template);
        bool movie=BattleFxProfiles.IsMovieTemplate(template);
        float min=movie ? .95f : full ? 1.5f : .40f, max=movie ? 1.30f : full ? 3.5f : .65f;
        if((!full&&!BattleFxProfiles.LocalTemplates.Contains(template))||duration<min||duration>max)
            throw new FormatException("entry template/duration");
        return new(template,primary,secondary,strength,duration,full);
    }

    private static Dictionary<int,DiyVfxDraft> Read(string file)
    {
        var rows=new Dictionary<int,DiyVfxDraft>();
        if(!File.Exists(file))return rows;
        using var f=File.OpenRead(file);
        if(f.Length>524288)throw new FormatException("DIY profile file too large");
        using var doc=JsonDocument.Parse(f);
        var root=doc.RootElement;
        BattleFxProfiles.Shape(root,["schema","cards"],[]);
        if(root.GetProperty("schema").GetInt32()!=1)throw new FormatException("schema");
        var cards=root.GetProperty("cards");
        if(cards.ValueKind!=JsonValueKind.Array||cards.GetArrayLength()>2048)throw new FormatException("rows");
        foreach(var row in cards.EnumerateArray())
        {
            BattleFxProfiles.Shape(row,["id"],["attack","entry"]);
            int id=row.GetProperty("id").GetInt32();
            AttackFxProfile? attack=row.TryGetProperty("attack",out var a)?ParseAttack(a):null;
            EntryFxProfile? entry=row.TryGetProperty("entry",out var e)?ParseEntry(e):null;
            if(id<=0||attack==null&&entry==null||!rows.TryAdd(id,new(attack,entry)))
                throw new FormatException("card key");
        }
        return rows;
    }

    private static object Fx(string template,Color p,Color q,float strength,float duration)
        =>new {template,primary="#"+p.ToHtml(false),secondary="#"+q.ToHtml(false),strength,duration};

    internal static bool TrySave(string pack,int id,DiyVfxDraft draft,out string message)
    {
        message="";
        string tmp=null;
        try
        {
            Warm();
            if(id<=0||string.IsNullOrWhiteSpace(pack)||Path.GetFileName(pack)!=pack)
                throw new ArgumentException("无效的卡包或卡号");
            string dir=ContentPaths.PackDirectory(pack);
            if(dir==null||!File.Exists(Path.Combine(dir,"pack.json")))
                throw new IOException("找不到保存后的卡包");
            string root=Path.GetFullPath(ContentPaths.DataRoot)+Path.DirectorySeparatorChar;
            if(!Path.GetFullPath(dir).StartsWith(root,StringComparison.OrdinalIgnoreCase))
                throw new IOException("卡包目录不在游戏数据范围内");
            string file=Path.Combine(dir,FileName);
            // Refuse to overwrite an invalid externally edited file. Normal
            // edits merge the latest existing rows, never wipe other cards.
            var rows=Read(file);
            draft??=Empty;
            if(draft.Attack==null&&draft.Entry==null)
            {
                if(!rows.Remove(id)){Cached.Remove((pack,id));return true;}
            }
            else rows[id]=draft;
            var output=new List<Dictionary<string,object>>();
            foreach(var (key,row) in rows.OrderBy(r=>r.Key))
            {
                var item=new Dictionary<string,object>{{"id",key}};
                if(row.Attack is {} a)item["attack"]=Fx(a.Template,a.Primary,a.Secondary,a.Strength,a.Duration);
                if(row.Entry is {} e)item["entry"]=Fx(e.Template,e.Primary,e.Secondary,e.Strength,e.Duration);
                output.Add(item);
            }
            tmp=file+".tmp-"+Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp,JsonSerializer.Serialize(new {schema=1,cards=output},
                new JsonSerializerOptions{WriteIndented=true}));
            var verified=Read(tmp); // exact persisted format must pass reader
            if(File.Exists(file))File.Replace(tmp,file,null);
            else File.Move(tmp,file);
            tmp=null;
            foreach(var key in Cached.Keys.Where(k=>k.pack==pack).ToArray())Cached.Remove(key);
            foreach(var (key,row) in verified)Cached[(pack,key)]=row;
            return true;
        }
        catch(Exception ex)
        {
            message="特效保存失败："+ex.Message;
            return false;
        }
        finally
        {
            if(tmp!=null && File.Exists(tmp))try{File.Delete(tmp);}catch(Exception){}
        }
    }

    // Reset only the in-memory cache in the explicit isolated restart proof.
    internal static void RefreshInstalledPacks(){Cached.Clear();_warm=false;Warm();}
    internal static void ReloadForShot()=>RefreshInstalledPacks();
}
