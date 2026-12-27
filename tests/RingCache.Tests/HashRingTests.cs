using System.Text;
using RingCache.Core;

namespace RingCache.Tests;

/// <summary>
/// Guarantee 1: one change of membership moves only about 1/N of the keys, and only to or from the changed node.
///
/// Between two neighbouring points, every position has the same owner. So checking one position per stretch covers every
/// possible key, not a sample of them.
/// </summary>
public sealed class HashRingTests
{
    private const int Cases = 300;

    [Fact]
    public void A_joining_node_only_takes_keys_and_takes_about_its_fair_share()
    {
        ForRandomClusters((before, node, seed) =>
        {
            var old = new HashRing(before);
            var next = new HashRing([.. before, node]);

            Assert.True(MovedOnlyTo(node, old, next), $"Seed {seed}: a key moved between two nodes that did not change.");
            AssertAboutOneNth(next.ShareOf(node), next.Nodes.Count, seed);
        });
    }

    [Fact]
    public void A_leaving_node_only_gives_keys_away()
    {
        ForRandomClusters((after, node, seed) =>
        {
            var old = new HashRing([.. after, node]);
            var next = new HashRing(after);

            Assert.True(
                Stretches(old, next).All(at => old.OwnerAt(at) == next.OwnerAt(at) || old.OwnerAt(at) == node),
                $"Seed {seed}: a key moved although its owner stayed.");
            AssertAboutOneNth(old.ShareOf(node), old.Nodes.Count, seed);
        });
    }

    [Fact]
    public void The_same_check_catches_hash_modulo_n()
    {
        string[] before = ["a", "b", "c", "d"];
        string[] after = ["a", "b", "c", "d", "e"];
        var keys = Enumerable.Range(0, 10_000).Select(i => StableHash.Of($"key-{i}")).ToList();

        var moved = keys.Where(k => before[(int)(k % 4)] != after[(int)(k % 5)]).ToList();

        Assert.True(moved.Count > 7_500, $"Expected about 8,000 of 10,000 to move, got {moved.Count}.");
        Assert.Contains(moved, k => after[(int)(k % 5)] != "e");
    }

    [Fact]
    public void The_shares_of_all_nodes_add_up_to_the_whole_ring()
    {
        ForRandomClusters((nodes, _, _) =>
        {
            var ring = new HashRing(nodes);
            Assert.Equal(1.0, ring.Nodes.Sum(ring.ShareOf), precision: 9);
        });
    }

    [Fact]
    public void Nodes_that_know_the_same_members_in_another_order_agree_on_every_owner()
    {
        ForRandomClusters((nodes, _, seed) =>
        {
            var ring = new HashRing(nodes);
            string[] shuffled = [.. nodes, nodes[0]];
            new Random(seed).Shuffle(shuffled);
            Assert.Equal(ring.Arcs(), new HashRing(shuffled).Arcs());
        });
    }

    [Fact]
    public void Two_nodes_on_the_same_point_are_resolved_the_same_way_everywhere()
    {
        // Every virtual node of every node lands on one of three positions.
        static ulong Crowded(string text) => (ulong)(text[^1] % 3) * 100;

        var one = new HashRing(["b", "a", "c"], 9, Crowded);
        var other = new HashRing(["c", "b", "a"], 9, Crowded);

        Assert.Equal(one.Arcs(), other.Arcs());
        Assert.All(one.Arcs(), arc => Assert.Equal("a", arc.Node));
    }

    [Fact]
    public void A_key_belongs_to_the_next_point_and_the_ring_closes()
    {
        var ring = new HashRing(["a", "b"], 1, text => text[0] == 'a' ? 100UL : 200UL);

        Assert.Equal("a", ring.OwnerAt(0));
        Assert.Equal("a", ring.OwnerAt(100));
        Assert.Equal("b", ring.OwnerAt(101));
        Assert.Equal("b", ring.OwnerAt(200));
        Assert.Equal("a", ring.OwnerAt(201));
        Assert.Equal("a", ring.OwnerAt(ulong.MaxValue));
    }

    [Theory]
    [InlineData("", 0xcbf29ce484222325)]
    [InlineData("a", 0xaf63dc4c8601ec8c)]
    [InlineData("foobar", 0x85944171f73967e8)]
    public void The_first_half_of_the_hash_is_standard_fnv_1a(string text, ulong expected) =>
        Assert.Equal(expected, StableHash.Fnv1a(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void The_hash_never_changes()
    {
        // If one of these numbers changes, nodes of the old and the new version disagree about owners.
        Assert.Equal(0xb456bcfc34c2cb2cUL, StableHash.Mix(1));
        Assert.Equal(0x48156682a05af03aUL, StableHash.Of("product:1"));
        Assert.Equal(0x590520d718275ed5UL, StableHash.Of("ключ"));
        Assert.Equal(StableHash.Mix(StableHash.Fnv1a(new byte[5000])), StableHash.Of(new string('\0', 5000)));
    }

    private static void ForRandomClusters(Action<string[], string, int> check)
    {
        for (var seed = 0; seed < Cases; seed++)
        {
            var random = new Random(seed);
            string NewName() => $"{(random.Next(2) == 0 ? "cache" : "10.0.0")}-{random.Next(1_000_000)}";
            string[] nodes = [.. Enumerable.Range(0, random.Next(1, 20)).Select(_ => NewName()).Distinct()];
            var other = NewName();
            if (!nodes.Contains(other))
            {
                check(nodes, other, seed);
            }
        }
    }

    private static bool MovedOnlyTo(string node, HashRing old, HashRing next) =>
        Stretches(old, next).All(at => old.OwnerAt(at) == next.OwnerAt(at) || next.OwnerAt(at) == node);

    private static IEnumerable<ulong> Stretches(HashRing one, HashRing other) =>
        one.Arcs().Concat(other.Arcs()).Select(arc => arc.To).Append(ulong.MaxValue).Distinct();

    /// <summary>With 256 points the share varies by about 6% from cluster to cluster. These limits are far outside that.</summary>
    private static void AssertAboutOneNth(double share, int nodes, int seed) =>
        Assert.True(share * nodes is > 0.6 and < 1.4, $"Seed {seed}: the share is {share:P1} with {nodes} nodes.");
}
