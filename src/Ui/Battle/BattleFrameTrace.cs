using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// Opt-in bounded diagnostic only. Frame wall times are measured between
/// consecutive BattleScreenRoot._Process entries; subspans are inclusive
/// and may overlap. Godot draw/render/video work can occur outside the
/// root callback: the interval includes it, but spans do not claim GPU time.
/// Never print or write while recording. Single main-thread owner.
/// </summary>
internal static class BattleFrameTrace
{
    private const int Capacity = 8192, ScopeLimit = 96, TopLimit = 12;
    private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
    private static TraceState _state;
    private sealed class TraceState
    {
        internal readonly int Thread = Environment.CurrentManagedThreadId;
        internal readonly string[] Names = new string[ScopeLimit];
        internal readonly long[] PendingTicks = new long[ScopeLimit];
        internal readonly int[] PendingCalls = new int[ScopeLimit];
        // Managed allocations are inclusive of nested managed scopes; they are
        // current-thread bytes, not native/GPU allocations or retained memory.
        internal readonly long[] PendingManagedBytes = new long[ScopeLimit];
        internal readonly int[] PendingManagedCalls = new int[ScopeLimit];
        internal readonly long[,] ManagedBytes = new long[Capacity, ScopeLimit];
        internal readonly int[,] ManagedCalls = new int[Capacity, ScopeLimit];
        internal readonly long[,] Ticks = new long[Capacity, ScopeLimit];
        internal readonly int[,] Calls = new int[Capacity, ScopeLimit];
        internal readonly Frame[] Frames = new Frame[Capacity];
        internal int NameCount, Count, Cursor, Overflow;
        internal long Total, CurrentFrame, Start, Body, AllocationStart;
        internal int GC0, GC1, GC2;
        internal int BaseArtId,BaseArtCount,CircleArtId,CircleArtCount;
        internal bool CirclePrepared;
        internal int VideoProfile = -1;
        internal double VideoPosition;
        internal bool VideoMotion, VideoReady, VideoWrapped;
    }
    private struct Frame
    {
        internal long Number, Wall, Body, Allocation;
        internal int GC0, GC1, GC2, VideoProfile;
        internal int BaseArtId,BaseArtCount,CircleArtId,CircleArtCount;
        internal bool CirclePrepared;
        internal double VideoPosition;
        internal bool VideoMotion, VideoReady, VideoWrapped;
    }
    internal static bool IsEnabled => _state != null && _state.Thread == Environment.CurrentManagedThreadId;

    internal static void Start() => _state = new TraceState();

    // The timing interval belongs to the preceding root frame, including
    // work scheduled after EndFrame() (child callbacks, draw, vsync).
    internal static void BeginFrame(long frameNumber = -1)
    {
        var s = _state;
        if (s == null || s.Thread != Environment.CurrentManagedThreadId) return;
        long now = Stopwatch.GetTimestamp();
        if (s.Start != 0)
        {
            int slot = s.Cursor;
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            s.Frames[slot] = new Frame {
                Number = s.CurrentFrame, Wall = now - s.Start, Body = s.Body,
                Allocation = allocated - s.AllocationStart,
                GC0 = gc0 - s.GC0, GC1 = gc1 - s.GC1, GC2 = gc2 - s.GC2,
                BaseArtId=s.BaseArtId,BaseArtCount=s.BaseArtCount,CircleArtId=s.CircleArtId,CircleArtCount=s.CircleArtCount,CirclePrepared=s.CirclePrepared,
                VideoProfile = s.VideoProfile, VideoPosition = s.VideoPosition,
                VideoMotion = s.VideoMotion, VideoReady = s.VideoReady, VideoWrapped = s.VideoWrapped,
            };
            for (int i = 0; i < s.NameCount; i++)
            {
                s.Ticks[slot,i] = s.PendingTicks[i];
                s.Calls[slot,i] = s.PendingCalls[i];
                s.ManagedBytes[slot,i] = s.PendingManagedBytes[i];
                s.ManagedCalls[slot,i] = s.PendingManagedCalls[i];
                s.PendingTicks[i] = 0;
                s.PendingCalls[i] = 0;
                s.PendingManagedBytes[i] = 0;
                s.PendingManagedCalls[i] = 0;
            }
            s.Cursor = (slot + 1) % Capacity;
            s.Count = Math.Min(s.Count + 1, Capacity);
            s.Total++;
        }
        else
        {
            // Cold work before first measured frame is deliberately excluded.
            Array.Clear(s.PendingTicks);
            Array.Clear(s.PendingCalls);
            Array.Clear(s.PendingManagedBytes);
            Array.Clear(s.PendingManagedCalls);
        }
        s.CurrentFrame = frameNumber < 0 ? s.Total : frameNumber;
        s.Start = now;
        s.Body = 0;
        s.AllocationStart = GC.GetAllocatedBytesForCurrentThread();
        s.GC0 = GC.CollectionCount(0);
        s.GC1 = GC.CollectionCount(1);
        s.GC2 = GC.CollectionCount(2);
        s.VideoWrapped = false;
        s.BaseArtId=s.BaseArtCount=s.CircleArtId=s.CircleArtCount=0;s.CirclePrepared=false;
    }

    // Opt-in already-demanded art IDs only; no hidden hand, deck sequence,
    // private path, or logging during frames. Last ID + count if multiple.
    internal static void ObserveColdArt(int id,bool circle,bool prepared=false)
    {
        var s=_state;
        if(s==null||s.Thread!=Environment.CurrentManagedThreadId||s.Start==0||id<=0)return;
        if(circle){s.CircleArtId=id;s.CircleArtCount++;s.CirclePrepared=prepared;}
        else{s.BaseArtId=id;s.BaseArtCount++;}
    }

    internal static void EndFrame()
    {
        var s = _state;
        if (s != null && s.Thread == Environment.CurrentManagedThreadId && s.Start != 0)
            s.Body = Stopwatch.GetTimestamp() - s.Start;
    }

    // One fixed registry of static call-site names. No dictionary, boxing,
    // closure, per-scope allocation or Stopwatch allocation in hot paths.
    private static int Slot(TraceState s, string name)
    {
        for (int i = 0; i < s.NameCount; i++)
            if (ReferenceEquals(s.Names[i], name) || s.Names[i] == name) return i;
        if (s.NameCount == ScopeLimit) { s.Overflow++; return -1; }
        int slot = s.NameCount++;
        s.Names[slot] = name;
        return slot;
    }

    internal readonly struct TimingScope : IDisposable
    {
        private readonly object _owner;
        private readonly int _slot;
        private readonly long _start;
        private readonly long _allocationStart;
        internal TimingScope(object owner, int slot, long start, long allocationStart = -1)
        { _owner = owner; _slot = slot; _start = start; _allocationStart = allocationStart; }
        public void Dispose()
        {
            if (_owner is not TraceState s || s != _state || s.Thread != Environment.CurrentManagedThreadId) return;
            s.PendingTicks[_slot] += Stopwatch.GetTimestamp() - _start;
            s.PendingCalls[_slot]++;
            if (_allocationStart >= 0)
            {
                s.PendingManagedBytes[_slot] += GC.GetAllocatedBytesForCurrentThread() - _allocationStart;
                s.PendingManagedCalls[_slot]++;
            }
        }
    }

    internal static TimingScope Measure(string name)
    {
        var s = _state;
        if (s == null || s.Thread != Environment.CurrentManagedThreadId || s.Start == 0) return default;
        int slot = Slot(s,name);
        return slot < 0 ? default : new TimingScope(s, slot, Stopwatch.GetTimestamp());
    }

    // Synchronous main-thread call sites only. The disabled path does not
    // allocate or query the allocation counter. Never sum parent/child scopes.
    internal static TimingScope MeasureManaged(string name)
    {
        var s = _state;
        if (s == null || s.Thread != Environment.CurrentManagedThreadId || s.Start == 0) return default;
        int slot = Slot(s,name);
        return slot < 0 ? default : new TimingScope(s, slot, Stopwatch.GetTimestamp(),
            GC.GetAllocatedBytesForCurrentThread());
    }

    internal static void Mark(string name)
    {
        var s = _state;
        if (s == null || s.Thread != Environment.CurrentManagedThreadId || s.Start == 0) return;
        int slot = Slot(s,name);
        if (slot >= 0) s.PendingCalls[slot]++;
    }

    internal static void VideoSample(int profile, bool moving, bool ready, double position)
    {
        var s = _state;
        if (s == null || s.Thread != Environment.CurrentManagedThreadId || s.Start == 0) return;
        if (moving && ready && s.VideoMotion && s.VideoReady && s.VideoProfile == profile &&
            s.VideoPosition > 14.0 && position < 1.0) s.VideoWrapped = true;
        s.VideoProfile=profile;
        s.VideoMotion=moving;
        s.VideoReady=ready;
        s.VideoPosition=position;
    }

    // Stops first so formatting and log I/O never count towards measured frames.
    // The partially observed last interval is not included.
    internal static string StopAndReport(string label)
    {
        var s = _state;
        if (s == null || s.Thread != Environment.CurrentManagedThreadId) return "[frame-trace] inactive";
        _state = null;
        var b = new StringBuilder(4096);
        void Append(FormattableString f) => b.AppendLine(f.ToString(CultureInfo.InvariantCulture));
        if (s.Count == 0)
        {
            Append($"[frame-trace] label={label} no-complete-intervals");
            return b.ToString();
        }
        var indices = new int[s.Count];
        int begin = (s.Cursor - s.Count + Capacity) % Capacity;
        double sum=0, body=0; int over25=0, over33=0, over50=0, over100=0, gcFrames=0, wraps=0;
        long allocated=0;
        for (int i=0; i<s.Count; i++)
        {
            int index=(begin+i)%Capacity;
            indices[i]=index;
            Frame f=s.Frames[index];
            double wall=f.Wall*TickMs;
            sum+=wall;body+=f.Body*TickMs;allocated+=f.Allocation;
            if(wall>25)over25++;if(wall>33.333)over33++;if(wall>50)over50++;if(wall>100)over100++;
            if(f.GC0+f.GC1+f.GC2>0)gcFrames++;
            if(f.VideoWrapped)wraps++;
        }
        Array.Sort(indices,(a,c)=>s.Frames[a].Wall.CompareTo(s.Frames[c].Wall));
        double Q(double quantile) => s.Frames[indices[Math.Clamp((int)Math.Ceiling(s.Count*quantile)-1,0,s.Count-1)]].Wall*TickMs;
        Append($"[frame-trace] label={label} count={s.Count} total={s.Total} truncated={s.Total-s.Count} elapsedMs={sum:F2} meanMs={sum/s.Count:F3} p50Ms={Q(.5):F3} p95Ms={Q(.95):F3} p99Ms={Q(.99):F3} maxMs={Q(1):F3} over25={over25} over33={over33} over50={over50} over100={over100} meanBodyMs={body/s.Count:F3} gcFrames={gcFrames} mainAllocatedBytes={allocated} videoWraps={wraps} scopeOverflow={s.Overflow}");
        for(int k=0;k<s.NameCount;k++)
        {
            long ticks=0,max=0,calls=0;int frames=0;
            foreach(int index in indices)
            {
                long t=s.Ticks[index,k];int c=s.Calls[index,k];
                if(c==0)continue;
                ticks+=t;max=Math.Max(max,t);calls+=c;frames++;
            }
            if(calls!=0)Append($"[frame-trace-span] label={label} name={s.Names[k]} calls={calls} frames={frames} totalMs={ticks*TickMs:F3} maxFrameMs={max*TickMs:F3}");
        }
        for(int k=0;k<s.NameCount;k++)
        {
            long bytes=0,max=0,calls=0;int frames=0;
            foreach(int index in indices)
            {
                int c=s.ManagedCalls[index,k];if(c==0)continue;
                long a=s.ManagedBytes[index,k];
                bytes+=a;max=Math.Max(max,a);calls+=c;frames++;
            }
            if(calls!=0)Append($"[frame-trace-managed-span] label={label} name={s.Names[k]} calls={calls} frames={frames} totalBytes={bytes} maxFrameBytes={max} inclusive=true");
        }
        // Only actually demanded cold images, no identity allocations during
        // rendering. Separate from top-wall list to capture ordinary cold hits.
        int artRows=0;
        foreach(int index in indices)
        {
            var f=s.Frames[index];
            if(f.BaseArtCount==0&&f.CircleArtCount==0)continue;
            if(artRows++>=64)break;
            Append($"[frame-trace-art] frame={f.Number} wallMs={f.Wall*TickMs:F3} baseId={f.BaseArtId} baseCount={f.BaseArtCount} circleId={f.CircleArtId} circleCount={f.CircleArtCount} circlePrepared={f.CirclePrepared}");
        }
        for(int j=s.Count-1;j>=Math.Max(0,s.Count-TopLimit);j--)
        {
            int index=indices[j];
            var f=s.Frames[index];
            Append($"[frame-trace-slow] label={label} frame={f.Number} wallMs={f.Wall*TickMs:F3} bodyMs={f.Body*TickMs:F3} gc={f.GC0}/{f.GC1}/{f.GC2} mainAlloc={f.Allocation} bg={f.VideoProfile} motion={f.VideoMotion} ready={f.VideoReady} pos={f.VideoPosition:F3} wrap={f.VideoWrapped}");
            for(int k=0;k<s.NameCount;k++)
            {
                if(s.Calls[index,k]!=0)
                    Append($"[frame-trace-slow-span] frame={f.Number} name={s.Names[k]} ms={s.Ticks[index,k]*TickMs:F3} calls={s.Calls[index,k]}");
                if(s.ManagedCalls[index,k]!=0)
                    Append($"[frame-trace-slow-managed-span] frame={f.Number} name={s.Names[k]} bytes={s.ManagedBytes[index,k]} calls={s.ManagedCalls[index,k]} inclusive=true");
            }
        }
        // Rank allocations independently of wall time; a large allocating
        // frame might be fast, and a stalling frame might allocate little.
        Array.Sort(indices,(a,c)=>s.Frames[a].Allocation.CompareTo(s.Frames[c].Allocation));
        for(int j=s.Count-1;j>=Math.Max(0,s.Count-TopLimit);j--)
        {
            int index=indices[j];
            var f=s.Frames[index];
            Append($"[frame-trace-high-alloc] label={label} frame={f.Number} mainAlloc={f.Allocation} wallMs={f.Wall*TickMs:F3} bodyMs={f.Body*TickMs:F3} gc={f.GC0}/{f.GC1}/{f.GC2} bg={f.VideoProfile} motion={f.VideoMotion} ready={f.VideoReady} pos={f.VideoPosition:F3} wrap={f.VideoWrapped}");
            for(int k=0;k<s.NameCount;k++)
                if(s.ManagedCalls[index,k]!=0)
                    Append($"[frame-trace-high-alloc-span] frame={f.Number} name={s.Names[k]} bytes={s.ManagedBytes[index,k]} calls={s.ManagedCalls[index,k]} ms={s.Ticks[index,k]*TickMs:F3} inclusive=true");
        }
        return b.ToString();
    }
}
