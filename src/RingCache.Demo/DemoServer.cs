using System.Net.Sockets;
using System.Reflection;
using RingCache.Source;

namespace RingCache.Demo;

/// <summary>Serves the page, hosts the slow source and starts the nodes. It listens on the loopback address only.</summary>
public static class DemoServer
{
    private const string Url = "http://127.0.0.1:8208";

    public static async Task<int> RunAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls(Url);
        builder.Services.AddProblemDetails();
        await using var app = builder.Build();
        var source = new SlowSource { BeforeAnswer = (_, cancellation) => Task.Delay(400, cancellation) };
        await using var demo = new DemoCluster(new Uri($"{Url}/source/"), source);
        app.UseExceptionHandler();
        app.MapSlowSource(source);
        MapPage(app, demo);

        try
        {
            await app.StartAsync();
            await demo.StartAsync();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or SocketException)
        {
            Console.Error.WriteLine($"Could not start. Ports 8208 and {string.Join(", ", DemoCluster.Ports)} must be free.");
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        Console.WriteLine($"Demo page:  {Url}");
        Console.WriteLine($"Node API:   http://127.0.0.1:{DemoCluster.Ports[0]}/swagger");
        Console.WriteLine("Press Ctrl+C to stop everything.");
        await app.WaitForShutdownAsync();
        return 0;
    }

    private static void MapPage(WebApplication app, DemoCluster demo)
    {
        app.MapGet("/", () => Results.Stream(
            Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!, "text/html; charset=utf-8"));

        var api = app.MapGroup("/api").AddEndpointFilter(async (context, next) =>
        {
            // Another website open in the same browser must not be able to press these buttons.
            var request = context.HttpContext.Request;
            var origin = request.Headers.Origin.ToString();
            if (origin.Length > 0 && origin != $"{request.Scheme}://{request.Host}")
            {
                return Results.Problem("Requests from other sites are refused.", statusCode: 403);
            }

            try
            {
                return await next(context);
            }
            catch (DemoException e)
            {
                return Results.Problem(e.Message, statusCode: 409);
            }
        });
        api.MapGet("/state", demo.StateAsync);
        api.MapPost("/nodes", demo.AddAsync);
        api.MapDelete("/nodes/{id}", (string id) => demo.RemoveAsync(id));
        api.MapPost("/nodes/{id}/crash", (string id) => demo.CrashAsync(id));
        api.MapPost("/stampede", demo.StampedeAsync);
    }
}

public sealed class DemoException(string message) : Exception(message);
