using CatalogService.Data;

// Catalog service: owns the book data (id, title, stock, price, topic).
// Listens on port 4000 inside the container / on the host.
var builder = WebApplication.CreateBuilder(args);

// Console logs: a header line per entry, then the message (multi-line JSON data stays readable).
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = false; o.TimestampFormat = "HH:mm:ss "; });

builder.Services.AddControllers();
// One repository instance for the whole process; it serialises file access with a lock.
builder.Services.AddSingleton<CatalogRepository>();

builder.WebHost.UseUrls("http://0.0.0.0:4000");

var app = builder.Build();

app.MapControllers();
app.Run();
