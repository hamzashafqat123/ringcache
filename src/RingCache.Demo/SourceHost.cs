using RingCache.Source;

namespace RingCache.Demo;

/// <summary>Hosts the slow source inside this process, so the benchmark and the tests can read its counters directly.</summary>
public sealed class SourceHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private SourceHost(WebApplication app, SlowSource source)
    {
        _app = app;
        Source = source;
    }

    public SlowSource Source { get; }

    public Uri Url => new(_app.Urls.First() + "/source/");

    public static async Task<SourceHost> StartAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders(); // Tests make the source fail on purpose.
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(1));
        var host = new SourceHost(builder.Build(), new SlowSource());
        host._app.MapSlowSource(host.Source);
        await host._app.StartAsync();
        return host;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
