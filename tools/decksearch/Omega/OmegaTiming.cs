using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

namespace ShadowverseFan.DeckSearch.Omega;

internal sealed class OmegaTiming : IDisposable
{
    private static readonly AsyncLocal<OmegaTiming> Current = new();
    private readonly OmegaTiming _previous;
    private readonly ConcurrentDictionary<string, Counter> _counters = new();
    private readonly ConcurrentDictionary<int, long> _batches = new();

    public OmegaTiming()
    {
        _previous = Current.Value;
        Current.Value = this;
    }

    public void Dispose() => Current.Value = _previous;

    public static Span Begin(string phase, int items = 1)
        => Current.Value is OmegaTiming active ? new Span(active, phase, items, Stopwatch.GetTimestamp()) : default;

    public static void Batch(int items)
        => Current.Value?._batches.AddOrUpdate(items, 1, (_, n) => n + 1);

    public static void Count(string name, int items)
    {
        var timing = Current.Value;
        if (timing != null) timing.Add(name, items, 0);
    }

    public object Snapshot() => new
    {
        stages = _counters.OrderBy(pair => pair.Key).ToDictionary(pair => pair.Key, pair => new
        {
            calls = pair.Value.Calls, items = pair.Value.Items,
            cumulativeSeconds = pair.Value.Ticks / (double)Stopwatch.Frequency,
            approximateP50Us = Percentile(pair.Value, 0.5),
            approximateP95Us = Percentile(pair.Value, 0.95)
        }),
        cudaBatchSizes = _batches.OrderBy(pair => pair.Key).ToDictionary()
    };

    private void Add(string name, int items, long ticks)
    {
        var c = _counters.GetOrAdd(name, static _ => new Counter());
        Interlocked.Increment(ref c.Calls);
        Interlocked.Add(ref c.Items, items);
        Interlocked.Add(ref c.Ticks, ticks);
        if (ticks > 0)
            Interlocked.Increment(ref c.LatencyBuckets[BitOperations.Log2((ulong)ticks)]);
    }

    private static double? Percentile(Counter counter, double percentile)
    {
        long wanted = (long)Math.Ceiling(counter.LatencyBuckets.Sum() * percentile);
        if (wanted == 0) return null;
        for (int i = 0; i < counter.LatencyBuckets.Length; i++)
        {
            wanted -= counter.LatencyBuckets[i];
            if (wanted <= 0) return Math.ScaleB(1_000_000d / Stopwatch.Frequency, i + 1);
        }
        return null;
    }

    private sealed class Counter
    {
        public long Calls, Items, Ticks;
        public readonly long[] LatencyBuckets = new long[64];
    }

    public readonly struct Span(OmegaTiming timing, string name, int items, long start) : IDisposable
    {
        public void Dispose() => timing?.Add(name, items, Stopwatch.GetTimestamp() - start);
    }
}
