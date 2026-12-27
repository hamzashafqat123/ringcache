using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using RingCache.Core;
using RingCache.Node;

var builder = WebApplication.CreateBuilder(args);
var settings = NodeSettings.From(builder.Configuration);
var options = (builder.Configuration.GetSection("Cache").Get<CacheOptions>() ?? new CacheOptions()).Validated();
builder.WebHost.UseUrls(settings.ListenUrl);

builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(3));
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<ISource, HttpSource>();
builder.Services.AddSingleton<IPeerClient, HttpPeerClient>();
builder.Services.AddSingleton(services => new CacheNode(
    settings.Id, options, services.GetRequiredService<ISource>(), services.GetRequiredService<IPeerClient>()));
builder.Services.AddProblemDetails();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(swagger => swagger.SwaggerDoc("v1", new() { Title = "RingCache node", Version = "v1" }));

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseSwagger();
app.UseSwaggerUI();
app.MapCache();
app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

if (settings.ParseMembers() is { Count: > 0 } members)
{
    app.Services.GetRequiredService<CacheNode>().Apply(new Membership(1, members));
}

await app.StartAsync();

// With port 0 the system picks a free port. The program that started this node reads the address from this line.
var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
Console.WriteLine($"{NodeOutput.ReadyPrefix}{address}");

if (settings.StopWhenInputCloses)
{
    // The other end of this pipe closes when the parent ends, even if it crashes. This works the same on Windows and Linux.
    _ = Task.Factory.StartNew(
        () =>
        {
            while (Console.In.ReadLine() is not null)
            {
            }

            app.Lifetime.StopApplication();
        },
        TaskCreationOptions.LongRunning);
}

await app.WaitForShutdownAsync();

public static class NodeOutput
{
    public const string ReadyPrefix = "RingCache node ready at ";
}
