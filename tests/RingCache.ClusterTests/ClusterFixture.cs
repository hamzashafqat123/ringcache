using System.Diagnostics;
using RingCache.Core;
using RingCache.Demo;
using RingCache.Node;

namespace RingCache.ClusterTests;

/// <summary>
/// Real node processes and real sockets. The source runs in the test process, so a test can hold a load open for as long
/// as it needs. Time limits are long: a machine that stalls must not look like a node that failed.
/// </summary>
public abstract class ClusterFixture : IAsyncLifetime
{
    protected static readonly string[] Three = ["node-1", "node-2", "node-3"];
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(180);

    private static readonly string[] PatientNodes =
    [
        "--Node:ConnectTimeout=00:02:00", "--Cache:LoadTimeout=00:03:00", "--Cache:PeerTimeout=00:06:00",
        "--Cache:PeerCooldown=01:00:00", "--Cache:Ttl=10:00:00", "--Cache:FallbackTtl=10:00:00",
        "--Logging:LogLevel:Default=Warning",
    ];

    private readonly string[] _extraArguments;
    private SourceHost? _source;
    private LocalCluster? _cluster;

    protected ClusterFixture(params string[] extraArguments) => _extraArguments = extraArguments;

    protected Source.SlowSource Source => _source!.Source;

    protected LocalCluster Cluster => _cluster!;

    protected Stampede Clients { get; } = new();

    protected HttpClient Http { get; } = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(5) };

    public async Task InitializeAsync()
    {
        _source = await SourceHost.StartAsync();
        _cluster = new LocalCluster(_source.Url, [.. PatientNodes, .. _extraArguments]);
        foreach (var id in Three)
        {
            await _cluster.StartAsync(id);
        }

        await _cluster.SetMembersAsync(Three);
    }

    public async Task DisposeAsync()
    {
        Clients.Dispose();
        Http.Dispose();
        if (_cluster is not null)
        {
            await _cluster.DisposeAsync();
        }

        if (_source is not null)
        {
            await _source.DisposeAsync();
        }
    }

    protected Uri[] UrlsOf(params string[] ids) => [.. ids.Select(Cluster.UrlOf)];

    protected static IEnumerable<string> KeysOwnedBy(string node) =>
        Enumerable.Range(0, int.MaxValue).Select(i => $"key:{i}").Where(key => new HashRing(Three).OwnerOf(key) == node);

    protected Task<HttpResponseMessage> GetAsync(string node, string key) => Http.GetAsync(new Uri(Cluster.UrlOf(node), $"/cache/{key}"));

    /// <summary>Waits until the nodes report that many callers inside, counting requests from node to node.</summary>
    protected async Task UntilWaitingAsync(int callers)
    {
        var seen = 0;
        await UntilAsync(() => $"{callers} callers are waiting, last seen {seen}", async () =>
        {
            Assert.True(Clients.Errors.IsEmpty, $"{Clients.Errors.Count} requests failed, the first with: {Clients.Errors.FirstOrDefault()}");
            var statuses = await Task.WhenAll(Three.Select(Cluster.StatusAsync));
            seen = statuses.Sum(status => status?.Stats.Waiting ?? 0);
            return seen == callers;
        });
    }

    protected static Task UntilAsync(string condition, Func<Task<bool>> holds) => UntilAsync(() => condition, holds);

    private static async Task UntilAsync(Func<string> condition, Func<Task<bool>> holds)
    {
        var watch = Stopwatch.StartNew();
        while (!await holds())
        {
            Assert.True(watch.Elapsed < Patience, $"Gave up waiting: {condition()}.");
            await Task.Delay(50);
        }
    }

    protected static string Header(HttpResponseMessage response, string name) => response.Headers.GetValues(name).Single();

    protected static string OwnerIn(HttpResponseMessage response) => Header(response, CacheEndpoints.OwnerHeader);
}
