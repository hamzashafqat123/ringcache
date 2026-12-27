using System.Net;
using System.Net.Http.Json;
using RingCache.Node;

namespace RingCache.ClusterTests;

public sealed class HttpContractTests : ClusterFixture
{
    [Fact]
    public async Task Invalidation_reaches_every_node_and_names_the_ones_it_could_not_reach()
    {
        var key = KeysOwnedBy("node-1").First();
        Source.Write(key, "old");
        for (var i = 0; i < 4; i++) // Enough reads for the other nodes to keep a copy.
        {
            Assert.All(await ReadEverywhereAsync(key), value => Assert.Equal("old", value));
        }

        Source.Write(key, "new");
        Assert.All(await ReadEverywhereAsync(key), value => Assert.Equal("old", value));
        using var done = await Http.DeleteAsync(new Uri(Cluster.UrlOf("node-3"), $"/cache/{key}"));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.All(await ReadEverywhereAsync(key), value => Assert.Equal("new", value));

        await Cluster.KillAsync("node-2");
        using var partly = await Http.DeleteAsync(new Uri(Cluster.UrlOf("node-3"), $"/cache/{key}"));
        Assert.Equal(HttpStatusCode.BadGateway, partly.StatusCode);
        Assert.Contains("\"unreachable\":[\"node-2\"]", await partly.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Errors_are_problem_json_and_a_failed_load_is_tried_again_on_the_next_request()
    {
        var key = KeysOwnedBy("node-1").First();
        Source.BeforeAnswer = (_, _) => throw new InvalidOperationException("The database is down.");
        await AssertProblemAsync(HttpStatusCode.BadGateway, GetAsync("node-2", key));
        Assert.Equal(1, Source.LoadsOf(key));
        Source.BeforeAnswer = (_, _) => Task.CompletedTask;
        using var recovered = await GetAsync("node-2", key);
        Assert.Equal($"record of {key}", await recovered.Content.ReadAsStringAsync());
        Assert.Equal(("node-2", "node-1", "owner"), (
            Header(recovered, CacheEndpoints.NodeHeader), OwnerIn(recovered), Header(recovered, CacheEndpoints.ViaHeader)));

        await AssertProblemAsync(HttpStatusCode.NotFound, GetAsync("node-1", "missing-1"));
        await AssertProblemAsync(HttpStatusCode.NotFound, GetAsync("node-2", "missing-1"));
        await AssertProblemAsync(HttpStatusCode.BadRequest, GetAsync("node-1", "a%2Fb"));
        await AssertProblemAsync(HttpStatusCode.BadRequest, GetAsync("node-1", "a%0A"));
        await AssertProblemAsync(HttpStatusCode.BadRequest, GetAsync("node-1", new string('k', 201)));

        var cluster = new Uri(Cluster.UrlOf("node-1"), "/cluster");
        await AssertProblemAsync(HttpStatusCode.Conflict, Http.PutAsJsonAsync(cluster, new ClusterDto(1, [new MemberDto("node-9", "http://127.0.0.1:1")])));
        await AssertProblemAsync(HttpStatusCode.BadRequest, Http.PutAsJsonAsync(cluster, new ClusterDto(9, [])));
        await AssertProblemAsync(HttpStatusCode.BadRequest, Http.PutAsJsonAsync(cluster, new ClusterDto(9, [new MemberDto("a", "file:///etc/passwd")])));

        using var tooLarge = await PutTooLargeValueAndReadAsync();
        Assert.Equal(HttpStatusCode.BadGateway, tooLarge.StatusCode);
    }

    private async Task<HttpResponseMessage> PutTooLargeValueAndReadAsync()
    {
        Source.Write("large", new string('x', (1024 * 1024) + 1));
        return await GetAsync("node-1", "large");
    }

    private async Task<string[]> ReadEverywhereAsync(string key) => await Task.WhenAll(Three.Select(async node =>
    {
        using var response = await GetAsync(node, key);
        return await response.Content.ReadAsStringAsync();
    }));

    private static async Task AssertProblemAsync(HttpStatusCode expected, Task<HttpResponseMessage> request)
    {
        using var response = await request;
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }
}
