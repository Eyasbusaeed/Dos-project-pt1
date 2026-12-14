using System.Net;
using Microsoft.AspNetCore.Mvc;
using OrderService.Data;
using OrderService.Models;

namespace OrderService.Controllers;

/// <summary>REST API of the order service. All responses are JSON.</summary>
[ApiController]
[Route("/")]
public class OrderController : ControllerBase
{
    private readonly OrderRepository _orders;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<OrderController> _logger;
    private readonly string _catalogUrl;
    private readonly IConfiguration _config;
    private bool Backup => _config["REPLICA"] == "order2";
    // Keep primary allocation and peer deliveries in the same sequence.
    private static readonly SemaphoreSlim Appends = new(1);

    public OrderController(OrderRepository orders, IHttpClientFactory hf, IConfiguration config, ILogger<OrderController> logger)
    {
        _config = config;
        _orders = orders;
        _httpClientFactory = hf;
        _logger = logger;
        // Catalog location comes from the CATALOG_URL environment variable (docker compose sets it).
        _catalogUrl = (config["CATALOG_URL"] ?? "http://catalog:4000").TrimEnd('/');
    }

    // Pretty JSON for log output, so the console shows the actual data like the client sees it.
    private static readonly System.Text.Json.JsonSerializerOptions LogJson = new(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true };
    private static string Pretty(object o) => System.Text.Json.JsonSerializer.Serialize(o, LogJson);

    /// <summary>
    /// POST /purchase/{id}. Looks the book up in the catalog (404 if unknown), then asks the catalog
    /// to atomically decrement its stock. If the catalog answers 409 the purchase fails (out of stock).
    /// Every attempt that reaches a known book is logged in the order CSV.
    /// </summary>
    [HttpPost("purchase/{id:int}")]
    public async Task<IActionResult> Purchase(int id)
    {
        _logger.LogInformation("POST /purchase/{Id}", id);
        var client = _httpClientFactory.CreateClient();
        try
        {
            // Step 1: verify the item exists.
            using var infoResp = await client.GetAsync($"{_catalogUrl}/info/{id}");
            if (infoResp.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogWarning("Purchase of unknown book {Id}", id);
                return NotFound(new { message = $"Book {id} not found" });
            }
            infoResp.EnsureSuccessStatusCode();
            var book = await infoResp.Content.ReadFromJsonAsync<BookInfo>();
            if (book == null) throw new InvalidOperationException("Empty response from catalog");
            _logger.LogInformation("Book fetched from catalog:\n{Json}", Pretty(book));

            // Step 2: atomic check-and-decrement inside the catalog (no read-then-write race here).
            using var decResp = await client.PostAsync($"{_catalogUrl}/decrement/{id}", null);

            if (decResp.StatusCode == HttpStatusCode.Conflict)
            {
                var failed = await Record(client, book, "failed");
                _logger.LogInformation("Order saved:\n{Json}", Pretty(failed));
                _logger.LogWarning("Order {OrderId} failed: '{Title}' is out of stock", failed.OrderId, book.Title);
                return Conflict(new { message = "Book out of stock", orderId = failed.OrderId, title = book.Title });
            }
            if (decResp.StatusCode == HttpStatusCode.NotFound)
                return NotFound(new { message = $"Book {id} not found" });
            decResp.EnsureSuccessStatusCode();

            var order = await Record(client, await decResp.Content.ReadFromJsonAsync<BookInfo>() ?? book, "succeeded");
            _logger.LogInformation("Order saved:\n{Json}", Pretty(order));
            _logger.LogInformation("bought book {Title}", book.Title);
            return Ok(new { message = "Book purchased successfully", orderId = order.OrderId, title = book.Title });
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError("Catalog service unreachable or failed: {Msg}", ex.Message);
            return StatusCode(503, new { message = "Catalog service unavailable" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Purchase error");
            return StatusCode(500, new { message = "Internal server error" });
        }
    }

    private async Task<Order> Record(HttpClient client, BookInfo book, string status)
    {
        // Both purchase handlers submit the same draft to the sole ID allocator.
        var draft = new Order { BookId = book.Id, Title = book.Title, Price = book.Price, Status = status };
        using var response = await client.PostAsJsonAsync($"{_config["PRIMARY_URL"]}/orders/append", draft);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Order>())!;
    }

    [HttpPost("orders/append")]
    public async Task<IActionResult> Append(Order draft)
    {
        if (Backup) return BadRequest();
        await Appends.WaitAsync();
        try
        {
            var order = _orders.Add(draft.BookId, draft.Title, draft.Price, draft.Status);
            try
            {
                using var delivered = await _httpClientFactory.CreateClient()
                    .PostAsJsonAsync($"{_config["PEER_URL"]}/orders/replicate", order);
                delivered.EnsureSuccessStatusCode();
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "Backup missed order {Id}", order.OrderId);
            }
            return Ok(order);
        }
        finally { Appends.Release(); }
    }

    [HttpPost("orders/replicate")]
    public async Task<IActionResult> Replicate(Order order)
    {
        if (!Backup) return BadRequest();
        // If a previous delivery failed, fetch missing rows before acknowledging.
        if (!_orders.ApplyReplica(order)) await CatchUp();
        return NoContent();
    }

    private async Task CatchUp()
    {
        int last = _orders.LastId;
        var rows = await _httpClientFactory.CreateClient().GetFromJsonAsync<List<Order>>(
            $"{_config["PRIMARY_URL"]}/orders?after={last}");
        foreach (var row in rows!) _orders.ApplyReplica(row);
    }

    /// <summary>GET /orders - returns the whole persistent order log.</summary>
    [HttpGet("orders")]
    public async Task<IActionResult> List(int after = 0)
    {
        // Reading a recovered backup also repairs a missing tail, even without a new purchase.
        if (Backup)
        {
            try { await CatchUp(); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "Serving persisted order history while primary is unavailable");
            }
        }
        var all = _orders.GetAll().Where(order => order.OrderId > after).ToList();
        _logger.LogInformation("GET /orders -> {Count} order(s)", all.Count);
        return Ok(all.Select(o => new
        {
            orderId = o.OrderId,
            timestampUtc = o.TimestampUtc,
            bookId = o.BookId,
            title = o.Title,
            price = o.Price,
            status = o.Status,
        }));
    }
}
