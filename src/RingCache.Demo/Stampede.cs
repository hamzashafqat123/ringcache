using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RingCache.Node;

namespace RingCache.Demo;

public sealed record StampedeResult(int Requests, int Succeeded, double Milliseconds, IReadOnlyDictionary<string, int> Via);

/// <summary>Sends many requests at the same moment, each on its own connection, spread evenly over the given nodes.</summary>
public sealed class Stampede : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectCallback = async (context, cancellation) => await ConnectAsync(context.DnsEndPoint, cancellation),
    })
    {
        Timeout = TimeSpan.FromMinutes(5),
    };

    /// <summary>What went wrong for each request that got no value.</summary>
    public ConcurrentQueue<string> Errors { get; } = new();

    public async Task<StampedeResult> RunAsync(IReadOnlyList<Uri> nodes, int requests, Func<int, string> keyOf)
    {
        var via = new ConcurrentDictionary<string, int>();
        var succeeded = 0;
        var watch = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, requests).Select(async i =>
        {
            try
            {
                using var response = await _http.GetAsync(new Uri(nodes[i % nodes.Count], $"/cache/{keyOf(i)}"));
                if (response.IsSuccessStatusCode)
                {
                    Interlocked.Increment(ref succeeded);
                    via.AddOrUpdate(response.Headers.GetValues(CacheEndpoints.ViaHeader).First(), 1, (_, count) => count + 1);
                }
                else
                {
                    Errors.Enqueue($"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
            {
                Errors.Enqueue($"{e.GetType().Name}: {e.Message} {e.InnerException?.Message}");
            }
        }));
        return new StampedeResult(requests, succeeded, watch.Elapsed.TotalMilliseconds, via);
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// With thousands of connections, this machine can run out of local ports or buffers for a moment. Nothing was sent
    /// then, so trying again does not add a request.
    /// </summary>
    private static async Task<Stream> ConnectAsync(DnsEndPoint address, CancellationToken cancellation)
    {
        for (var attempt = 1; ; attempt++)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(address, cancellation);
                return new ResettingStream(socket);
            }
            catch (SocketException e) when (attempt < 100 && e.SocketErrorCode
                is SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable or SocketError.NoBufferSpaceAvailable)
            {
                socket.Dispose();
                await Task.Delay(100, cancellation);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Closes with a reset. A normal close leaves the local port in TIME_WAIT for minutes, and a few stampedes in a row
    /// would use up all ports of the machine.
    /// </summary>
    private sealed class ResettingStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        protected override void Dispose(bool disposing)
        {
            Socket.Close(timeout: 0);
            base.Dispose(disposing);
        }
    }
}
