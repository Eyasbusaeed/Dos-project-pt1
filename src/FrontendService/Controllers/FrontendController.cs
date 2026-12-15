using System.Net;
using System.Net.Sockets;
using FrontendService.Services;
using Microsoft.AspNetCore.Mvc;

namespace FrontendService.Controllers;

[ApiController]
public class FrontendController(CacheService cache, IHttpClientFactory clients, IConfiguration config,
    ILogger<FrontendController> logger) : ControllerBase
{
    // Independent counters balance catalog misses and purchases under concurrency.
    private static int _catalogIndex = -1, _orderIndex = -1;

    [HttpGet("/info/{id:int}")]
    public Task<IActionResult> Info(int id) => Read($"info/{id}", $"info/{id}");

    // Titles, IDs and topic membership never change, so stock writes only invalidate info.
    [HttpGet("/search/{topic}")]
    public Task<IActionResult> Search(string topic) =>
        Read($"search/{topic.ToLowerInvariant()}", $"search/{Uri.EscapeDataString(topic)}");

    private async Task<IActionResult> Read(string key, string path)
    {
        var entry = cache.Get(key, out var generation);
        Response.Headers["X-Cache"] = entry == null ? "MISS" : "HIT";
        if (entry != null)
        {
            logger.LogInformation("CACHE HIT {Key} from {Replica}", key, entry.Replica);
            return Content(entry.Json, "application/json");
        }
        logger.LogInformation("CACHE MISS {Key}", key);
        return await Forward(path, key, generation);
    }

    [HttpPost("/purchase/{id:int}")]
    public Task<IActionResult> Purchase(int id) => Forward($"purchase/{id}", null, 0);

    private async Task<IActionResult> Forward(string path, string? key, long generation)
    {
        bool purchase = key == null;
        var urls = (purchase ? config["ORDER_URL"] ?? "http://order1:3000,http://order2:3000"
            : config["CATALOG_URL"] ?? "http://catalog1:4000,http://catalog2:4000")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        uint start = (uint)(purchase ? Interlocked.Increment(ref _orderIndex) : Interlocked.Increment(ref _catalogIndex));
        var client = clients.CreateClient();
        for (uint i = 0; i < urls.Length; i++)
        {
            var replica = urls[(start + i) % (uint)urls.Length];
            try
            {
                using var request = new HttpRequestMessage(purchase ? HttpMethod.Post : HttpMethod.Get, $"{replica}/{path}");
                using var response = await client.SendAsync(request);
                if (!purchase && response.StatusCode == HttpStatusCode.ServiceUnavailable) continue;
                var json = await response.Content.ReadAsStringAsync();
                if (key != null && response.IsSuccessStatusCode)
                    cache.Put(key, new CachedResponse(json, replica), generation);
                logger.LogInformation("{Path} served by {Replica}", path, replica);
                return new ContentResult { Content = json, ContentType = "application/json", StatusCode = (int)response.StatusCode };
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                logger.LogWarning(ex, "{Replica} unavailable for {Path}", replica, path);
                // Only replay a purchase when the connection failed before delivery.
                if (purchase && ex.InnerException is not SocketException { SocketErrorCode:
                    SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.TryAgain or
                    SocketError.HostUnreachable or SocketError.NetworkUnreachable }) break;
            }
        }
        return StatusCode(503, new { message = "Upstream unavailable" });
    }

    [HttpPost("/invalidate/{id:int}")]
    public IActionResult Invalidate(int id, string? phase)
    {
        cache.Invalidate($"info/{id}", phase);
        logger.LogInformation("CACHE INVALIDATE {Id} {Phase}", id, phase);
        return NoContent();
    }

    [HttpPost("/cache/clear")]
    public IActionResult Clear() { cache.Clear(); return NoContent(); }

    [HttpGet("/cache/stats")]
    public IActionResult Stats() => Ok(cache.Stats());
}
