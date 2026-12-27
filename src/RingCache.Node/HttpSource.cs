using System.Net;
using RingCache.Core;

namespace RingCache.Node;

/// <summary>Loads a value with GET {SourceUrl}{key}. 404 means there is no such key; any other error is a failed load.</summary>
public sealed class HttpSource(NodeSettings settings) : ISource, IDisposable
{
    private readonly HttpClient _http = Http.NewClient(settings.MaxValueBytes, connectTimeout: null);

    public async Task<SourceReply> LoadAsync(string key, CancellationToken cancellation)
    {
        using var response = await _http.GetAsync(new Uri(settings.SourceUrl + key), cancellation);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new SourceReply(null);
        }

        response.EnsureSuccessStatusCode();
        return new SourceReply(await response.Content.ReadAsByteArrayAsync(cancellation));
    }

    public void Dispose() => _http.Dispose();
}

internal static class Http
{
    /// <summary>A body above the limit is an error, so one value cannot fill the memory.</summary>
    /// <param name="connectTimeout">Null: only the caller's cancellation token limits the time.</param>
    public static HttpClient NewClient(int maxValueBytes, TimeSpan? connectTimeout) => new(new SocketsHttpHandler
    {
        ConnectTimeout = connectTimeout ?? Timeout.InfiniteTimeSpan,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        MaxConnectionsPerServer = 256,
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = maxValueBytes,
    };
}
