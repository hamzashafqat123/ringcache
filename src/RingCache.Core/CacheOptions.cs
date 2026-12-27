namespace RingCache.Core;

public sealed record CacheOptions
{
    /// <summary>No node returns a value more than this long after the load that read it began.</summary>
    public TimeSpan Ttl { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Each entry's life is shortened by a random part, up to this fraction, so entries loaded together do not expire together.</summary>
    public double TtlJitter { get; init; } = 0.1;

    /// <summary>Longest life of a copy of a popular key that belongs to another node.</summary>
    public TimeSpan HotTtl { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Longest life of a value this node loaded although it does not own the key.</summary>
    public TimeSpan FallbackTtl { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Time limit for one load, including any wait for a free fallback slot.</summary>
    public TimeSpan LoadTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Time limit for asking the owner. Longer than a load, so a slow load is not mistaken for a dead owner.</summary>
    public TimeSpan PeerTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>After an owner did not answer, how long this node loads that owner's keys itself without asking.</summary>
    public TimeSpan PeerCooldown { get; init; } = TimeSpan.FromSeconds(2);

    public long MainBytes { get; init; } = 64 * 1024 * 1024;

    public long HotBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>Requests for another node's key, within about one window, before this node keeps a copy.</summary>
    public int HotThreshold { get; init; } = 3;

    public TimeSpan PopularityWindow { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How many keys this node may load at once on behalf of other owners.</summary>
    public int MaxFallbackLoads { get; init; } = 8;

    public CacheOptions Validated()
    {
        Require(TtlJitter is >= 0 and < 1, "TtlJitter must be at least 0 and below 1.");
        Require(LoadTimeout > TimeSpan.Zero, "LoadTimeout must be positive.");
        Require(Ttl * (1 - TtlJitter) > LoadTimeout, "Ttl, after jitter, must be longer than LoadTimeout. Otherwise a slow load has expired when it arrives.");
        Require(PeerTimeout > LoadTimeout, "PeerTimeout must be longer than LoadTimeout. Otherwise a slow load looks like a dead owner.");
        Require(HotTtl > TimeSpan.Zero && FallbackTtl > TimeSpan.Zero, "HotTtl and FallbackTtl must be positive.");
        Require(PeerCooldown >= TimeSpan.Zero, "PeerCooldown must not be negative.");
        Require(PopularityWindow > TimeSpan.Zero, "PopularityWindow must be positive.");
        Require(MainBytes >= 0 && HotBytes >= 0, "Cache sizes must not be negative.");
        Require(HotThreshold >= 1 && MaxFallbackLoads >= 1, "HotThreshold and MaxFallbackLoads must be at least 1.");
        return this;
    }

    private static void Require(bool holds, string message)
    {
        if (!holds)
        {
            throw new ArgumentException(message);
        }
    }
}
