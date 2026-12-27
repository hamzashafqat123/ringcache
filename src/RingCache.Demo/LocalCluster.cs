using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using RingCache.Node;

namespace RingCache.Demo;

/// <summary>
/// Runs each node as its own operating system process and tells the nodes about each other. Used by the demo page, the
/// benchmark and the cluster tests.
/// </summary>
public sealed class LocalCluster(Uri source, params string[] nodeArguments) : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(120);

    private readonly ConcurrentDictionary<string, Process> _nodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Uri> _urls = new(StringComparer.Ordinal); // Kept after a crash.
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>The list of nodes that was sent out last. A crashed node stays in it until it is removed.</summary>
    public ClusterDto Current { get; private set; } = new(0, []);

    public Uri UrlOf(string id) => _urls[id];

    public bool IsAlive(string id)
    {
        try
        {
            return _nodes.TryGetValue(id, out var process) && !process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false; // Stopped and cleaned up between the two calls.
        }
    }

    /// <summary>Starts a process that is not in the ring yet. Port 0 lets the system choose, so no two programs can race for one.</summary>
    public async Task StartAsync(string id, int port = 0)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        string[] arguments =
        [
            Path.Combine(AppContext.BaseDirectory, "RingCache.Node.dll"),
            $"--contentRoot={AppContext.BaseDirectory}",
            $"--Node:Id={id}",
            $"--Node:ListenUrl=http://127.0.0.1:{port}",
            $"--Node:SourceUrl={source}",
            "--Node:StopWhenInputCloses=true",
            .. nodeArguments,
        ];
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var output = new ConcurrentQueue<string>();
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        void Read(string? line)
        {
            if (line is null)
            {
                return;
            }

            output.Enqueue(line);
            if (output.Count > 100)
            {
                output.TryDequeue(out _);
            }

            if (line.StartsWith(NodeOutput.ReadyPrefix, StringComparison.Ordinal))
            {
                ready.TrySetResult(new Uri(line[NodeOutput.ReadyPrefix.Length..]));
            }
        }

        process.OutputDataReceived += (_, e) => Read(e.Data);
        process.ErrorDataReceived += (_, e) => Read(e.Data);
        process.Exited += (_, _) => ready.TrySetException(new InvalidOperationException(
            $"{id} stopped while starting:{Environment.NewLine}{string.Join(Environment.NewLine, output)}"));
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            _urls[id] = await ready.Task.WaitAsync(StartTimeout);
            _nodes[id] = process;
        }
        catch
        {
            await StopAsync(process);
            throw;
        }
    }

    /// <summary>Sends the next version of the list to every live node, including nodes that are no longer in it.</summary>
    public async Task SetMembersAsync(params string[] ids)
    {
        Current = new ClusterDto(
            Current.Version + 1,
            [.. ids.Select(id => new MemberDto(id, UrlOf(id).GetLeftPart(UriPartial.Authority)))]);
        await Task.WhenAll(_nodes.Keys.Where(IsAlive).Select(id => SendMembersAsync(id, Current)));
    }

    /// <summary>Sends any list to one node. Tests use it to make nodes disagree.</summary>
    public async Task SendMembersAsync(string id, ClusterDto cluster)
    {
        using var response = await _http.PutAsJsonAsync(new Uri(UrlOf(id), "/cluster"), cluster);
        response.EnsureSuccessStatusCode();
    }

    public async Task<StatusDto?> StatusAsync(string id)
    {
        if (!IsAlive(id))
        {
            return null;
        }

        try
        {
            return await _http.GetFromJsonAsync<StatusDto>(new Uri(UrlOf(id), "/status"));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>Kills the process with no warning. The list of nodes does not change.</summary>
    public async Task KillAsync(string id)
    {
        if (_nodes.TryRemove(id, out var process))
        {
            await StopAsync(process);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _nodes.Keys)
        {
            await KillAsync(id);
        }

        _http.Dispose();
    }

    private static async Task StopAsync(Process process)
    {
        using (process)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }
}
