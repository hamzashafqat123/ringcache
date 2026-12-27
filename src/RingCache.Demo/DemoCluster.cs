using RingCache.Core;
using RingCache.Source;

namespace RingCache.Demo;

public sealed record NodeView(string Id, bool Alive, double Share, NodeStats? Stats);

public sealed record ArcView(double From, double To, string Node, bool Moved);

public sealed record KeyView(string Key, double At, string Node, bool Moved);

public sealed record ChangeView(string Text, int Before, int After, int SampleKeys, Moved Ring, Moved Modulo);

public sealed record StampedeView(string Key, string Owner, bool OwnerAlive, int LiveNodes, int Loads, StampedeResult Result);

public sealed record StateView(
    long Version,
    IReadOnlyList<NodeView> Nodes,
    IReadOnlyList<ArcView> Arcs,
    IReadOnlyList<KeyView> Keys,
    ChangeView? LastChange,
    StampedeView? LastStampede,
    long SourceLoads,
    int MaxNodes);

/// <summary>The cluster behind the demo page. One change at a time.</summary>
public sealed class DemoCluster : IAsyncDisposable
{
    public static readonly int[] Ports = [8218, 8228, 8238, 8248, 8258];

    private const int StampedeRequests = 1000;
    private static readonly string[] SampleKeys = [.. Enumerable.Range(0, 10_000).Select(i => $"product:{i}")];
    private static readonly string[] ShownKeys = SampleKeys[..60];

    private readonly SemaphoreSlim _oneAtATime = new(1);
    private readonly SlowSource _source;
    private readonly LocalCluster _cluster;
    private readonly Stampede _stampede = new();

    // What the page shows about the last change. Replaced as a whole, so a reader never sees half of a change.
    private volatile Shown _shown = new([], [], null, null);
    private int _stampedes;

    public DemoCluster(Uri sourceUrl, SlowSource source)
    {
        _source = source;

        // Longer time limits than usual: everything shares one machine, and a busy moment can hold up any process.
        _cluster = new LocalCluster(
            sourceUrl,
            "--Cache:MainBytes=16777216",
            "--Cache:HotBytes=2097152",
            "--Node:ConnectTimeout=00:00:02",
            "--Cache:LoadTimeout=00:00:10",
            "--Cache:PeerTimeout=00:00:12",
            "--Logging:LogLevel:Default=Warning");
    }

    public async Task StartAsync()
    {
        foreach (var number in new[] { 1, 2, 3 })
        {
            await _cluster.StartAsync(IdOf(number), Ports[number - 1]);
        }

        await ChangeAsync([IdOf(1), IdOf(2), IdOf(3)], change: null);
    }

    public async Task<StateView> StateAsync()
    {
        var shown = _shown;
        var ring = new HashRing(shown.Nodes);
        var old = new HashRing(shown.Previous);
        var statuses = await Task.WhenAll(ring.Nodes.Select(_cluster.StatusAsync));
        var nodes = ring.Nodes.Zip(statuses, (id, status) => new NodeView(id, _cluster.IsAlive(id), ring.ShareOf(id), status?.Stats)).ToList();
        bool HasMoved(ulong position) => !old.IsEmpty && old.OwnerAt(position) != ring.OwnerAt(position);
        return new StateView(
            _cluster.Current.Version,
            nodes,
            [.. ArcsOf(ring, old)],
            [.. ShownKeys.Select(key => new KeyView(key, Fraction(StableHash.Of(key)), ring.OwnerOf(key), HasMoved(StableHash.Of(key))))],
            shown.Change,
            shown.Stampede,
            _source.Stats.TotalLoads,
            Ports.Length);
    }

    public Task AddAsync() => AloneAsync(async () =>
    {
        var number = Enumerable.Range(1, Ports.Length).FirstOrDefault(n => !_shown.Nodes.Contains(IdOf(n)));
        if (number == 0)
        {
            throw new DemoException($"The demo stops at {Ports.Length} nodes to spare your memory.");
        }

        await _cluster.StartAsync(IdOf(number), Ports[number - 1]);
        await ChangeAsync([.. _shown.Nodes, IdOf(number)], $"{IdOf(number)} joined");
    });

    public Task RemoveAsync(string id) => AloneAsync(async () =>
    {
        RequireMember(id);
        if (Alive().Count(other => other != id) == 0)
        {
            throw new DemoException("At least one running node must stay.");
        }

        await ChangeAsync([.. _shown.Nodes.Where(other => other != id)], $"{id} left");
        await _cluster.KillAsync(id);
    });

    public Task CrashAsync(string id) => AloneAsync(async () =>
    {
        RequireMember(id);
        if (Alive().All(other => other == id))
        {
            throw new DemoException("At least one running node must stay.");
        }

        await _cluster.KillAsync(id);
    });

    public Task StampedeAsync() => AloneAsync(async () =>
    {
        // If a node has crashed, use a key it owns: that is the interesting case.
        var ring = new HashRing(_shown.Nodes);
        var down = ring.Nodes.FirstOrDefault(id => !_cluster.IsAlive(id));
        string key;
        do
        {
            key = $"stampede:{++_stampedes}";
        }
        while (down is not null && ring.OwnerOf(key) != down);

        var urls = Alive().Select(_cluster.UrlOf).ToList();
        var result = await _stampede.RunAsync(urls, StampedeRequests, _ => key);
        _shown = _shown with
        {
            Stampede = new StampedeView(key, ring.OwnerOf(key), down is null, urls.Count, _source.LoadsOf(key), result),
        };
    });

    public async ValueTask DisposeAsync()
    {
        _stampede.Dispose();
        await _cluster.DisposeAsync();
        _oneAtATime.Dispose();
    }

    private static string IdOf(int number) => $"node-{number}";

    private static double Fraction(ulong position) => position / Math.Pow(2, 64);

    /// <summary>Neighbouring arcs with the same owner and the same history are drawn as one.</summary>
    private static IEnumerable<ArcView> ArcsOf(HashRing ring, HashRing old)
    {
        // Cutting at the points of both rings makes "has it moved" the same for the whole of each piece.
        ulong[] cuts = [.. ring.Arcs().Concat(old.Arcs()).Select(arc => arc.To).Append(ulong.MaxValue).Distinct().Order()];
        double from = 0;
        for (var i = 0; i < cuts.Length; i++)
        {
            var (node, moved) = Describe(cuts[i]);
            if (i + 1 < cuts.Length && Describe(cuts[i + 1]) == (node, moved))
            {
                continue;
            }

            yield return new ArcView(from, Fraction(cuts[i]), node, moved);
            from = Fraction(cuts[i]);
        }

        (string Node, bool Moved) Describe(ulong position)
        {
            var node = ring.OwnerAt(position);
            return (node, !old.IsEmpty && old.OwnerAt(position) != node);
        }
    }

    private List<string> Alive() => [.. _shown.Nodes.Where(_cluster.IsAlive)];

    private void RequireMember(string id)
    {
        if (!_shown.Nodes.Contains(id))
        {
            throw new DemoException($"There is no node called {id}.");
        }
    }

    private async Task ChangeAsync(string[] nodes, string? change)
    {
        var before = _shown.Nodes;
        await _cluster.SetMembersAsync(nodes);
        _shown = _shown with
        {
            Nodes = nodes,
            Previous = before,
            Change = change is null ? null : new ChangeView(
                change,
                before.Length,
                nodes.Length,
                SampleKeys.Length,
                Movement.WithRing(SampleKeys, before, nodes),
                Movement.WithModulo(SampleKeys, before, nodes)),
        };

        // Read the keys on the page, so that a new node shows what it took over.
        var urls = Alive().Select(_cluster.UrlOf).ToList();
        await _stampede.RunAsync(urls, ShownKeys.Length, i => ShownKeys[i]);
    }

    private async Task AloneAsync(Func<Task> action)
    {
        await _oneAtATime.WaitAsync();
        try
        {
            await action();
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private sealed record Shown(string[] Nodes, string[] Previous, ChangeView? Change, StampedeView? Stampede);
}
