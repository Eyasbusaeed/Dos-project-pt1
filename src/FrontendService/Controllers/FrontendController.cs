using Microsoft.AspNetCore.Mvc;
using FrontendService.Models;
using FrontendService.Services;

namespace FrontendService.Controllers;

[ApiController]
[Route("/")]
public class FrontendController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly CacheService _cache;
    private readonly ILogger<FrontendController> _logger;

    private static readonly string[] CatalogReplicas = { "http://catalog1:4000", "http://catalog2:4000" };
    private static readonly string[] OrderReplicas = { "http://order1:3000", "http://order2:3000" };
    private static int _catalogIndex = 0;
    private static int _orderIndex = 0;
    private static readonly object _lock = new();

    public FrontendController(IHttpClientFactory hf, CacheService cache, ILogger<FrontendController> logger)
    {
        _httpClientFactory = hf;
        _cache = cache;
        _logger = logger;
    }

    private string GetCatalogReplica()
    {
        lock (_lock)
        {
            var url = CatalogReplicas[_catalogIndex];
            _catalogIndex = (_catalogIndex + 1) % CatalogReplicas.Length;
            return url;
        }
    }

    private string GetOrderReplica()
    {
        lock (_lock)
        {
            var url = OrderReplicas[_orderIndex];
            _orderIndex = (_orderIndex + 1) % OrderReplicas.Length;
            return url;
        }
    }

    [HttpGet("search/{topic}")]
    public async Task<IActionResult> Search(string topic)
    {
        var client = _httpClientFactory.CreateClient();
        var catalogUrl = GetCatalogReplica();
        var response = await client.GetAsync($"{catalogUrl}/search/{topic}");
        var content = await response.Content.ReadAsStringAsync();
        return StatusCode((int)response.StatusCode, content);
    }

    [HttpGet("info/{id:int}")]
    public async Task<IActionResult> Info(int id)
    {
        var cachedBook = _cache.Get(id);
        if (cachedBook != null)
        {
            _logger.LogInformation("CACHE HIT for book {Id}", id);
            return Ok(cachedBook);
        }

        _logger.LogInformation("CACHE MISS for book {Id}", id);

        var client = _httpClientFactory.CreateClient();
        var catalogUrl = GetCatalogReplica();
        var response = await client.GetAsync($"{catalogUrl}/info/{id}");
        
        if (!response.IsSuccessStatusCode)
            return StatusCode((int)response.StatusCode, await response.Content.ReadAsStringAsync());

        var book = await response.Content.ReadFromJsonAsync<BookInfo>();
        if (book != null) _cache.Put(id, book);

        return Ok(book);
    }

    [HttpPost("purchase/{id:int}")]
    public async Task<IActionResult> Purchase(int id)
    {
        var client = _httpClientFactory.CreateClient();
        var orderUrl = GetOrderReplica();
        var response = await client.PostAsync($"{orderUrl}/purchase/{id}", null);
        var content = await response.Content.ReadAsStringAsync();
        return StatusCode((int)response.StatusCode, content);
    }

    [HttpPost("invalidate/{id:int}")]
    public IActionResult Invalidate(int id)
    {
        _cache.Invalidate(id);
        _logger.LogInformation("CACHE INVALIDATED for book {Id}", id);
        return Ok();
    }
}