namespace RingCache.ClusterTests;

/// <summary>Guarantee 2: while the list of nodes does not change, a stampede causes one load per key in the whole cluster.</summary>
public sealed class StampedeTests : ClusterFixture
{
    [Fact]
    public async Task Three_thousand_requests_that_are_all_waiting_at_once_cause_one_load()
    {
        const int Requests = 3000;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Source.BeforeAnswer = (_, _) => gate.Task;

        var stampede = Clients.RunAsync(UrlsOf(Three), Requests, _ => "hot");

        // The load stays open until the nodes report that every request is inside and waiting. The two extra waiters are
        // the requests that the two other nodes sent to the owner.
        await UntilWaitingAsync(Requests + 2);
        gate.SetResult();
        var result = await stampede;

        Assert.Equal(Requests, result.Succeeded);
        Assert.Equal(1, Source.LoadsOf("hot"));
    }

    [Fact]
    public async Task Requests_for_many_keys_that_come_before_during_and_after_the_loads_cause_one_load_each()
    {
        const int Requests = 3000;
        const int Keys = 60;
        Source.BeforeAnswer = (_, cancellation) => Task.Delay(Random.Shared.Next(30), cancellation);

        var first = await Clients.RunAsync(UrlsOf(Three), Requests, i => $"key:{i % Keys}");
        var second = await Clients.RunAsync(UrlsOf(Three), Requests, i => $"key:{i / 7 % Keys}");

        Assert.Equal(Requests, first.Succeeded);
        Assert.Equal(Requests, second.Succeeded);
        Assert.All(Enumerable.Range(0, Keys), k => Assert.Equal(1, Source.LoadsOf($"key:{k}")));
        Assert.Equal(Keys, Source.Stats.TotalLoads);
    }

    [Fact]
    public async Task When_the_owner_is_killed_mid_load_the_others_still_answer_with_at_most_one_load_each()
    {
        const int Requests = 1000;
        var key = KeysOwnedBy("node-1").First();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Source.BeforeAnswer = (_, cancellation) => gate.Task.WaitAsync(cancellation);
        var stampede = Clients.RunAsync(UrlsOf("node-2", "node-3"), Requests, _ => key);
        await UntilWaitingAsync(Requests + 2);
        await UntilAsync("the owner's load has reached the source", () => Task.FromResult(Source.LoadsOf(key) == 1));

        await Cluster.KillAsync("node-1");
        await UntilAsync("both others load it themselves", () => Task.FromResult(Source.LoadsOf(key) == 3));
        gate.SetResult();

        Assert.Equal(Requests, (await stampede).Succeeded);
        Assert.Equal(Requests, (await Clients.RunAsync(UrlsOf("node-2", "node-3"), Requests, _ => key)).Succeeded);
        Assert.Equal(3, Source.LoadsOf(key)); // The killed owner's load and one for each survivor.

        // Once the dead node is taken out, there is one owner again.
        await Cluster.SetMembersAsync("node-2", "node-3");
        var next = KeysOwnedBy("node-1").Skip(1).First();
        await Clients.RunAsync(UrlsOf("node-2", "node-3"), Requests, _ => next);
        Assert.Equal(1, Source.LoadsOf(next));
    }
}
