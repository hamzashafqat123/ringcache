using RingCache.Core;

namespace RingCache.ClusterTests;

/// <summary>Guarantee 1 seen from outside: the source is asked again only for keys that changed owner.</summary>
public sealed class MembershipTests() : ClusterFixture("--Cache:HotBytes=0")
{
    private static readonly string[] Keys = [.. Enumerable.Range(0, 400).Select(i => $"item:{i}")];

    [Fact]
    public async Task A_joining_node_causes_reloads_only_for_the_keys_it_takes_over()
    {
        var before = await OwnersSeenByAsync("node-1");
        Assert.All(Keys, key => Assert.Equal(1, Source.LoadsOf(key)));

        await Cluster.StartAsync("node-4");
        await Cluster.SetMembersAsync([.. Three, "node-4"]);
        var after = await OwnersSeenByAsync("node-1");

        // node-1 still holds the values of keys it gave away, so it answers those without a load.
        var moved = Keys.Where(key => before[key] != after[key]).ToList();
        Assert.NotEmpty(moved);
        Assert.All(moved, key => Assert.Equal("node-4", after[key]));
        Assert.All(Keys, key => Assert.Equal(moved.Contains(key) && before[key] != "node-1" ? 2 : 1, Source.LoadsOf(key)));

        // Every process, and this one, names the same owner for every key.
        var ring = new HashRing([.. Three, "node-4"]);
        Assert.All(Keys, key => Assert.Equal(ring.OwnerOf(key), after[key]));
        foreach (var node in new[] { "node-2", "node-3", "node-4" })
        {
            Assert.Equal(after, await OwnersSeenByAsync(node));
        }
    }

    private async Task<Dictionary<string, string>> OwnersSeenByAsync(string node)
    {
        var owners = new Dictionary<string, string>();
        foreach (var key in Keys)
        {
            using var response = await GetAsync(node, key);
            response.EnsureSuccessStatusCode();
            owners[key] = OwnerIn(response);
        }

        return owners;
    }
}
