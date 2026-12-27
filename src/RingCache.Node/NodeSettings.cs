using System.Text.RegularExpressions;
using RingCache.Core;

namespace RingCache.Node;

public sealed partial record NodeSettings
{
    public string Id { get; init; } = "";

    public string ListenUrl { get; init; } = "";

    public string SourceUrl { get; init; } = "";

    /// <summary>The first list of nodes, "a=http://host:1,b=http://host:2". Empty means: wait for PUT /cluster.</summary>
    public string Members { get; init; } = "";

    /// <summary>For connections to other nodes. An owner that cannot be reached in this time counts as down.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(1);

    public int MaxValueBytes { get; init; } = 1024 * 1024;

    /// <summary>Set by a program that starts nodes. The node stops when that program ends, however it ends.</summary>
    public bool StopWhenInputCloses { get; init; }

    public static NodeSettings From(IConfiguration configuration)
    {
        var settings = configuration.GetSection("Node").Get<NodeSettings>() ?? new NodeSettings();
        if (!IsValidId(settings.Id))
        {
            throw new InvalidOperationException("Set Node:Id to a name of 1 to 64 letters, digits, '.', '_' or '-'.");
        }

        if (!IsHttpUrl(settings.SourceUrl) || !settings.SourceUrl.EndsWith('/'))
        {
            throw new InvalidOperationException("Set Node:SourceUrl to an http address that ends with '/'.");
        }

        return settings;
    }

    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>
    /// Plain characters only. A key is part of the URL, and proxies and clients rewrite things like "%2F" and "..".
    /// </summary>
    public static bool IsValidKey(string key) => KeyPattern().IsMatch(key) && key is not ("." or "..");

    public static bool IsHttpUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme is ("http" or "https");

    public IReadOnlyList<Peer> ParseMembers() =>
        [.. Members.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(item =>
        {
            var parts = item.Split('=', 2);
            return parts.Length == 2 && IsValidId(parts[0]) && IsHttpUrl(parts[1])
                ? new Peer(parts[0], new Uri(parts[1]))
                : throw new InvalidOperationException($"Node:Members has an entry that is not id=url: '{item}'.");
        })];

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._:-]{1,200}\z")]
    private static partial Regex KeyPattern();
}
