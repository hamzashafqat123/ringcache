using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using RingCache.Core;

namespace RingCache.Tests;

internal static class Wait
{
    /// <summary>The deadline only ends a run that is stuck. No test depends on how long something takes.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    public static async Task UntilAsync(string condition, Func<bool> holds)
    {
        var watch = Stopwatch.StartNew();
        while (!holds())
        {
            Assert.True(watch.Elapsed < Patience, $"Gave up waiting: {condition}.");
            await Task.Delay(5);
        }
    }
}

/// <summary>A clock that moves only when told to. Timers still use real time.</summary>
internal sealed class ManualTime : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>A source in memory. It counts loads and can be held open or made to fail.</summary>
internal sealed class FakeSource : ISource
{
    private readonly ConcurrentDictionary<string, int> _loads = new();
    private int _active;
    private int _mostAtOnce;

    public ConcurrentDictionary<string, string> Values { get; } = new();

    public Func<string, CancellationToken, Task> BeforeAnswer { get; set; } = (_, _) => Task.CompletedTask;

    public int MostAtOnce => _mostAtOnce;

    public int TotalLoads => _loads.Values.Sum();

    public int LoadsOf(string key) => _loads.GetValueOrDefault(key);

    public async Task<SourceReply> LoadAsync(string key, CancellationToken cancellation)
    {
        // The value is read first, so a load that is held open brings back an old one.
        var value = Values.GetValueOrDefault(key, $"value of {key}");
        _loads.AddOrUpdate(key, 1, (_, n) => n + 1);
        var active = Interlocked.Increment(ref _active);
        for (var seen = _mostAtOnce; active > seen; seen = _mostAtOnce)
        {
            Interlocked.CompareExchange(ref _mostAtOnce, active, seen);
        }

        try
        {
            await BeforeAnswer(key, cancellation);
            return value == "missing" ? new SourceReply(null) : new SourceReply(Encoding.UTF8.GetBytes(value));
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}

/// <summary>Several real <see cref="CacheNode"/>s in one process. Only the network between them is replaced.</summary>
internal sealed class TestCluster : IPeerClient
{
    private readonly ConcurrentDictionary<string, bool> _down = new();

    public TestCluster(int nodes, CacheOptions? options = null)
    {
        options ??= Patient;
        Nodes = [.. Enumerable.Range(1, nodes).Select(i => new CacheNode($"n{i}", options, Source, this, Time))];
        SetMembers(1, [.. Nodes.Select(n => n.Id)]);
    }

    /// <summary>Time limits that a stalled test machine will not reach.</summary>
    public static CacheOptions Patient { get; } = new()
    {
        Ttl = TimeSpan.FromHours(1),
        TtlJitter = 0,
        LoadTimeout = TimeSpan.FromMinutes(2),
        PeerTimeout = TimeSpan.FromMinutes(4),
        PeerCooldown = TimeSpan.FromMinutes(10),
    };

    public FakeSource Source { get; } = new();

    public ManualTime Time { get; } = new();

    public IReadOnlyList<CacheNode> Nodes { get; }

    /// <summary>Runs before a peer request is delivered.</summary>
    public Func<Task> OnTheWire { get; set; } = () => Task.CompletedTask;

    public CacheNode this[string id] => Nodes.Single(n => n.Id == id);

    public static Membership Members(long version, params string[] ids) =>
        new(version, ids.Select(id => new Peer(id, new Uri($"http://{id}/"))));

    public void SetMembers(long version, params string[] ids)
    {
        foreach (var node in Nodes)
        {
            Assert.True(node.Apply(Members(version, ids)));
        }
    }

    public void SetDown(string id, bool down) => _down[id] = down;

    public string KeyOwnedBy(string id, int skip = 0) =>
        Enumerable.Range(0, int.MaxValue).Select(i => $"key-{i}").Where(k => Nodes[0].Members.Ring.OwnerOf(k) == id).Skip(skip).First();

    public async Task<string?> ReadAsync(string node, string key) => Text(await this[node].GetAsync(key));

    public static string? Text(CacheReply reply) => reply.Value is { } value ? Encoding.UTF8.GetString(value.Span) : null;

    public async Task<PeerReply> GetAsync(Peer peer, string key, CancellationToken cancellation)
    {
        await OnTheWire();
        ThrowIfDown(peer);
        var node = this[peer.Id];
        var reply = await node.GetForPeerAsync(key, cancellation);
        return new PeerReply(reply.Value, reply.ExpiresAt - node.Now);
    }

    public async Task InvalidateAsync(Peer peer, string key, CancellationToken cancellation)
    {
        await OnTheWire();
        ThrowIfDown(peer);
        this[peer.Id].InvalidateHere(key);
    }

    private void ThrowIfDown(Peer peer)
    {
        if (_down.GetValueOrDefault(peer.Id))
        {
            throw new PeerUnavailableException($"{peer.Id} is down.");
        }
    }
}
