using System;
using System.Collections.Generic;
using System.Threading;
using Godot;
using ShadowverseFan.Ui.Battle;

namespace ShadowverseFan.Ui;

public static partial class CardArtLoader
{
    // Optional small CPU-only sidecar for the SAME already-authorized
    // base-art prefetch. Nothing is looked up or decoded from disk here.
    // At most 64 x 96x96 RGBA8+mips (49152 byte reservation each) = 3 MiB,
    // independent of the existing 96 MiB speculative base cache. One
    // base worker creates at most one sidecar at a time; the existing
    // >=24 MiB transient-headroom estimate covers its temporary crop.
    // Combined bounded speculative estimate <124 MiB; no GPU texture
    // is allocated until actual LoadCircleCenter demand.
    private const int PreparedCircleSize=96;
    private const int PreparedCircleLimit=64;
    private const long PreparedCircleImageLimit=96L*96*4*4/3;
    private const long PreparedCircleByteLimit=PreparedCircleLimit*PreparedCircleImageLimit;

    private sealed class PreparedCircle
    {
        internal readonly int Generation;
        internal readonly Image Image;
        internal readonly long Bytes;
        // Assigned ONLY by main thread when the exact worker base Image
        // was used to create the published canonical GPU texture.
        internal Texture2D BoundTexture;
        internal PreparedCircle(int generation,Image image,long bytes)
        {Generation=generation;Image=image;Bytes=bytes;}
    }

    // Do not depend on cross-partial static initialization ordering.
    private static readonly Dictionary<string,PreparedCircle> _preparedCircles=new(
        OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    private static long _preparedCircleBytes;
    private static long _preparedCircleTakeCount;

    /// <summary>Monotonic diagnostic receipt; compare before/after actual circle demand.</summary>
    internal static long PreparedCircleTakeCount
    {
        get { lock(_prefetchGate)return _preparedCircleTakeCount; }
    }

    internal static int PreparedCircleCount
    {
        get { lock(_prefetchGate)return _preparedCircles.Count; }
    }
    internal static long PreparedCircleBytes
    {
        get { lock(_prefetchGate)return _preparedCircleBytes; }
    }

    /// <summary>
    /// Called by the one existing CPU base-image worker, once, with the
    /// independently owned decoded base image that the normal prefetch
    /// already produced. MakeCircleFromSource is shared with the actual
    /// cold path, and must not mutate or dispose this input. Returned
    /// sidecar is worker-owned until PublishPreparedCircleUnderGate.
    /// No disk reads, textures, active art preferences or game state here.
    /// </summary>
    private static Image BuildPreparedCircleOnWorker(Image decoded)
    {
        if(decoded==null||decoded.IsEmpty())return null;
        lock(_prefetchGate)
        {
            // Leave room for at most one additional in-flight image.
            if(!_prefetchActive||_preparedCircles.Count>=PreparedCircleLimit||
                _preparedCircleBytes+PreparedCircleImageLimit>PreparedCircleByteLimit)return null;
        }
        Image result=null;
        try
        {
            result=MakeCircleFromSource(decoded);
            // Never transfer/dispose the same Image that still belongs to
            // the base worker, even if a future shared helper changes.
            if(ReferenceEquals(result,decoded))return null;
            if(result!=null&&!result.IsEmpty()&&result.GetWidth()==PreparedCircleSize&&
                result.GetHeight()==PreparedCircleSize&&result.GetFormat()==Image.Format.Rgba8&&
                result.GetDataSize()>0&&result.GetDataSize()<=PreparedCircleImageLimit)
            {
                return result;
            }
        }
        catch { }
        result?.Dispose();
        return null;
    }

    /// <summary>
    /// Called inside _prefetchGate, with the matching base job's exact
    /// canonical path and generation, BEFORE that base image enters the
    /// ready queue. Always consumes ownership of circle, including error
    /// and cancellation paths. The caller must set its variable to null.
    /// </summary>
    private static void PublishPreparedCircleUnderGate(string path,int generation,Image circle)
    {
        if(circle==null)return;
        bool store=false;
        try
        {
            if(!Monitor.IsEntered(_prefetchGate)||!_prefetchActive||
                generation!=_prefetchGeneration||string.IsNullOrEmpty(path)||
                _preparedCircles.ContainsKey(path)||_preparedCircles.Count>=PreparedCircleLimit)return;
            long bytes=circle.GetDataSize();
            if(circle.GetWidth()!=PreparedCircleSize||circle.GetHeight()!=PreparedCircleSize||
                circle.GetFormat()!=Image.Format.Rgba8||bytes<=0||bytes>PreparedCircleImageLimit||
                _preparedCircleBytes+bytes>PreparedCircleByteLimit)return;
            _preparedCircles.Add(path,new PreparedCircle(generation,circle,bytes));
            _preparedCircleBytes+=bytes;
            store=true;
        }
        catch { /* sidecar failure must never stop the base worker */ }
        finally
        {
            if(!store)circle.Dispose();
        }
    }

    /// <summary>
    /// MAIN thread only. Call immediately after the exact corresponding
    /// base prefetch Image is uploaded and the resulting Texture2D is
    /// placed in _resolvedTextures[path]. Never bind a separately decoded
    /// synchronous fallback: it may represent different file bytes.
    /// </summary>
    private static void BindPreparedCircleToTexture(string path,int generation,Texture2D actual)
    {
        if(actual==null||string.IsNullOrEmpty(path))return;
        if(!_resolvedTextures.TryGetValue(path,out var entry)||!ReferenceEquals(entry.Texture,actual))return;
        lock(_prefetchGate)
        {
            if(!_prefetchActive||generation!=_prefetchGeneration||
                !_preparedCircles.TryGetValue(path,out var circle)||
                circle.Generation!=generation||circle.BoundTexture!=null)return;
            circle.BoundTexture=actual;
        }
    }

    /// <summary>
    /// MAIN-thread actual circle demand. Require exact canonical path
    /// registered by actual card resolution, the actual Texture2D in the
    /// canonical cache, same worker-source bound reference and generation.
    /// A preferred variant change, pool change, invalidation, unbound
    /// synchronous fallback or another card's image never yields a hit.
    /// On success ownership transfers to caller (must Dispose after upload).
    /// </summary>
    private static Image TryTakePreparedCircle(int artId,Texture2D actual)
    {
        if(artId<=0||actual==null||!_pathsByCard.TryGetValue(artId,out var paths))return null;
        lock(_prefetchGate)
        {
            if(!_prefetchActive)return null;
            foreach(string path in paths)
            {
                if(!_resolvedTextures.TryGetValue(path,out var entry)||
                    !ReferenceEquals(entry.Texture,actual)||
                    !_preparedCircles.TryGetValue(path,out var circle)||
                    circle.Generation!=_prefetchGeneration||
                    !ReferenceEquals(circle.BoundTexture,actual))continue;
                _preparedCircles.Remove(path);
                _preparedCircleBytes-=circle.Bytes;
                _preparedCircleTakeCount++;
                BattleFrameTrace.Mark("art.circlePrefetchHit");
                return circle.Image;
            }
        }
        return null;
    }

    // Main + gate only, before discarding an untouched uploaded normal
    // speculation. Never remove another generation's or unbound sidecar.
    private static void DropPreparedCircleBindingUnderGate(string path,Texture2D exact)
    {
        if(!Monitor.IsEntered(_prefetchGate)||
            !_preparedCircles.TryGetValue(path,out var circle)||
            circle.Generation!=_prefetchGeneration||
            !ReferenceEquals(circle.BoundTexture,exact))return;
        _preparedCircles.Remove(path);
        _preparedCircleBytes-=circle.Bytes;
        circle.Image.Dispose();
    }

    /// <summary>
    /// Called inside the existing generation reset/invalidation lock.
    /// A worker holding an old sidecar is not waited on: publish rejects
    /// its generation and disposes the image after CPU work completes.
    /// </summary>
    private static void ResetPreparedCirclesUnderGate()
    {
        if(!Monitor.IsEntered(_prefetchGate))return;
        foreach(var item in _preparedCircles.Values)item.Image.Dispose();
        _preparedCircles.Clear();
        _preparedCircleBytes=0;
    }
}
