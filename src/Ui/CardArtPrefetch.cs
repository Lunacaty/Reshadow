using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;
using ShadowverseFan.Ui.Battle;

namespace ShadowverseFan.Ui;

public static partial class CardArtLoader
{
    // Main-thread actual cache. Aliases (explicit pack vs mapped pack,
    // base vs a fallback variant) share only EXACT resolved physical paths.
    private sealed class ResolvedTexture
    {
        internal Texture2D Texture;
        internal long SpeculativeBytes;
        internal LinkedListNode<string> NormalSpeculationNode;
    }
    private static readonly StringComparer ArtPathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Dictionary<string,ResolvedTexture> _resolvedTextures=new(ArtPathComparer);
    private static readonly Dictionary<int,HashSet<string>> _pathsByCard=new();
    // Main-owned list of ONLY reclaimable uploaded speculations. Actual
    // demand (or urgent public interest) removes its node before promotion.
    private static readonly LinkedList<string> _normalUploadedSpeculation=new();
    private static readonly LinkedList<string> _ownBaseUploadedSpeculation=new();
    private static string CanonicalArtPath(string path) => Path.GetFullPath(path);

    private static void RememberPath(int cardId,string path)
    {
        if(!_pathsByCard.TryGetValue(cardId,out var paths))
            _pathsByCard[cardId]=paths=new HashSet<string>(ArtPathComparer);
        paths.Add(path);
    }

    private static Texture2D LoadResolvedTexture(int cardId,string resolved)
    {
        string path=CanonicalArtPath(resolved);
        RememberPath(cardId,path);
        if(_resolvedTextures.TryGetValue(path,out var cached))
        {
            if(cached.SpeculativeBytes!=0)
            {
                long consumedBytes=cached.SpeculativeBytes;
                cached.SpeculativeBytes=0;
                ProtectUploadedSpeculation(cached);
                ReleaseReservation(consumedBytes);
                TracePrefetchLifecycle("demandHit",path);
                BattleFrameTrace.Mark("art.prefetchHit");
            }
            else BattleFrameTrace.Mark("art.pathHit");
            return cached.Texture;
        }

        // Demand always wins. A ready CPU image can be uploaded directly for
        // this actual card. A queued or still-decoding image never delays it.
        var ready=TakePrepared(path);
        if(ready!=null)
        {
            try
            {
                using var timed=BattleFrameTrace.Measure("art.prefetchUpload");
                ImageTexture tex;
                using(BattleFrameTrace.MeasureManaged("art.prefetchDemandUpload"))
                    tex=ImageTexture.CreateFromImage(ready.Image);
                if(tex!=null)
                {
                    _resolvedTextures[path]=new ResolvedTexture{Texture=tex};
                    BindPreparedCircleToTexture(path,ready.Generation,tex);
                    BindPreparedBoardClipToTexture(path,ready.Generation,tex);
                    TracePrefetchLifecycle("demandReady",path);
                    BattleFrameTrace.Mark("art.prefetchHit");
                    return tex;
                }
            }
            catch { /* exact cold path remains available */ }
            finally
            {
                ready.Image.Dispose();
                DiscardUnboundPreparedBoardClip(path,ready.Generation);
                ReleaseReservation(ready.Bytes,ready.Generation);
            }
        }

        TracePrefetchLifecycle("demandMiss",path);
        BattleFrameTrace.ObserveColdArt(cardId,circle:false);
        using var img=LoadImageForTrace(path);
        if(img==null||img.IsEmpty())return null;
        var actual=CreateHighQualityTexture(img);
        if(actual!=null)_resolvedTextures[path]=new ResolvedTexture{Texture=actual};
        return actual;
    }

    private static void InvalidateResolvedPaths(int cardId)
    {
        if(!_pathsByCard.Remove(cardId,out var paths))return;
        var affected=new HashSet<Texture2D>(ReferenceEqualityComparer.Instance);
        foreach(var path in paths)
            if(_resolvedTextures.Remove(path,out var entry))affected.Add(entry.Texture);
        if(affected.Count==0)return;
        // Other logical card IDs and aliases may share this same file.
        // Remove their old references too, rather than retaining stale pixels.
        foreach(var k in new List<(string,int)>(_cache.Keys))
            if(affected.Contains(_cache[k]))_cache.Remove(k);
        foreach(var k in new List<(string,int)>(_evolvedCache.Keys))
            if(affected.Contains(_evolvedCache[k]))_evolvedCache.Remove(k);
        foreach(var k in new List<(string,int,int,bool)>(_variantCache.Keys))
            if(affected.Contains(_variantCache[k]))_variantCache.Remove(k);
        // Circle textures are derived copies and do not share actual references.
        // If an invalidated file had another card alias, clear that derived copy.
        foreach(var pair in _pathsByCard)
            if(pair.Value.Overlaps(paths))
            {
                foreach(var k in new List<(int,bool)>(_circleCache.Keys))
                    if(k.Item1==pair.Key)_circleCache.Remove(k);
                BoardUnitWidget.InvalidateArtCache(pair.Key);
            }
    }

    // At most one independent CPU decode worker. Queued/prepared/uploaded
    // speculative RGBA8+mips share a reservation ceiling; leave >=24 MiB
    // headroom for one decode/conversion/upload temporary (incl. stale job).
    // Admission only for PNGs with known dimensions within our image limit.
    private const long SpeculationLimit=96L*1024*1024;
    private const long MaxImageBytes=8L*1024*1024;
    private const int MaxRequests=128;
    private sealed record PrefetchWork(string Path,long Bytes,int Generation);
    private sealed record PrefetchReady(string Path,long Bytes,int Generation,Image Image,bool Urgent=false);
    private static readonly object _prefetchGate=new();
    private static readonly LinkedList<PrefetchWork> _prefetchQueue=new();
    // Deferred requests are canonical path metadata only; no pixel or GPU
    // allocation, no reservation until FIFO admission. The scheduled set owns
    // deduplication and MaxRequests across both deferred and active requests.
    private static readonly LinkedList<PrefetchWork> _prefetchDeferred=new();
    private static readonly List<PrefetchReady> _prefetchReady=new();
    private static readonly HashSet<string> _prefetchScheduled=new(ArtPathComparer);
    // Urgency is a property of a scheduled canonical path, including its
    // in-flight worker or ready image. No private state enters this set.
    private static readonly HashSet<string> _prefetchUrgent=new(ArtPathComparer);
    // Strongest tier persists for the entire generation even after a
    // speculative victim is reclaimed or later requested by another alias.
    // Only explicitly selected own-deck BASE definitions may set this bit.
    private static readonly HashSet<string> _ownDeckBasePaths=new(ArtPathComparer);
    // Global per-process-frame cap, shared by all urgent queue calls and
    // the regular pump. Do not reset it on battle/generation reset: those
    // can occur within the same Godot frame.
    private const int MaxUrgentReclaimsPerFrame=3;
    private static long _lastUrgentReclaimFrame=-1;
    private static int _urgentReclaimedInFrame;
    private static bool _prefetchActive,_prefetchWorkerRunning;
    private static int _prefetchGeneration;
    private static long _prefetchReserved;
    private static long _deferredAdded,_deferredAdmitted,_deferredCancelled;
    private static long _urgentDeferred,_urgentReclaimed;
    private static long _urgentReclaimedOwnBase,_urgentReclaimedOther;

    // Opt-in, bounded event receipt. No file writes, external paths or game
    // state. Only paths previously supplied to authorized QueuePrefetch in
    // this generation can be recorded on demand; basename is sanitized.
    internal readonly record struct PrefetchLifecycleEvent(string Kind,string Png,int Generation,
        long ReservedBytes,bool OwnDeckBase);
    internal const int PrefetchLifecycleEventLimit=512,PrefetchLifecyclePathLimit=256;
    private static bool _prefetchLifecycleEnabled;
    private static readonly List<PrefetchLifecycleEvent> _prefetchLifecycle=new(PrefetchLifecycleEventLimit);
    private static readonly HashSet<string> _prefetchLifecycleAllowed=new(ArtPathComparer);
    private static int _prefetchLifecycleDropped;

    private static bool LifecycleTraceRequested(string[] args)
        =>Array.Exists(args,x=>x.StartsWith("--shot=",StringComparison.Ordinal))&&
          Array.Exists(args,x=>x=="--art-prefetch-lifecycle");

    internal static void StartPrefetchLifecycleTrace()
    {
        if(!LifecycleTraceRequested(OS.GetCmdlineUserArgs()))return;
        lock(_prefetchGate)
        {
            _prefetchLifecycleEnabled=true;_prefetchLifecycle.Clear();
            _prefetchLifecycleAllowed.Clear();_prefetchLifecycleDropped=0;
        }
    }

    internal static void StopPrefetchLifecycleTrace()
    {
        lock(_prefetchGate){_prefetchLifecycleEnabled=false;_prefetchLifecycleAllowed.Clear();}
    }

    internal static PrefetchLifecycleEvent[] PrefetchLifecycleSnapshot()
    {
        lock(_prefetchGate)return _prefetchLifecycle.ToArray();
    }

    internal static int PrefetchLifecycleDroppedCount
    {get {lock(_prefetchGate)return _prefetchLifecycleDropped;}}

    private static void TracePrefetchLifecycle(string kind,string path)
    {
        if(!_prefetchLifecycleEnabled)return;
        lock(_prefetchGate)TracePrefetchLifecycleUnderGate(kind,path);
    }

    private static void TracePrefetchLifecycleUnderGate(string kind,string path,bool authorize=false)
    {
        if(!_prefetchLifecycleEnabled)return;
        if(path!=null)
        {
            if(authorize&&!_prefetchLifecycleAllowed.Contains(path))
            {
                if(_prefetchLifecycleAllowed.Count>=PrefetchLifecyclePathLimit){_prefetchLifecycleDropped++;return;}
                _prefetchLifecycleAllowed.Add(path);
            }
            if(!_prefetchLifecycleAllowed.Contains(path))return;
        }
        if(_prefetchLifecycle.Count>=PrefetchLifecycleEventLimit){_prefetchLifecycleDropped++;return;}
        string basename=path==null?"-":Path.GetFileName(path);
        if(path!=null)
        {
            // Numeric card PNG names only, never a directory or arbitrary
            // user filename. Length bound makes event memory predictable.
            bool safe=basename.Length<=32&&basename.EndsWith(".png",StringComparison.OrdinalIgnoreCase);
            for(int i=0;safe&&i<basename.Length-4;i++)
                safe=(basename[i]>='0'&&basename[i]<='9')||basename[i]=='_'||basename[i]=='e';
            if(!safe)basename="<art>";
        }
        _prefetchLifecycle.Add(new PrefetchLifecycleEvent(kind,basename,_prefetchGeneration,
            _prefetchReserved,path!=null&&_ownDeckBasePaths.Contains(path)));
    }

    internal static bool PrefetchPending
    {
        // Runnable work only: a deferred backlog blocked by already-uploaded
        // speculative textures must not make drain fixtures wait forever.
        get
        {
            lock(_prefetchGate)
                return _prefetchScheduled.Count>_prefetchDeferred.Count ||
                    (_prefetchActive&&_prefetchDeferred.First!=null&&
                     _prefetchReserved+_prefetchDeferred.First.Value.Bytes<=SpeculationLimit);
        }
    }

    internal static int PrefetchDeferredCount { get { lock(_prefetchGate)return _prefetchDeferred.Count; } }
    internal static int PrefetchScheduledCount { get { lock(_prefetchGate)return _prefetchScheduled.Count; } }
    internal static long PrefetchReservedBytes { get { lock(_prefetchGate)return _prefetchReserved; } }
    internal static long PrefetchDeferredAddedCount { get { lock(_prefetchGate)return _deferredAdded; } }
    internal static long PrefetchDeferredAdmittedCount { get { lock(_prefetchGate)return _deferredAdmitted; } }
    internal static long PrefetchDeferredCancelledCount { get { lock(_prefetchGate)return _deferredCancelled; } }
    internal static long PrefetchUrgentDeferredCount { get { lock(_prefetchGate)return _urgentDeferred; } }
    internal static long PrefetchUrgentReclaimedCount { get { lock(_prefetchGate)return _urgentReclaimed; } }
    internal static int PrefetchUrgentScheduledCount { get { lock(_prefetchGate)return _prefetchUrgent.Count; } }
    internal static long PrefetchUrgentReclaimedOwnDeckBaseCount { get { lock(_prefetchGate)return _urgentReclaimedOwnBase; } }
    internal static long PrefetchUrgentReclaimedOtherCount { get { lock(_prefetchGate)return _urgentReclaimedOther; } }

    internal static void BeginBattlePrefetch()
    {
        var args=OS.GetCmdlineUserArgs();
        if(!_prefetchLifecycleEnabled&&LifecycleTraceRequested(args))StartPrefetchLifecycleTrace();
        ResetBattleArtSpeculation(keepActive:false);
        if(Array.Exists(args,x=>x=="--no-battle-art-prefetch"))return;
        lock(_prefetchGate)_prefetchActive=true;
    }

    internal static void EndBattlePrefetch()=>ResetBattleArtSpeculation(keepActive:false);

    // Caller supplies only publicly known local deck composition / revealed
    // card IDs, not game state or opponent hand/order. Resolve on main thread
    // while pool and variant maps are stable. Worker receives an immutable path.
    internal static bool QueuePrefetch(int cardId,string packId,bool evolved=false,bool urgent=false,bool ownDeckBase=false,bool prepareBoardClip=false)
    {
        lock(_prefetchGate) if(!_prefetchActive)return false;
        if(cardId<=0)return false;
        int variant=GetPreferredVariant(cardId);
        var resolved=variant==0?ResolveArtFile(cardId,0,evolved,packId)
            :ResolveVariantArtFile(cardId,variant,evolved,packId);
        if(string.IsNullOrEmpty(resolved))return false;
        var path=CanonicalArtPath(resolved);
        lock(_prefetchGate)
        {
            if(!_prefetchActive)return false;
            bool upgraded=ownDeckBase&&!evolved&&_ownDeckBasePaths.Add(path);
            if(prepareBoardClip)RegisterBoardClipIntentUnderGate(path);
            if(_prefetchLifecycleEnabled&&!_prefetchLifecycleAllowed.Contains(path))
                TracePrefetchLifecycleUnderGate("request",path,authorize:true);
            else if(upgraded)TracePrefetchLifecycleUnderGate("ownBaseUpgrade",path);
            if(_resolvedTextures.TryGetValue(path,out var uploaded))
            {
                if(urgent)ProtectUploadedSpeculation(uploaded);
                else if(upgraded&&uploaded.NormalSpeculationNode?.List==_normalUploadedSpeculation)
                {
                    ProtectUploadedSpeculation(uploaded);
                    uploaded.NormalSpeculationNode=_ownBaseUploadedSpeculation.AddLast(path);
                }
                return true;
            }
        }
        long bytes=EstimateImageBytes(path);
        if(bytes<=0)
        {
            TracePrefetchLifecycle("headerRejected",path);
            return false;
        }
        lock(_prefetchGate)
        {
            if(!_prefetchActive)return false;
            if(_prefetchScheduled.Contains(path))
            {
                if(urgent)
                {
                    UpgradeUrgencyUnderGate(path);
                    TryReclaimForUrgentHeadUnderGate();
                    PromoteDeferredUnderGate();
                }
                return true;
            }
            if(_prefetchScheduled.Count>=MaxRequests)
            {
                // Only metadata can be displaced to make a new urgent slot.
                // Never cancel an already admitted/decoding/ready request.
                var tail=_prefetchDeferred.Last;
                if(!urgent||tail==null||_prefetchUrgent.Contains(tail.Value.Path))
                {TracePrefetchLifecycleUnderGate("requestCap",path);return false;}
                // Prefer newest lower-tier metadata, preserving relative
                // order of survivors. Fall back to own-base only if needed.
                var victim=tail;
                for(var candidate=tail;candidate!=null&&!_prefetchUrgent.Contains(candidate.Value.Path);
                    candidate=candidate.Previous)
                    if(!_ownDeckBasePaths.Contains(candidate.Value.Path)){victim=candidate;break;}
                TracePrefetchLifecycleUnderGate("metadataReclaimed",victim.Value.Path);
                _prefetchScheduled.Remove(victim.Value.Path);
                _prefetchDeferred.Remove(victim);
                RecordDeferredCancellationUnderGate();
            }
            var request=new PrefetchWork(path,bytes,_prefetchGeneration);
            _prefetchScheduled.Add(path);
            if(urgent)_prefetchUrgent.Add(path);
            if(_prefetchDeferred.Count!=0||_prefetchReserved+bytes>SpeculationLimit)
            {
                InsertByUrgencyUnderGate(_prefetchDeferred,request);
                _deferredAdded++;
                TracePrefetchLifecycleUnderGate("deferred",path);
                BattleFrameTrace.Mark("art.prefetchDeferred");
                if(urgent)
                {
                    RecordUrgentDeferredUnderGate();
                    TryReclaimForUrgentHeadUnderGate();
                }
                PromoteDeferredUnderGate();
            }
            else
            {
                _prefetchReserved+=bytes;
                InsertByUrgencyUnderGate(_prefetchQueue,request);
                TracePrefetchLifecycleUnderGate("admitted",path);
                StartPrefetchWorkerUnderGate();
            }
        }
        return true;
    }

    private static void ProtectUploadedSpeculation(ResolvedTexture entry)
    {
        if(entry.NormalSpeculationNode==null)return;
        entry.NormalSpeculationNode.List?.Remove(entry.NormalSpeculationNode);
        entry.NormalSpeculationNode=null;
    }

    private static void InsertByUrgencyUnderGate(LinkedList<PrefetchWork> list,PrefetchWork request)
    {
        if(_prefetchUrgent.Contains(request.Path))
        {
            var node=list.First;
            while(node!=null&&_prefetchUrgent.Contains(node.Value.Path))node=node.Next;
            if(node!=null){list.AddBefore(node,request);return;}
        }
        list.AddLast(request);
    }

    private static void RecordUrgentDeferredUnderGate()
    {
        _urgentDeferred++;
        BattleFrameTrace.Mark("art.prefetchUrgentDeferred");
    }

    private static void UpgradeUrgencyUnderGate(string path)
    {
        if(!_prefetchUrgent.Add(path))return;
        TracePrefetchLifecycleUnderGate("urgentUpgrade",path);
        bool Move(LinkedList<PrefetchWork> list)
        {
            for(var node=list.First;node!=null;node=node.Next)
                if(ArtPathComparer.Equals(node.Value.Path,path))
                {
                    var request=node.Value;
                    list.Remove(node);
                    InsertByUrgencyUnderGate(list,request);
                    return true;
                }
            return false;
        }
        if(Move(_prefetchDeferred))RecordUrgentDeferredUnderGate();
        else Move(_prefetchQueue); // ready/in-flight paths use urgency on take
    }

    // Main + gate only. Select oldest NORMAL uploads within the remaining
    // global frame quota; precheck that their combined bytes admit the
    // urgent head before evicting any. Never requeue victims automatically.
    private static void TryReclaimForUrgentHeadUnderGate()
    {
        var head=_prefetchDeferred.First;
        if(!_prefetchActive||head==null||!_prefetchUrgent.Contains(head.Value.Path))return;
        long need=_prefetchReserved+head.Value.Bytes-SpeculationLimit;
        if(need<=0)return;
        long frame=(long)Engine.GetProcessFrames();
        if(_lastUrgentReclaimFrame!=frame)
        {
            _lastUrgentReclaimFrame=frame;
            _urgentReclaimedInFrame=0;
        }
        int remaining=MaxUrgentReclaimsPerFrame-_urgentReclaimedInFrame;
        if(remaining<=0)return;
        long reclaimable=0;int count=0;
        // Lower-value dependency/other-deck candidates always precede own
        // selected base candidates, with oldest upload first inside each tier.
        var node=_normalUploadedSpeculation.First??_ownBaseUploadedSpeculation.First;
        while(node!=null&&count<remaining)
        {
            if(!_resolvedTextures.TryGetValue(node.Value,out var entry)||
                entry.SpeculativeBytes<=0||!ReferenceEquals(entry.NormalSpeculationNode,node))return;
            reclaimable+=entry.SpeculativeBytes;count++;
            if(reclaimable>=need)break;
            node=node.Next??(node.List==_normalUploadedSpeculation?_ownBaseUploadedSpeculation.First:null);
        }
        if(reclaimable<need)return;
        for(int i=0;i<count;i++)
        {
            string path=(_normalUploadedSpeculation.First??_ownBaseUploadedSpeculation.First).Value;
            var entry=_resolvedTextures[path];
            bool ownBase=_ownDeckBasePaths.Contains(path);
            ProtectUploadedSpeculation(entry);
            _resolvedTextures.Remove(path);
            _prefetchReserved-=entry.SpeculativeBytes;
            _urgentReclaimedInFrame++;
            _urgentReclaimed++;
            if(ownBase)_urgentReclaimedOwnBase++;else _urgentReclaimedOther++;
            TracePrefetchLifecycleUnderGate("reclaimed",path);
            DropPreparedCircleBindingUnderGate(path,entry.Texture);
            DropPreparedBoardClipBindingUnderGate(path,entry.Texture);
            entry.Texture.Dispose();
            BattleFrameTrace.Mark("art.prefetchUrgentReclaimed");
        }
        // Caller promotes urgent FIFO first. No ReleaseReservation here:
        // that would implicitly admit a lower-priority request mid-reclaim.
    }

    // Main thread + gate only. Existing worker may have released capacity by
    // failing a decode; the next ordinary Pump also checks FIFO admission.
    // A blocked head stays queued as metadata, never occupying the worker.
    private static void PromoteDeferredUnderGate()
    {
        if(!_prefetchActive)return;
        while(_prefetchDeferred.First is { } first)
        {
            var request=first.Value;
            if(request.Generation!=_prefetchGeneration)
            {
                _prefetchDeferred.RemoveFirst();
                _prefetchScheduled.Remove(request.Path);
                _prefetchUrgent.Remove(request.Path);
                RecordDeferredCancellationUnderGate();
                continue;
            }
            if(_prefetchReserved+request.Bytes>SpeculationLimit)break;
            _prefetchDeferred.RemoveFirst();
            _prefetchReserved+=request.Bytes;
            InsertByUrgencyUnderGate(_prefetchQueue,request);
            _deferredAdmitted++;
            TracePrefetchLifecycleUnderGate("admitted",request.Path);
            BattleFrameTrace.Mark("art.prefetchDeferredAdmitted");
        }
        StartPrefetchWorkerUnderGate();
    }

    private static void StartPrefetchWorkerUnderGate()
    {
        if(_prefetchWorkerRunning||_prefetchQueue.Count==0)return;
        _prefetchWorkerRunning=true;
        _=Task.Run(PrefetchWorker);
    }

    private static void RecordDeferredCancellationUnderGate()
    {
        _deferredCancelled++;
        BattleFrameTrace.Mark("art.prefetchDeferredCancelled");
    }

    private static void CancelDeferredDemandUnderGate(string path)
    {
        for(var node=_prefetchDeferred.First;node!=null;node=node.Next)
        {
            if(!ArtPathComparer.Equals(node.Value.Path,path))continue;
            _prefetchDeferred.Remove(node);
            _prefetchScheduled.Remove(path);
            _prefetchUrgent.Remove(path);
            TracePrefetchLifecycleUnderGate("deferredDemandCancelled",path);
            RecordDeferredCancellationUnderGate();
            PromoteDeferredUnderGate();
            return;
        }
    }

    private static long EstimateImageBytes(string path)
    {
        try
        {
            using var f=File.OpenRead(path);
            Span<byte> h=stackalloc byte[29];
            f.ReadExactly(h);
            if(BinaryPrimitives.ReadUInt64BigEndian(h)!=0x89504e470d0a1a0aUL||
               BinaryPrimitives.ReadUInt32BigEndian(h[12..])!=0x49484452U)return 0;
            uint w=BinaryPrimitives.ReadUInt32BigEndian(h[16..]),z=BinaryPrimitives.ReadUInt32BigEndian(h[20..]);
            // 8-bit or less PNGs only. Unusual 16-bit files fall back to normal
            // synchronous loading rather than speculative oversized decode.
            if(w==0||z==0||w>2048||z>2048||h[24]>8)return 0;
            long bytes=0;
            while(true)
            {
                bytes+=4L*w*z;
                if(bytes>MaxImageBytes)return 0;
                if(w==1&&z==1)break;
                w=Math.Max(1U,w/2);z=Math.Max(1U,z/2);
            }
            return bytes;
        }
        catch{return 0;}
    }

    private static void PrefetchWorker()
    {
        while(true)
        {
            PrefetchWork job;
            lock(_prefetchGate)
            {
                if(_prefetchQueue.Count==0){_prefetchWorkerRunning=false;return;}
                job=_prefetchQueue.First.Value;
                _prefetchQueue.RemoveFirst();
                if(job.Generation!=_prefetchGeneration)continue;
            }
            Image img=null,circle=null,boardClip=null;
            try
            {
                // Recheck header to reject a replaced or unexpectedly large
                // file before decode. Image instance is exclusively worker-owned
                // until completed; no texture, scene or render calls here.
                if(EstimateImageBytes(job.Path)==job.Bytes)
                {
                    img=Image.LoadFromFile(job.Path);
                    if(img==null||img.IsEmpty())throw new InvalidDataException("Empty art");
                    if(img.IsCompressed())img.Decompress();
                    img.Convert(Image.Format.Rgba8);
                    img.GenerateMipmaps();
                    if(img.GetDataSize()>job.Bytes)throw new InvalidDataException("Art exceeded reservation");
                    circle=BuildPreparedCircleOnWorker(img);
                    boardClip=BuildPreparedBoardClipOnWorker(job.Path,job.Generation,img);
                }
            }
            catch { img?.Dispose();img=null; }
            lock(_prefetchGate)
            {
                if(job.Generation==_prefetchGeneration&&_prefetchActive)
                {
                    if(img!=null)
                    {
                        PublishPreparedCircleUnderGate(job.Path,job.Generation,circle);circle=null;
                        PublishPreparedBoardClipUnderGate(job.Path,job.Generation,boardClip);boardClip=null;
                        _prefetchReady.Add(new PrefetchReady(job.Path,job.Bytes,job.Generation,img));
                        TracePrefetchLifecycleUnderGate("decoded",job.Path);
                        img=null; // ownership transferred under lock
                    }
                    else
                    {
                        _prefetchScheduled.Remove(job.Path);
                        _prefetchUrgent.Remove(job.Path);
                        _prefetchReserved=Math.Max(0,_prefetchReserved-job.Bytes);
                        TracePrefetchLifecycleUnderGate("decodeFailed",job.Path);
                    }
                }
            }
            // Cancellation never waits for a decoder and never touches Godot
            // rendering. Stale generation pixels cannot reach the GPU.
            img?.Dispose();circle?.Dispose();boardClip?.Dispose();
        }
    }

    private static PrefetchReady TakePrepared(string path=null)
    {
        lock(_prefetchGate)
        {
            if(!_prefetchActive)return null;
            // Cancel a metadata-only demand BEFORE promoting remaining requests
            // or doing a synchronous decode. It can never enter the worker as
            // a consequence of this demand's subsequent reservation release.
            if(path!=null)CancelDeferredDemandUnderGate(path);
            else if(_prefetchDeferred.Count!=0)
            {
                // A previous urgent request may have exhausted the frame's
                // reclaim quota. Retry here next process frame, still before
                // normal FIFO promotion; demand never waits on this retry.
                TryReclaimForUrgentHeadUnderGate();
                PromoteDeferredUnderGate();
            }
            if(_prefetchReady.Count==0)return null;
            int i=0;
            if(path!=null)
            {
                i=_prefetchReady.FindIndex(x=>ArtPathComparer.Equals(x.Path,path));
                if(i<0)return null;
            }
            else
            {
                int firstUrgent=_prefetchReady.FindIndex(x=>_prefetchUrgent.Contains(x.Path));
                if(firstUrgent>=0)i=firstUrgent;
            }
            var item=_prefetchReady[i];
            _prefetchReady.RemoveAt(i);
            _prefetchScheduled.Remove(item.Path);
            bool urgent=_prefetchUrgent.Remove(item.Path);
            return urgent?item with {Urgent=true}:item;
        }
    }

    // Called once per root frame on main. At most one speculative texture
    // allocation/upload; actual demand is never held behind speculation.
    internal static void PumpPrefetch()
    {
        var item=TakePrepared();
        if(item==null)return;
        bool retain=false;
        try
        {
            if(_resolvedTextures.ContainsKey(item.Path))return; // demand warmed it
            using var timed=BattleFrameTrace.Measure("art.prefetchUpload");
            ImageTexture texture;
            using(BattleFrameTrace.MeasureManaged(item.Urgent?"art.prefetchUploadUrgent":"art.prefetchUploadNormal"))
                texture=ImageTexture.CreateFromImage(item.Image);
            if(texture==null)return;
            var entry=new ResolvedTexture{Texture=texture,SpeculativeBytes=item.Bytes};
            if(!item.Urgent)entry.NormalSpeculationNode=(_ownDeckBasePaths.Contains(item.Path)
                ?_ownBaseUploadedSpeculation:_normalUploadedSpeculation).AddLast(item.Path);
            _resolvedTextures[item.Path]=entry;
            BindPreparedCircleToTexture(item.Path,item.Generation,texture);
            BindPreparedBoardClipToTexture(item.Path,item.Generation,texture);
            TracePrefetchLifecycle("uploaded",item.Path);
            retain=true;
        }
        catch { /* no gameplay dependency */ }
        finally
        {
            item.Image.Dispose();
            if(!retain)
            {
                DiscardUnboundPreparedBoardClip(item.Path,item.Generation);
                ReleaseReservation(item.Bytes,item.Generation);
            }
        }
    }

    private static void ReleaseReservation(long bytes,int generation=-1)
    {
        lock(_prefetchGate)
        {
            if(generation>=0&&generation!=_prefetchGeneration)return;
            _prefetchReserved=Math.Max(0,_prefetchReserved-bytes);
            if(_prefetchDeferred.Count!=0)PromoteDeferredUnderGate();
        }
    }

    private static void ResetBattleArtSpeculation(bool keepActive)
    {
        lock(_prefetchGate)
        {
            _prefetchGeneration++;
            _prefetchActive=keepActive&&_prefetchActive;
            _prefetchQueue.Clear();ResetPreparedCirclesUnderGate();ResetPreparedBoardClipsUnderGate();
            for(int i=0;i<_prefetchDeferred.Count;i++)RecordDeferredCancellationUnderGate();
            _prefetchDeferred.Clear();
            foreach(var item in _prefetchReady)item.Image.Dispose();
            _prefetchReady.Clear();
            _prefetchScheduled.Clear();
            _prefetchUrgent.Clear();
            _ownDeckBasePaths.Clear();
            _prefetchReserved=0;
            TracePrefetchLifecycleUnderGate("reset",null);
            _prefetchLifecycleAllowed.Clear();
        }
        _normalUploadedSpeculation.Clear();
        _ownBaseUploadedSpeculation.Clear();
        // Only speculative GPU entries have never escaped into widgets or
        // actual alias caches. Actual-warm references must survive End().
        foreach(var key in new List<string>(_resolvedTextures.Keys))
        {
            var entry=_resolvedTextures[key];
            if(entry.SpeculativeBytes==0)continue;
            _resolvedTextures.Remove(key);
            entry.Texture.Dispose();
        }
    }
}
