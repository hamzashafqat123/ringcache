using System.Globalization;
using RingCache.Core;

namespace RingCache.Tests;

/// <summary>How old a value can be, and what an invalidation promises.</summary>
public sealed class StalenessTests
{
    private const string Key = "key";

    // Shorter than the time limits of the nodes, so a run in which nodes wait for each other ends here.
    private static readonly TimeSpan Stuck = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task No_node_ever_returns_a_value_that_was_replaced_longer_ago_than_the_ttl()
    {
        // Random reads, writes, clock jumps, dead nodes and nodes with different lists of members. No invalidations: this
        // is the promise that holds even when nothing else does.
        var ttl = TimeSpan.FromSeconds(100);
        var staleReads = 0;
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            var cluster = new TestCluster(4, TestCluster.Patient with
            {
                Ttl = ttl,
                TtlJitter = random.Next(2) * 0.2,
                LoadTimeout = TimeSpan.FromSeconds(50),
                PeerTimeout = TimeSpan.FromSeconds(60),
                HotTtl = TimeSpan.FromSeconds(random.Next(1, 200)),
                FallbackTtl = TimeSpan.FromSeconds(random.Next(1, 200)),
                PeerCooldown = TimeSpan.FromSeconds(random.Next(20)),
                HotThreshold = random.Next(1, 4),
            });
            var replacedAt = new List<TimeSpan>(); // Entry v is when version v stopped being the newest.
            var now = TimeSpan.Zero;
            cluster.Source.Values[Key] = "0";

            // Slow loads and slow networks: time passes while a value is on its way.
            void Pass(int most)
            {
                var by = TimeSpan.FromSeconds(random.Next(most));
                now += by;
                cluster.Time.Advance(by);
            }

            void Write()
            {
                replacedAt.Add(now);
                cluster.Source.Values[Key] = replacedAt.Count.ToString(CultureInfo.InvariantCulture);
            }

            cluster.Source.BeforeAnswer = (_, _) =>
            {
                // Sometimes the value is replaced while the old one is on its way.
                if (random.Next(3) == 0)
                {
                    Write();
                }

                Pass(20);
                return Task.CompletedTask;
            };
            cluster.OnTheWire = () => { Pass(5); return Task.CompletedTask; };
            for (var step = 0; step < 150; step++)
            {
                var node = cluster.Nodes[random.Next(4)];
                switch (random.Next(20))
                {
                    case < 12:
                        var asked = now;
                        var version = int.Parse(TestCluster.Text(await node.GetAsync(Key).WaitAsync(Stuck))!, CultureInfo.InvariantCulture);
                        if (version < replacedAt.Count)
                        {
                            staleReads++;
                            var age = asked - replacedAt[version];
                            Assert.True(age <= ttl, $"Seed {seed}, step {step}: {node.Id} returned a value that was {age} out of date.");
                        }

                        break;
                    case < 15:
                        Write();
                        break;
                    case < 18:
                        Pass(40);
                        break;
                    case 18:
                        cluster.SetDown(node.Id, random.Next(2) == 0);
                        break;
                    default:
                        string[] ids = [.. cluster.Nodes.Select(n => n.Id).Where(_ => random.Next(3) > 0)];
                        if (ids.Length > 0)
                        {
                            node.Apply(TestCluster.Members(node.Members.Version + random.Next(1, 3), ids));
                        }

                        break;
                }
            }
        }

        Assert.True(staleReads > 1000, $"Only {staleReads} stale reads happened, so this run did not test much.");
    }

    [Fact]
    public async Task A_read_that_starts_after_a_confirmed_invalidation_never_sees_the_old_value()
    {
        var cluster = new TestCluster(4, TestCluster.Patient with { HotThreshold = 1 });
        cluster.Source.Values[Key] = "0";
        cluster.Source.BeforeAnswer = (_, _) => WanderAsync();
        cluster.OnTheWire = WanderAsync;
        var confirmed = 0;
        var done = false;

        var readers = Enumerable.Range(0, 24).Select(reader => Task.Run(async () =>
        {
            var reads = 0;
            for (; !Volatile.Read(ref done); reads++)
            {
                var atLeast = Volatile.Read(ref confirmed);
                var seen = int.Parse((await cluster.ReadAsync($"n{(reader % 4) + 1}", Key))!, CultureInfo.InvariantCulture);
                Assert.True(seen >= atLeast, $"Version {atLeast} was confirmed, but a later read returned version {seen}.");
                await Task.Yield();
            }

            return reads;
        })).ToList();

        for (var version = 1; version <= 2000 && !readers.Any(r => r.IsFaulted); version++)
        {
            cluster.Source.Values[Key] = version.ToString(CultureInfo.InvariantCulture);
            var result = await cluster.Nodes[version % 4].InvalidateAsync(Key);
            Assert.Empty(result.Unreachable);
            Volatile.Write(ref confirmed, version);
            await WanderAsync();
        }

        Volatile.Write(ref done, true);
        Assert.All(await Task.WhenAll(readers), reads => Assert.True(reads > 0));

        static async Task WanderAsync()
        {
            for (var i = Random.Shared.Next(6); i > 0; i--)
            {
                await Task.Yield();
            }
        }
    }

    [Fact]
    public async Task A_load_that_was_running_during_an_invalidation_is_not_kept()
    {
        var cluster = new TestCluster(3);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cluster.Source.Values[Key] = "old";
        cluster.Source.BeforeAnswer = (_, _) => gate.Task;
        var early = cluster.Nodes.Select(node => node.GetAsync(Key)).ToList();
        await Wait.UntilAsync("everyone waits for one load", () => cluster.Nodes.Sum(n => n.Stats.Waiting) == 5);
        await Wait.UntilAsync("the load has read the old value", () => cluster.Source.LoadsOf(Key) == 1);

        cluster.Source.Values[Key] = "new";
        await cluster.Nodes[0].InvalidateAsync(Key);
        gate.SetResult();

        // They asked before the invalidation, so the old value is a correct answer for them. It must not stay.
        Assert.All(await Task.WhenAll(early), reply => Assert.Equal("old", TestCluster.Text(reply)));
        foreach (var node in cluster.Nodes)
        {
            Assert.Equal("new", await cluster.ReadAsync(node.Id, Key));
        }
    }

    [Fact]
    public async Task An_unreachable_node_is_named_and_can_serve_the_old_value_until_it_expires()
    {
        var cluster = new TestCluster(3);
        var owner = cluster.Nodes[0].Members.Ring.OwnerOf(Key);
        var other = cluster.Nodes.First(n => n.Id != owner).Id;
        cluster.Source.Values[Key] = "old";
        await cluster.ReadAsync(owner, Key);
        cluster.SetDown(owner, true);
        cluster.Source.Values[Key] = "new";

        var result = await cluster[other].InvalidateAsync(Key);

        Assert.Equal([owner], result.Unreachable);
        Assert.Equal(2, result.Confirmed.Count);
        Assert.Equal("old", await cluster.ReadAsync(owner, Key));
        cluster.Time.Advance(TestCluster.Patient.Ttl);
        Assert.Equal("new", await cluster.ReadAsync(owner, Key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_node_that_was_out_of_the_cluster_does_not_come_back_with_old_values(bool toldItWasRemoved)
    {
        var cluster = new TestCluster(2);
        var key = cluster.KeyOwnedBy("n1");
        cluster.Source.Values[key] = "old";
        await cluster.ReadAsync("n1", key);

        cluster["n2"].Apply(TestCluster.Members(2, "n2"));
        if (toldItWasRemoved)
        {
            cluster["n1"].Apply(TestCluster.Members(2, "n2"));
        }

        cluster.Source.Values[key] = "new";
        Assert.Empty((await cluster["n2"].InvalidateAsync(key)).Unreachable); // n1 is not a member, so it is not told.
        cluster.SetMembers(3, "n1", "n2");

        Assert.Equal("new", await cluster.ReadAsync("n1", key));
    }

    [Fact]
    public async Task A_removed_node_still_answers_but_keeps_nothing()
    {
        var cluster = new TestCluster(2);
        cluster.SetMembers(2, "n2");

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal($"value of key-{i}", await cluster.ReadAsync("n1", $"key-{i}"));
        }

        Assert.Equal(0, cluster["n1"].Stats.Main.Entries + cluster["n1"].Stats.Hot.Entries);
        Assert.Equal(20, cluster["n2"].Stats.Main.Entries);
    }
}
