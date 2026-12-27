using System.Diagnostics;
using System.Globalization;
using RingCache.Core;

namespace RingCache.Demo;

/// <summary>
/// Measures how evenly the ring divides the keys for different numbers of virtual nodes. Shares are exact arc lengths,
/// so nothing here depends on a sample of keys. The clusters have random names from a fixed seed.
/// </summary>
public static class Balance
{
    private const int Clusters = 200;

    public static int Run()
    {
        Console.WriteLine($"Load of the busiest node, compared with a perfectly equal share, over {Clusters} random clusters.");
        Console.WriteLine();
        Console.WriteLine("| Virtual nodes | 3 nodes: median / worst | 10 nodes: median / worst | Lookup, 10 nodes | Build, 10 nodes |");
        Console.WriteLine("|---|---|---|---|---|");
        foreach (var virtualNodes in new[] { 1, 16, 64, 128, 256, 512, 1024 })
        {
            var (lookup, build) = Cost(virtualNodes);
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {virtualNodes} | {Busiest(3, virtualNodes)} | {Busiest(10, virtualNodes)} | {lookup:F0} ns | {build:F2} ms |"));
        }

        return 0;
    }

    private static string Busiest(int nodes, int virtualNodes)
    {
        var random = new Random(1);
        var ratios = Enumerable.Range(0, Clusters).Select(_ =>
        {
            var ring = new HashRing(Enumerable.Range(0, nodes).Select(_ => $"cache-{random.NextInt64():x}"), virtualNodes);
            return ring.Nodes.Max(ring.ShareOf) * nodes;
        }).Order().ToList();
        return string.Create(CultureInfo.InvariantCulture, $"{ratios[Clusters / 2]:F2}x / {ratios[^1]:F2}x");
    }

    private static (double LookupNs, double BuildMs) Cost(int virtualNodes)
    {
        const int Lookups = 1_000_000;
        const int Builds = 20;
        string[] nodes = [.. Enumerable.Range(0, 10).Select(i => $"node-{i}")];
        string[] keys = [.. Enumerable.Range(0, 10_000).Select(i => $"product:{i}")];
        var ring = new HashRing(nodes, virtualNodes);
        double lookup = 0;
        for (var round = 0; round < 3; round++) // The first rounds let the JIT finish; the last one counts.
        {
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < Lookups; i++)
            {
                ring.OwnerOf(keys[i % keys.Length]);
            }

            lookup = watch.Elapsed.TotalNanoseconds / Lookups;
        }

        var building = Stopwatch.StartNew();
        for (var i = 0; i < Builds; i++)
        {
            _ = new HashRing(nodes, virtualNodes);
        }

        return (lookup, building.Elapsed.TotalMilliseconds / Builds);
    }
}
