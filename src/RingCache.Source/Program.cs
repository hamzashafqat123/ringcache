using RingCache.Source;

// The slow source as its own service, used by docker-compose.yml. The demo and the tests host the same class themselves.
var builder = WebApplication.CreateBuilder(args);
var delay = TimeSpan.FromMilliseconds(builder.Configuration.GetValue("DelayMs", 300));
var app = builder.Build();
app.MapSlowSource(new SlowSource { BeforeAnswer = (_, cancellation) => Task.Delay(delay, cancellation) });
app.MapGet("/health", () => "ok");
app.Run();
