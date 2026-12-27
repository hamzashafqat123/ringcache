using System.Globalization;
using RingCache.Core;

namespace RingCache.Node;

/// <summary>
/// Node to node calls. The answering node always sets <see cref="ResultHeader"/>. An answer without it did not come from
/// the cache logic (a proxy, a crash page, another program on that port) and counts as no answer.
/// </summary>
public sealed class HttpPeerClient(NodeSettings settings) : IPeerClient, IDisposable
{
    public const string ResultHeader = "X-RingCache-Result";
    public const string FreshForHeader = "X-RingCache-Fresh-Ms";
    public const string Found = "found";
    public const string Missing = "missing";
    public const string LoadFailed = "load-failed";

    private readonly HttpClient _http = Http.NewClient(settings.MaxValueBytes, settings.ConnectTimeout);

    public async Task<PeerReply> GetAsync(Peer peer, string key, CancellationToken cancellation)
    {
        try
        {
            using var response = await _http.GetAsync(UrlOf(peer, key), cancellation);
            switch (Header(response, ResultHeader))
            {
                case Found when response.IsSuccessStatusCode
                    && long.TryParse(Header(response, FreshForHeader), NumberStyles.None, CultureInfo.InvariantCulture, out var ms):
                    return new PeerReply(await response.Content.ReadAsByteArrayAsync(cancellation), TimeSpan.FromMilliseconds(ms));
                case Missing:
                    return new PeerReply(null, TimeSpan.Zero);
                case LoadFailed:
                    throw new LoadFailedException($"{peer.Id}, the owner of '{key}', could not load it from the source.");
                default:
                    throw new PeerUnavailableException($"{peer.Id} gave status {(int)response.StatusCode} and no result.");
            }
        }
        catch (Exception e) when (IsNetworkFailure(e, cancellation))
        {
            throw new PeerUnavailableException($"{peer.Id} did not answer: {e.Message}", e);
        }
    }

    public async Task InvalidateAsync(Peer peer, string key, CancellationToken cancellation)
    {
        try
        {
            using var response = await _http.DeleteAsync(UrlOf(peer, key), cancellation);
            if (!response.IsSuccessStatusCode)
            {
                throw new PeerUnavailableException($"{peer.Id} gave status {(int)response.StatusCode}.");
            }
        }
        catch (Exception e) when (IsNetworkFailure(e, cancellation))
        {
            throw new PeerUnavailableException($"{peer.Id} did not answer: {e.Message}", e);
        }
    }

    public void Dispose() => _http.Dispose();

    // A connect timeout also arrives as TaskCanceledException, and .NET 8 can let ObjectDisposedException out of the
    // socket when a connect attempt is abandoned.
    private static bool IsNetworkFailure(Exception e, CancellationToken cancellation) =>
        e is HttpRequestException or IOException or ObjectDisposedException
        || (e is OperationCanceledException && !cancellation.IsCancellationRequested);

    private static Uri UrlOf(Peer peer, string key) => new(peer.Url, $"/peer/{key}");

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.First() : null;
}
