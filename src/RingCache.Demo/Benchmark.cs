using System.Diagnostics;
using System.Globalization;
using RingCache.Core;

namespace RingCache.Demo;

/// <summary>Three node processes, the source and the clients, all on this machine.</summary>
public static class Benchmark
{
    private const int Clients = 32;
    private const int Keys = 100;
    private static readonly TimeSpan StepTime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(6);
    private static readonly string[] Ids = ["node-1", "node-2", "node-3"];

    public static async Task<int> RunAsync()
    {
        await using var source = await SourceHost.StartAsync();
        source.Source.BeforeAnswer = (_, cancellation) => Task.Delay(50, cancellation);
        var ring = new HashRing(Ids);
        string[] keys = [.. Enumerable.Range(0, 10_000).Select(i => $"bench:{i}").Where(k => ring.OwnerOf(k) == Ids[0]).Take(Keys)];

        Console.WriteLine($"{Clients} clients, {Keys} cached keys owned by node-1, {StepTime.TotalSeconds:0} s per step after {WarmUp.TotalSeconds:0} s of warm-up.");
        Console.WriteLine();
        Console.WriteLine("| Read of a cached key | Per second | Median | 99th percentile |");
        Console.WriteLine("|---|---|---|---|");
        await using (var cluster = await StartAsync(source.Url, "--Cache:Ttl=00:10:00", "--Cache:HotTtl=00:05:00"))
        {
            await StepAsync("Asked at the owner", cluster.UrlOf(Ids[0]), keys);
            await StepAsync("Asked at another node, hot copy there", cluster.UrlOf(Ids[1]), keys);
        }

        await using (var cluster = await StartAsync(source.Url, "--Cache:Ttl=00:10:00", "--Cache:HotBytes=0"))
        {
            await StepAsync("Asked at another node, hot cache off", cluster.UrlOf(Ids[1]), keys);
        }

        await using (var cluster = await StartAsync(source.Url))
        {
            await StampedesAsync(cluster, source);
        }

        return 0;
    }

    private static async Task<LocalCluster> StartAsync(Uri source, params string[] arguments)
    {
        var cluster = new LocalCluster(source, arguments);
        foreach (var id in Ids)
        {
            await cluster.StartAsync(id);
        }

        await cluster.SetMembersAsync(Ids);
        return cluster;
    }

    private static async Task StepAsync(string name, Uri node, string[] keys)
    {
        await MeasureAsync(node, keys, WarmUp);
        var watch = Stopwatch.StartNew();
        var times = await MeasureAsync(node, keys, StepTime);
        var perSecond = times.Count / watch.Elapsed.TotalSeconds;
        times.Sort();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {name} | {perSecond:N0} | {times[times.Count / 2]:F1} ms | {times[(int)(times.Count * 0.99)]:F1} ms |"));
    }

    private static async Task<List<double>> MeasureAsync(Uri node, string[] keys, TimeSpan time)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var total = Stopwatch.StartNew();
        var perClient = await Task.WhenAll(Enumerable.Range(0, Clients).Select(async client =>
        {
            var times = new List<double>();
            for (var i = client; total.Elapsed < time; i++)
            {
                var began = Stopwatch.GetTimestamp();
                using var response = await http.GetAsync(new Uri(node, $"/cache/{keys[i % keys.Length]}"));
                response.EnsureSuccessStatusCode();
                times.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            }

            return times;
        }));
        return [.. perClient.SelectMany(times => times)];
    }

    private static async Task StampedesAsync(LocalCluster cluster, SourceHost source)
    {
        const int Rounds = 10;
        const int Requests = 3000;
        source.Source.BeforeAnswer = (_, cancellation) => Task.Delay(500, cancellation);
        using var stampede = new Stampede();
        var urls = Ids.Select(cluster.UrlOf).ToList();
        await stampede.RunAsync(urls, Requests, i => $"warm-up:{i % 50}");

        var results = new List<(int Loads, StampedeResult Result)>();
        for (var round = 0; round < Rounds; round++)
        {
            var key = $"cold:{round}";
            var result = await stampede.RunAsync(urls, Requests, _ => key);
            results.Add((source.Source.LoadsOf(key), result));
        }

        var slowest = results.Select(r => r.Result.Milliseconds).Order().ToList();
        Console.WriteLine();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Stampede: {Rounds} rounds of {Requests:N0} requests at once for one missing key, 500 ms source."));
        Console.WriteLine($"Loads per round: {string.Join(", ", results.Select(r => r.Loads))}. Failed requests: {results.Sum(r => r.Result.Requests - r.Result.Succeeded)}.");
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Time until the last of the {Requests:N0} was answered: median {slowest[Rounds / 2]:N0} ms, worst {slowest[^1]:N0} ms."));
    }
}
