namespace HaloPsaMcp.Modules.HaloPsa.Caching;

internal enum HaloPsaEvictionScope {
    Resource,
    Global,
    Session
}

internal sealed class HaloPsaCacheMetrics {
    private readonly long[] _hits = new long[Enum.GetValues<HaloPsaCacheTier>().Length];
    private readonly long[] _misses = new long[Enum.GetValues<HaloPsaCacheTier>().Length];
    private readonly long[] _invalidations = new long[Enum.GetValues<HaloPsaEvictionScope>().Length];
    private long _evictions;
    private long _oversize;
    private long _bypassed;

    public long Hits(HaloPsaCacheTier tier) => Interlocked.Read(ref _hits[(int)tier]);
    public long Misses(HaloPsaCacheTier tier) => Interlocked.Read(ref _misses[(int)tier]);
    public long Evictions => Interlocked.Read(ref _evictions);
    public long Invalidations(HaloPsaEvictionScope scope) => Interlocked.Read(ref _invalidations[(int)scope]);
    public long Oversize => Interlocked.Read(ref _oversize);
    public long Bypassed => Interlocked.Read(ref _bypassed);

    internal void Hit(HaloPsaCacheTier tier) => Interlocked.Increment(ref _hits[(int)tier]);
    internal void Miss(HaloPsaCacheTier tier) => Interlocked.Increment(ref _misses[(int)tier]);
    internal void Evicted(int tags, HaloPsaEvictionScope scope) {
        Interlocked.Add(ref _evictions, tags);
        Interlocked.Increment(ref _invalidations[(int)scope]);
    }
    internal void TooLarge() => Interlocked.Increment(ref _oversize);
    internal void Bypass() => Interlocked.Increment(ref _bypassed);
}
