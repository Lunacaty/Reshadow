using System;
using System.Collections.Generic;
using System.Threading;
using Godot;
using ShadowverseFan.Ui.Battle;

namespace ShadowverseFan.Ui;

public static partial class CardArtLoader
{
    // Exact, optional board raster sidecar for an already authorized base
    // prefetch. Fixed geometry has 524880 RGBA8+mip bytes per image; enforce
    // both count <=8 and 4 MiB hard bytes (seven currently fit). Existing
    // single CPU worker owns at most one additional transient image and
    // source/destination arrays, already within its transient headroom.
    private const int PreparedBoardClipLimit=8;
    private const long PreparedBoardClipByteLimit=4L*1024*1024;
    private const int BoardClipIntentLimit=256;

    private sealed class PreparedBoardClip
    {
        internal readonly int Generation,Geometry;
        internal readonly Image Image;
        internal readonly long Bytes;
        internal Texture2D BoundTexture;
        internal PreparedBoardClip(int generation,Image image,long bytes)
        {Generation=generation;Geometry=BoardUnitWidget.BoardClipGeometryVersion;Image=image;Bytes=bytes;}
    }

    // Cross-partial static initialization must not depend on another
    // partial's field ordering; use the same canonical path comparison.
    private static readonly HashSet<string> _boardClipIntent=new(
        OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    private static readonly Dictionary<string,PreparedBoardClip> _preparedBoardClips=new(
        OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    private static long _preparedBoardClipBytes,_preparedBoardClipTakes,_preparedBoardClipMisses,_preparedBoardClipUploads;

    internal static int PreparedBoardClipCount { get { lock(_prefetchGate)return _preparedBoardClips.Count; } }
    internal static long PreparedBoardClipBytes { get { lock(_prefetchGate)return _preparedBoardClipBytes; } }
    internal static long PreparedBoardClipTakeCount { get { lock(_prefetchGate)return _preparedBoardClipTakes; } }
    internal static long PreparedBoardClipMissCount { get { lock(_prefetchGate)return _preparedBoardClipMisses; } }
    internal static long PreparedBoardClipUploadCount { get { lock(_prefetchGate)return _preparedBoardClipUploads; } }

    // Only QueuePrefetch callers with explicit public/own-known board-art
    // intent can set this: no runtime entity, future hidden state, or
    // additional path resolution within the worker.
    private static void RegisterBoardClipIntentUnderGate(string path)
    {
        if(_boardClipIntent.Count<BoardClipIntentLimit)_boardClipIntent.Add(path);
    }

    private static bool BoardClipFitsUnderGate()
        =>_preparedBoardClips.Count<PreparedBoardClipLimit&&
          _preparedBoardClipBytes+BoardUnitWidget.BoardClipMipBytes<=PreparedBoardClipByteLimit;

    private static Image BuildPreparedBoardClipOnWorker(string path,int generation,Image decoded)
    {
        lock(_prefetchGate)
        {
            // Don't start optional work for urgent base jobs or behind any
            // scheduled urgent work. A newly arriving urgent request can
            // encounter only one already-running bounded raster. No waiting,
            // second decode, second worker or speculative rendering.
            if(!_prefetchActive||generation!=_prefetchGeneration||_prefetchUrgent.Count!=0||
                !_boardClipIntent.Contains(path)||_preparedBoardClips.ContainsKey(path)||
                !BoardClipFitsUnderGate())return null;
        }
        Image result=null;
        try
        {
            result=BoardUnitWidget.BuildBoardClipFromDecoded(decoded);
            if(ReferenceEquals(result,decoded))return null; // base retains ownership
            if(result!=null&&result.GetDataSize()==BoardUnitWidget.BoardClipMipBytes)
                return result;
        }
        catch { }
        result?.Dispose();return null;
    }

    // Under the existing worker completion gate, before its exact base
    // image is published. Always consumes ownership of supplied sidecar.
    private static void PublishPreparedBoardClipUnderGate(string path,int generation,Image clip)
    {
        if(clip==null)return;
        bool stored=false;
        try
        {
            if(!Monitor.IsEntered(_prefetchGate)||!_prefetchActive||generation!=_prefetchGeneration||
                !_boardClipIntent.Contains(path)||_preparedBoardClips.ContainsKey(path)||!BoardClipFitsUnderGate())return;
            long bytes=clip.GetDataSize();
            if(bytes!=BoardUnitWidget.BoardClipMipBytes||
                clip.GetWidth()!=BoardUnitWidget.BoardClipPixelWidth||clip.GetHeight()!=BoardUnitWidget.BoardClipPixelHeight||
                clip.GetFormat()!=Image.Format.Rgba8||!clip.HasMipmaps())return;
            _preparedBoardClips.Add(path,new PreparedBoardClip(generation,clip,bytes));
            _preparedBoardClipBytes+=bytes;
            stored=true;
            TracePrefetchLifecycleUnderGate("boardClipPrepared",path);
        }
        catch { /* optional, never interrupt the base job */ }
        finally { if(!stored)clip.Dispose(); }
    }

    private static void BindPreparedBoardClipToTexture(string path,int generation,Texture2D actual)
    {
        if(actual==null||!_resolvedTextures.TryGetValue(path,out var entry)||!ReferenceEquals(actual,entry.Texture))return;
        lock(_prefetchGate)
        {
            if(!_prefetchActive||generation!=_prefetchGeneration||
                !_preparedBoardClips.TryGetValue(path,out var clip)||clip.Generation!=generation||
                clip.Geometry!=BoardUnitWidget.BoardClipGeometryVersion||clip.BoundTexture!=null)return;
            clip.BoundTexture=actual;
        }
    }

    // MAIN actual board draw only. Both isAmulet values currently use the
    // identical versioned silhouette and crop. Check the exact actual art
    // ID's resolved canonical path as well as the same GPU reference made
    // from that worker source, never a separate cold/variant/pack texture.
    // Success transfers Image ownership to caller.
    internal static Image TryTakePreparedBoardClip(int artId,Texture2D actual,bool isAmulet)
    {
        _=isAmulet;
        lock(_prefetchGate)
        {
            if(!_prefetchActive)return null;
            if(artId>0&&actual!=null&&_pathsByCard.TryGetValue(artId,out var paths))
                foreach(string path in paths)
                {
                    if(!_resolvedTextures.TryGetValue(path,out var entry)||!ReferenceEquals(actual,entry.Texture)||
                        !_preparedBoardClips.TryGetValue(path,out var clip)||clip.Generation!=_prefetchGeneration||
                        clip.Geometry!=BoardUnitWidget.BoardClipGeometryVersion||
                        !ReferenceEquals(clip.BoundTexture,actual))continue;
                    _preparedBoardClips.Remove(path);
                    _preparedBoardClipBytes-=clip.Bytes;
                    _preparedBoardClipTakes++;
                    TracePrefetchLifecycleUnderGate("boardClipTaken",path);
                    BattleFrameTrace.Mark("art.boardPreparedHit");
                    return clip.Image;
                }
            _preparedBoardClipMisses++;
            BattleFrameTrace.Mark("art.boardPreparedMiss");
            return null;
        }
    }

    internal static void RecordPreparedBoardClipUpload()
    {
        lock(_prefetchGate)_preparedBoardClipUploads++;
    }

    private static void RemovePreparedBoardClipUnderGate(string path,PreparedBoardClip clip)
    {
        _preparedBoardClips.Remove(path);
        _preparedBoardClipBytes-=clip.Bytes;
        clip.Image.Dispose();
    }

    private static void DropPreparedBoardClipBindingUnderGate(string path,Texture2D exact)
    {
        if(!Monitor.IsEntered(_prefetchGate)||
            !_preparedBoardClips.TryGetValue(path,out var clip)||clip.Generation!=_prefetchGeneration||
            !ReferenceEquals(clip.BoundTexture,exact))return;
        RemovePreparedBoardClipUnderGate(path,clip);
        TracePrefetchLifecycleUnderGate("boardClipReclaimed",path);
    }

    // An unmatched ready source may be discarded because actual demand
    // loaded it separately or its upload failed. Do not strand unbound
    // pieces in the small budget; never discard a successfully bound clip.
    private static void DiscardUnboundPreparedBoardClip(string path,int generation)
    {
        lock(_prefetchGate)
        {
            if(generation!=_prefetchGeneration||
                !_preparedBoardClips.TryGetValue(path,out var clip)||clip.Generation!=generation||
                clip.BoundTexture!=null)return;
            RemovePreparedBoardClipUnderGate(path,clip);
        }
    }

    private static void ResetPreparedBoardClipsUnderGate()
    {
        if(!Monitor.IsEntered(_prefetchGate))return;
        foreach(var clip in _preparedBoardClips.Values)clip.Image.Dispose();
        _preparedBoardClips.Clear();
        _boardClipIntent.Clear();
        _preparedBoardClipBytes=0;
    }
}
