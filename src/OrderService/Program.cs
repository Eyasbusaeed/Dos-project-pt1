using OrderService.Data;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddSingleton<OrderRepository>();
builder.Services.AddHttpClient();

// Each container has a default listener; host process tests may override it.
builder.WebHost.UseUrls(builder.Configuration["ASPNETCORE_URLS"] ?? "http://0.0.0.0:3000");

var app = builder.Build();

app.MapControllers();
app.Run();