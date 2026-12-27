using System.Globalization;
using RingCache.Core;

namespace RingCache.Node;

public sealed record MemberDto(string Id, string Url);

public sealed record ClusterDto(long Version, IReadOnlyList<MemberDto> Nodes);

public sealed record StatusDto(string Id, ClusterDto Cluster, int VirtualNodes, NodeStats Stats);

public static class CacheEndpoints
{
    public const string NodeHeader = "X-RingCache-Node";
    public const string OwnerHeader = "X-RingCache-Owner";
    public const string ViaHeader = "X-RingCache-Via";
    public const int MaxNodes = 200;

    public static void MapCache(this IEndpointRouteBuilder app)
    {
        var client = app.MapGroup("/").WithTags("Clients");
        client.MapGet("/cache/{key}", GetAsync).WithSummary("Read a key. Any node can be asked.")
            .Produces<byte[]>(200, "application/octet-stream").ProducesProblem(400).ProducesProblem(404).ProducesProblem(502).ProducesProblem(503);
        client.MapDelete("/cache/{key}", InvalidateAsync).WithSummary("Make every node drop its copy of a key.")
            .Produces<InvalidationResult>().ProducesProblem(400).ProducesProblem(502).ProducesProblem(503);
        client.MapGet("/health", () => "ok").WithSummary("The process is up.");

        var operators = app.MapGroup("/").WithTags("Operators");
        operators.MapGet("/status", (CacheNode node) => new StatusDto(node.Id, Describe(node.Members), HashRing.DefaultVirtualNodes, node.Stats))
            .WithSummary("This node's list of nodes, counters and memory use.");
        operators.MapPut("/cluster", ApplyCluster).WithSummary("Give this node a newer list of nodes.")
            .Produces<ClusterDto>().ProducesProblem(400).ProducesProblem(409);

        var peers = app.MapGroup("/peer").WithTags("Between nodes");
        peers.MapGet("/{key}", GetForPeerAsync).WithSummary("Read a key without asking a third node.");
        peers.MapDelete("/{key}", (string key, CacheNode node) =>
        {
            if (!NodeSettings.IsValidKey(key))
            {
                return BadKey();
            }

            node.InvalidateHere(key);
            return Results.NoContent();
        }).WithSummary("Drop this node's copy only.");
    }

    private static async Task<IResult> GetAsync(string key, CacheNode node, HttpContext context)
    {
        if (!NodeSettings.IsValidKey(key))
        {
            return BadKey();
        }

        var headers = context.Response.Headers;
        headers[NodeHeader] = node.Id;
        if (node.Members.Ring is { IsEmpty: false } ring)
        {
            headers[OwnerHeader] = ring.OwnerOf(key);
        }

        try
        {
            var reply = await node.GetAsync(key, context.RequestAborted);
            headers[ViaHeader] = reply.Via.ToString().ToLowerInvariant();
            return reply.Value is { } value
                ? Results.Bytes(value, "application/octet-stream")
                : Results.Problem($"The source has no value for '{key}'.", statusCode: 404);
        }
        catch (LoadFailedException e)
        {
            return Results.Problem(e.Message, statusCode: 502);
        }
        catch (NoMembersException e)
        {
            return Results.Problem(e.Message, statusCode: 503);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty; // The client has left. The load goes on for the others.
        }
    }

    private static async Task<IResult> GetForPeerAsync(string key, CacheNode node, HttpContext context)
    {
        if (!NodeSettings.IsValidKey(key))
        {
            return BadKey();
        }

        var headers = context.Response.Headers;
        try
        {
            var reply = await node.GetForPeerAsync(key, context.RequestAborted);
            if (reply.Value is not { } value)
            {
                headers[HttpPeerClient.ResultHeader] = HttpPeerClient.Missing;
                return Results.Problem($"The source has no value for '{key}'.", statusCode: 404);
            }

            var freshFor = Math.Max(0, (long)(reply.ExpiresAt - node.Now).TotalMilliseconds);
            headers[HttpPeerClient.FreshForHeader] = freshFor.ToString(CultureInfo.InvariantCulture);
            headers[HttpPeerClient.ResultHeader] = HttpPeerClient.Found;
            return Results.Bytes(value, "application/octet-stream");
        }
        catch (LoadFailedException e)
        {
            headers[HttpPeerClient.ResultHeader] = HttpPeerClient.LoadFailed;
            return Results.Problem(e.Message, statusCode: 502);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
    }

    private static async Task<IResult> InvalidateAsync(string key, CacheNode node)
    {
        if (!NodeSettings.IsValidKey(key))
        {
            return BadKey();
        }

        try
        {
            var result = await node.InvalidateAsync(key);
            return result.Unreachable.Count == 0
                ? Results.Ok(result)
                : Results.Problem(
                    "Some nodes did not confirm. They may serve the old value until it expires. It is safe to try again.",
                    statusCode: 502,
                    extensions: new Dictionary<string, object?> { ["confirmed"] = result.Confirmed, ["unreachable"] = result.Unreachable });
        }
        catch (NoMembersException e)
        {
            return Results.Problem(e.Message, statusCode: 503);
        }
    }

    private static IResult ApplyCluster(ClusterDto cluster, CacheNode node, ILogger<CacheNode> logger)
    {
        if (cluster.Version < 1 || cluster.Nodes is not { Count: >= 1 and <= MaxNodes } nodes
            || nodes.Any(n => n is null || !NodeSettings.IsValidId(n.Id) || !NodeSettings.IsHttpUrl(n.Url))
            || nodes.DistinctBy(n => n.Id).Count() != nodes.Count)
        {
            return Results.Problem($"Send a version of at least 1 and 1 to {MaxNodes} nodes, each with its own id and an http url.", statusCode: 400);
        }

        if (!node.Apply(new Membership(cluster.Version, nodes.Select(n => new Peer(n.Id, new Uri(n.Url))))))
        {
            return Results.Problem(
                $"This node already has version {node.Members.Version}, and it is newer or lists different nodes.", statusCode: 409);
        }

        logger.LogInformation("Cluster version {Version}: {Nodes}", cluster.Version, string.Join(", ", nodes.Select(n => n.Id)));
        return Results.Ok(Describe(node.Members));
    }

    private static ClusterDto Describe(Membership members) =>
        new(members.Version, [.. members.Peers.Select(p => new MemberDto(p.Id, p.Url.GetLeftPart(UriPartial.Authority)))]);

    private static IResult BadKey() => Results.Problem(
        "A key has 1 to 200 characters: letters, digits, '.', '_', ':' or '-'. It cannot be '.' or '..'.", statusCode: 400);
}
