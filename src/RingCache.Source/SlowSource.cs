using System.Collections.Concurrent;
using System.Text;

namespace RingCache.Source;

public sealed record SourceStats(long TotalLoads, int MostAtOnce);

/// <summary>
/// Stands in for the slow database behind the cache. It counts every read it receives, which is what makes the claim
/// "one load per key" checkable: the count is taken here, outside the cache.
/// </summary>
public sealed class SlowSource
{
    private readonly ConcurrentDictionary<string, string> _written = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _loads = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private long _total;
    private int _active;
    private int _mostAtOnce;

    /// <summary>Runs before each answer, after the read was counted and its value was taken. Tests use it to hold a load open or to make it fail.</summary>
    public Func<string, CancellationToken, Task> BeforeAnswer { get; set; } = (_, _) => Task.CompletedTask;

    public SourceStats Stats
    {
        get
        {
            lock (_gate)
            {
                return new SourceStats(_total, _mostAtOnce);
            }
        }
    }

    public int LoadsOf(string key) => _loads.GetValueOrDefault(key);

    public void Write(string key, string value) => _written[key] = value;

    /// <summary>Any key exists, with a made-up record, except keys that start with "missing". Null means not found.</summary>
    public async Task<string?> ReadAsync(string key, CancellationToken cancellation)
    {
        _loads.AddOrUpdate(key, 1, (_, count) => count + 1);
        lock (_gate)
        {
            _total++;
            _mostAtOnce = Math.Max(_mostAtOnce, ++_active);
        }

        try
        {
            var value = _written.TryGetValue(key, out var written) ? written
                : key.StartsWith("missing", StringComparison.Ordinal) ? null
                : $"record of {key}";
            await BeforeAnswer(key, cancellation);
            return value;
        }
        finally
        {
            lock (_gate)
            {
                _active--;
            }
        }
    }
}

public static class SlowSourceEndpoints
{
    /// <summary>Adds the source to a web app: read, write, and the counters.</summary>
    public static void MapSlowSource(this IEndpointRouteBuilder app, SlowSource source)
    {
        app.MapGet("/source/{key}", async (string key, CancellationToken cancellation) =>
            await source.ReadAsync(key, cancellation) is { } value
                ? Results.Bytes(Encoding.UTF8.GetBytes(value), "application/octet-stream")
                : Results.NotFound());

        app.MapPut("/source/{key}", async (string key, HttpRequest request) =>
        {
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            source.Write(key, await reader.ReadToEndAsync());
            return Results.NoContent();
        });

        app.MapGet("/stats", () => source.Stats);
        app.MapGet("/stats/{key}", (string key) => new { key, loads = source.LoadsOf(key) });
    }
}
