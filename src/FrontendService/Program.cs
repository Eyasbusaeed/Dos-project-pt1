using System.Diagnostics;
using System.Globalization;

// Frontend service: the single entry point for clients. It exposes search/info/purchase and
// forwards them to the catalog and order services over HTTP. Listens on port 5000.
var builder = WebApplication.CreateBuilder(args);

// Console logs: a header line per entry, then the message (multi-line JSON data stays readable).
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = false; o.TimestampFormat = "HH:mm:ss "; });

// Share one bounded LRU across all frontend requests.
builder.Services.AddSingleton<FrontendService.Services.CacheService>();
builder.Services.AddControllers();
builder.Services.AddHttpClient();

// Each container has a default listener; host process tests may override it.
builder.WebHost.UseUrls(builder.Configuration["ASPNETCORE_URLS"] ?? "http://0.0.0.0:5000");

var app = builder.Build();

// Capture handler time when headers are committed, before the body travels to the client.
app.Use(async (context, next) =>
{
    var started = Stopwatch.GetTimestamp();
    context.Response.OnStarting(() =>
    {
        var milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        context.Response.Headers["X-Elapsed-Ms"] = milliseconds.ToString("F6", CultureInfo.InvariantCulture);
        return Task.CompletedTask;
    });
    await next(context);
});

app.MapControllers();
app.Run();
