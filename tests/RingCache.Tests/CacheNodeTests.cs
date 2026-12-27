using RingCache.Core;

namespace RingCache.Tests;

public sealed class CacheNodeTests
{
    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task A_stampede_over_all_nodes_causes_one_load_per_key()
    {
        var cluster = new TestCluster(5);
        cluster.Source.BeforeAnswer = (_, _) => _gate.Task;

        var callers = StartCallers(cluster, 2000, i => $"key-{i % 20}");
        await Wait.UntilAsync("every key is being loaded", () => cluster.Source.TotalLoads >= 20);
        await Wait.UntilAsync("every caller waits", () => cluster.Nodes.Sum(n => n.Stats.Waiting) >= 2000);
        _gate.SetResult();
        await Task.WhenAll(callers);

        Assert.All(Enumerable.Range(0, 20), k => Assert.Equal(1, cluster.Source.LoadsOf($"key-{k}")));
    }

    [Theory]
    [InlineData("n1")]
    [InlineData("n2")]
    public async Task A_caller_who_just_missed_the_end_of_a_load_does_not_cause_a_second_one(string late)
    {
        var cluster = new TestCluster(2, TestCluster.Patient with { HotBytes = 0 });
        var key = cluster.KeyOwnedBy("n1");

        // The late caller has looked in the cache and found nothing. Before it can join the load, the load ends.
        cluster[late].AfterMiss = () =>
        {
            cluster[late].AfterMiss = () => { };
            Assert.True(cluster["n1"].GetAsync(key).Wait(Wait.Patience));
        };

        Assert.Equal($"value of {key}", await cluster.ReadAsync(late, key));
        Assert.Equal(1, cluster.Source.LoadsOf(key));
    }

    [Fact]
    public async Task Callers_who_arrive_before_during_and_after_a_load_share_it()
    {
        for (var round = 0; round < 300; round++)
        {
            var cluster = new TestCluster(2);
            cluster.Source.BeforeAnswer = async (_, _) => await Task.Yield();

            await Task.WhenAll(StartCallers(cluster, 40, _ => "key"));

            Assert.Equal(1, cluster.Source.LoadsOf("key"));
        }
    }

    [Fact]
    public async Task A_failed_load_reaches_every_caller_on_every_node_and_is_not_cached()
    {
        var cluster = new TestCluster(3);
        cluster.Source.BeforeAnswer = async (_, _) =>
        {
            await _gate.Task;
            throw new InvalidOperationException("The database is down.");
        };

        var callers = StartCallers(cluster, 60, _ => "key");
        await Wait.UntilAsync("every caller waits", () => cluster.Nodes.Sum(n => n.Stats.Waiting) == 62);
        _gate.SetResult();

        foreach (var caller in callers)
        {
            await Assert.ThrowsAsync<LoadFailedException>(() => caller);
        }

        // The other two nodes did not try the source again: the owner's "it failed" was an answer.
        Assert.Equal(1, cluster.Source.LoadsOf("key"));

        cluster.Source.BeforeAnswer = (_, _) => Task.CompletedTask;
        Assert.Equal("value of key", await cluster.ReadAsync("n1", "key"));
    }

    [Theory]
    [InlineData("n1")]
    [InlineData("n2")]
    public async Task A_caller_who_gives_up_does_not_stop_the_load_for_the_others(string askedNode)
    {
        var cluster = new TestCluster(3);
        var loadWasCancelled = false;
        cluster.Source.BeforeAnswer = async (_, cancellation) =>
        {
            await _gate.Task;
            loadWasCancelled = cancellation.IsCancellationRequested;
        };
        var key = cluster.KeyOwnedBy("n1");
        using var impatient = new CancellationTokenSource();

        // The first caller starts everything, on the owner or on another node.
        var first = cluster[askedNode].GetAsync(key, impatient.Token);
        await Wait.UntilAsync("the load has begun", () => cluster.Source.LoadsOf(key) == 1);
        var others = StartCallers(cluster, 30, _ => key);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        _gate.SetResult();

        Assert.All(await Task.WhenAll(others), reply => Assert.Equal($"value of {key}", TestCluster.Text(reply)));
        Assert.False(loadWasCancelled);
        Assert.Equal(1, cluster.Source.LoadsOf(key));
    }

    [Fact]
    public async Task A_load_that_hangs_is_given_up_and_does_not_block_its_key()
    {
        var cluster = new TestCluster(1, TestCluster.Patient with { LoadTimeout = TimeSpan.FromMilliseconds(100) });
        cluster.Source.BeforeAnswer = (_, _) => _gate.Task; // Ignores cancellation, like a badly behaved driver.

        await Assert.ThrowsAsync<LoadFailedException>(() => cluster["n1"].GetAsync("key"));

        cluster.Source.BeforeAnswer = (_, _) => Task.CompletedTask;
        Assert.Equal("value of key", await cluster.ReadAsync("n1", "key"));
    }

    [Fact]
    public async Task A_missing_key_is_reported_and_not_remembered()
    {
        var cluster = new TestCluster(2);
        cluster.Source.Values["key"] = "missing";
        Assert.Null(await cluster.ReadAsync("n1", "key"));
        Assert.Null(await cluster.ReadAsync("n2", "key"));

        cluster.Source.Values["key"] = "created";

        Assert.Equal("created", await cluster.ReadAsync("n1", "key"));
        Assert.Equal("created", await cluster.ReadAsync("n2", "key"));
    }

    [Fact]
    public async Task When_the_owner_is_down_each_other_node_loads_a_key_at_most_once()
    {
        var cluster = new TestCluster(4);
        var key = cluster.KeyOwnedBy("n1");
        cluster.SetDown("n1", true);
        cluster.Source.BeforeAnswer = (_, _) => _gate.Task;

        var callers = StartCallers(cluster, 300, _ => key, "n2", "n3", "n4");
        await Wait.UntilAsync("each node loads", () => cluster.Source.LoadsOf(key) == 3);
        _gate.SetResult();
        await Task.WhenAll(callers);
        await Task.WhenAll(StartCallers(cluster, 300, _ => key, "n2", "n3", "n4"));

        Assert.Equal(3, cluster.Source.LoadsOf(key));
    }

    [Fact]
    public async Task Fallback_loads_are_limited_so_a_dead_owner_does_not_flood_the_source()
    {
        var cluster = new TestCluster(2, TestCluster.Patient with { MaxFallbackLoads = 3 });
        cluster.SetDown("n1", true);
        cluster.Source.BeforeAnswer = async (_, _) => await Task.Delay(1);
        var keys = Enumerable.Range(0, 100).Select(i => cluster.KeyOwnedBy("n1", i)).ToList();

        await Task.WhenAll(keys.Select(key => Task.Run(() => cluster["n2"].GetAsync(key))));

        Assert.All(keys, key => Assert.Equal(1, cluster.Source.LoadsOf(key)));
        Assert.InRange(cluster.Source.MostAtOnce, 1, 3);
        Assert.Equal(100, cluster["n2"].Stats.LoadsForOthers);
    }

    [Fact]
    public async Task After_a_failure_the_owner_is_left_alone_for_a_while_and_then_asked_again()
    {
        var cluster = new TestCluster(2);
        cluster.SetDown("n1", true);
        await cluster["n2"].GetAsync(cluster.KeyOwnedBy("n1", 0));
        cluster.SetDown("n1", false);

        Assert.Equal(ReplyVia.Fallback, (await cluster["n2"].GetAsync(cluster.KeyOwnedBy("n1", 1))).Via);
        Assert.Equal(1, cluster["n2"].Stats.PeerFailures);

        cluster.Time.Advance(TestCluster.Patient.PeerCooldown);
        Assert.Equal(ReplyVia.Owner, (await cluster["n2"].GetAsync(cluster.KeyOwnedBy("n1", 2))).Via);
    }

    [Fact]
    public async Task An_owner_that_accepts_a_request_and_never_answers_is_treated_as_down()
    {
        var cluster = new TestCluster(2, TestCluster.Patient with
        {
            LoadTimeout = TimeSpan.FromMilliseconds(200),
            PeerTimeout = TimeSpan.FromMilliseconds(400),
        })
        {
            OnTheWire = () => _gate.Task,
        };

        var reply = await cluster["n2"].GetAsync(cluster.KeyOwnedBy("n1"));

        Assert.Equal(ReplyVia.Fallback, reply.Via);
    }

    [Fact]
    public async Task Two_nodes_that_each_think_the_other_is_the_owner_still_answer()
    {
        var cluster = new TestCluster(2);
        Assert.True(cluster["n1"].Apply(TestCluster.Members(2, "n2")));
        Assert.True(cluster["n2"].Apply(TestCluster.Members(2, "n1")));

        // Both requests are on the wire before either arrives. If a request from a peer could wait for a request to a
        // peer, the two nodes would now wait for each other.
        var both = new Barrier();
        cluster.OnTheWire = () => both.ArriveAsync(2);

        var replies = await Task.WhenAll(cluster["n1"].GetAsync("key"), cluster["n2"].GetAsync("key")).WaitAsync(Wait.Patience);

        Assert.All(replies, reply => Assert.Equal("value of key", TestCluster.Text(reply)));
        Assert.Equal(2, cluster.Source.LoadsOf("key")); // One load per opinion. This is the price of disagreeing.
    }

    [Fact]
    public async Task A_popular_key_of_another_node_is_copied_and_the_copy_dies_with_the_original()
    {
        var cluster = new TestCluster(2, TestCluster.Patient with { Ttl = TimeSpan.FromMinutes(10), HotTtl = TimeSpan.FromMinutes(5), HotThreshold = 3 });
        var key = cluster.KeyOwnedBy("n1");
        async Task<ReplyVia> Ask() => (await cluster["n2"].GetAsync(key)).Via;

        Assert.Equal([ReplyVia.Owner, ReplyVia.Owner, ReplyVia.Owner, ReplyVia.Hot], new[] { await Ask(), await Ask(), await Ask(), await Ask() });

        // Take a new copy when the original has two minutes left. It must not live for five.
        cluster.Time.Advance(TimeSpan.FromMinutes(8));
        await Ask();
        await Ask();
        await Ask();
        Assert.Equal(ReplyVia.Hot, await Ask());
        cluster.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.NotEqual(ReplyVia.Hot, await Ask());
        Assert.Equal(2, cluster.Source.LoadsOf(key));
    }

    [Fact]
    public async Task Lifetimes_vary_but_never_pass_the_ttl()
    {
        var cluster = new TestCluster(1, TestCluster.Patient with { TtlJitter = 0.5 });

        var lives = new List<double>();
        for (var i = 0; i < 200; i++)
        {
            lives.Add((await cluster["n1"].GetAsync($"key-{i}")).ExpiresAt.TotalMinutes);
        }

        Assert.All(lives, minutes => Assert.InRange(minutes, 30, 60));
        Assert.True(lives.Max() - lives.Min() > 10, "The lifetimes are all alike.");
    }

    [Fact]
    public async Task A_node_only_accepts_a_newer_list_of_nodes()
    {
        var cluster = new TestCluster(2);
        var node = cluster["n1"];
        Assert.True(node.Apply(TestCluster.Members(5, "n1")));

        Assert.True(node.Apply(TestCluster.Members(5, "n1")));
        Assert.False(node.Apply(TestCluster.Members(5, "n1", "n2")));
        Assert.False(node.Apply(TestCluster.Members(4, "n1", "n2")));
        Assert.Equal(["n1"], node.Members.Ring.Nodes);

        var fresh = new CacheNode("new", TestCluster.Patient, cluster.Source, cluster);
        await Assert.ThrowsAsync<NoMembersException>(() => fresh.GetAsync("key"));
        await Assert.ThrowsAsync<NoMembersException>(() => fresh.InvalidateAsync("key"));
    }

    [Theory]
    [InlineData(5, 5, 60)]
    [InlineData(5, 3, 60)]
    [InlineData(5, 6, 5)]
    public void Time_limits_that_defeat_each_other_are_refused(int load, int peer, int ttl)
    {
        var options = new CacheOptions
        {
            LoadTimeout = TimeSpan.FromSeconds(load),
            PeerTimeout = TimeSpan.FromSeconds(peer),
            Ttl = TimeSpan.FromSeconds(ttl),
        };
        Assert.Throws<ArgumentException>(options.Validated);
    }

    private static List<Task<CacheReply>> StartCallers(TestCluster cluster, int count, Func<int, string> keyOf, params string[] nodes)
    {
        string[] ids = nodes.Length > 0 ? nodes : [.. cluster.Nodes.Select(n => n.Id)];
        return [.. Enumerable.Range(0, count).Select(i => Task.Run(() => cluster[ids[i % ids.Length]].GetAsync(keyOf(i))))];
    }

    private sealed class Barrier
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public Task ArriveAsync(int expected)
        {
            if (Interlocked.Increment(ref _arrived) == expected)
            {
                _all.SetResult();
            }

            return _all.Task;
        }
    }
}
