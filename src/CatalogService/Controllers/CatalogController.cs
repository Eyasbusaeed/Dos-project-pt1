using System.Diagnostics;
using System.Globalization;
using CatalogService.Models;
using CatalogService.Data;
using Microsoft.AspNetCore.Mvc;

namespace CatalogService.Controllers;

/// <summary>Body of the update request. All fields optional; at least one must be present.</summary>
public class UpdateRequest
{
    /// <summary>New absolute price.</summary>
    public decimal? Price { get; set; }
    /// <summary>New absolute stock quantity.</summary>
    public int? Quantity { get; set; }
    /// <summary>Relative stock change (+ increases, - decreases).</summary>
    public int? Delta { get; set; }
}

/// <summary>REST API of the catalog service. All responses are JSON.</summary>
[ApiController]
[Route("/")]
public class CatalogController : ControllerBase
{
    private readonly CatalogRepository _repo;
    private readonly ILogger<CatalogController> _logger;

    // Serialize invalidation, disk mutation and replica delivery in the same order.
    private static readonly SemaphoreSlim Writes = new(1);
    private static readonly SemaphoreSlim Recovery = new(1);
    private static volatile bool _caughtUp;
    // Primary remembers a failed delivery until a complete replay succeeds.
    private static volatile bool _needsSync = true;
    private readonly IHttpClientFactory _clients;
    private readonly IConfiguration _config;
    private bool Backup => _config["REPLICA"] == "catalog2";

    public CatalogController(CatalogRepository repo, ILogger<CatalogController> logger, IHttpClientFactory clients, IConfiguration config)
    {
        _repo = repo;
        _clients = clients;
        _config = config;
        _logger = logger;
    }

    // Pretty JSON for log output, so the console shows the actual data like the client sees it.
    private static readonly System.Text.Json.JsonSerializerOptions LogJson = new(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true };
    private static string Pretty(object o) => System.Text.Json.JsonSerializer.Serialize(o, LogJson);

    /// <summary>GET /search/{topic} - query by subject. Returns [{id,title}], empty list if none.</summary>
    [HttpGet("search/{topic}")]
    public IActionResult Search(string topic)
    {
        var books = _repo.GetByTopic(topic);
        var results = books.Select(b => new { id = b.Id, title = b.Title }).ToList();
        _logger.LogInformation("GET /search/{Topic} -> {Count} result(s). Search results:\n{Json}", topic, books.Count, Pretty(results));
        return Ok(results);
    }

    /// <summary>GET /info/{id} - query by item. 404 if the book does not exist.</summary>
    [HttpGet("info/{id:int}")]
    public async Task<IActionResult> Info(int id)
    {
        // A cheap primary check also detects a transient missed delivery without a restart.
        // The backup still serves the book from its own CSV.
        if (Backup)
        {
            await Recovery.WaitAsync();
            try
            {
                using var sync = await _clients.CreateClient().PostAsync(
                    $"{_config["PRIMARY_URL"]}/sync?ifNeeded={_caughtUp}", null);
                sync.EnsureSuccessStatusCode();
                _caughtUp = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                // A previously synchronized backup can serve its snapshot during a primary outage.
                if (!_caughtUp || ex is HttpRequestException { StatusCode: not null })
                    return StatusCode(503, new { message = "Backup recovering" });
            }
            finally { Recovery.Release(); }
        }
        var book = _repo.GetById(id);
        if (book == null)
        {
            _logger.LogWarning("GET /info/{Id} -> 404 not found", id);
            return NotFound(new { message = $"Book {id} not found" });
        }
        var item = new { id = book.Id, title = book.Title, quantity = book.Quantity, price = book.Price, topic = book.Topic };
        _logger.LogInformation("GET /info/{Id} -> Item found:\n{Json}", id, Pretty(item));
        return Ok(item);
    }

    /// <summary>
    /// PUT or POST /update/{id} - change price and/or stock. "quantity" sets an absolute value,
    /// "delta" adds/subtracts. The whole change is atomic and never allows negative stock.
    /// </summary>
    [HttpPut("update/{id:int}")]
    [HttpPost("update/{id:int}")]
    public Task<IActionResult> Update(int id, [FromBody] UpdateRequest req) =>
        Write(id, req, () => ApplyUpdate(id, req));

    private IActionResult ApplyUpdate(int id, UpdateRequest req)
    {
        if (req.Price == null && req.Quantity == null && req.Delta == null)
            return BadRequest(new { message = "Provide at least one of: price, quantity, delta" });
        if (req.Price is < 0)
            return BadRequest(new { message = "price must not be negative" });
        if (req.Quantity is < 0)
            return BadRequest(new { message = "quantity must not be negative" });

        string? error = null;
        var (found, changed, book) = _repo.Update(id, b =>
        {
            // Compute the resulting stock first so nothing is modified if it would go negative.
            long newQty = req.Quantity ?? b.Quantity;
            if (req.Delta.HasValue) newQty += req.Delta.Value;
            if (newQty is < 0 or > int.MaxValue)
            {
                error = $"Stock is outside the supported range (would be {newQty})";
                return false;
            }
            b.Quantity = (int)newQty;
            if (req.Price.HasValue) b.Price = req.Price.Value;
            return true;
        });

        if (!found)
        {
            _logger.LogWarning("UPDATE /update/{Id} -> 404 not found", id);
            return NotFound(new { message = $"Book {id} not found" });
        }
        if (!changed)
        {
            _logger.LogWarning("UPDATE /update/{Id} rejected: {Error}", id, error);
            return BadRequest(new { message = error });
        }

        var updated = new { id = book!.Id, title = book.Title, quantity = book.Quantity, price = book.Price, topic = book.Topic };
        _logger.LogInformation("UPDATE /update/{Id} (price={Price}, quantity={Qty}, delta={Delta}) -> Item updated:\n{Json}",
            id, req.Price, req.Quantity, req.Delta, Pretty(updated));
        return Ok(updated);
    }

    /// <summary>
    /// POST /decrement/{id} - atomically reduce stock by one. Check and decrement happen under the
    /// repository lock, so concurrent purchases can never oversell. 409 when out of stock.
    /// </summary>
    [HttpPost("decrement/{id:int}")]
    public Task<IActionResult> Decrement(int id) =>
        Write(id, null, () => ApplyDecrement(id));

    private IActionResult ApplyDecrement(int id)
    {
        var (found, changed, book) = _repo.Update(id, b =>
        {
            if (b.Quantity <= 0) return false;
            b.Quantity -= 1;
            return true;
        });

        if (!found)
        {
            _logger.LogWarning("POST /decrement/{Id} -> 404 not found", id);
            return NotFound(new { message = $"Book {id} not found" });
        }
        if (!changed)
        {
            _logger.LogWarning("POST /decrement/{Id} -> 409 out of stock ({Title})", id, book!.Title);
            return Conflict(new { message = "Book out of stock", id = book.Id, title = book.Title, quantity = book.Quantity });
        }

        var after = new { id = book!.Id, title = book.Title, quantity = book.Quantity, price = book.Price, topic = book.Topic };
        _logger.LogInformation("POST /decrement/{Id} -> stock decremented, item now:\n{Json}", id, Pretty(after));
        return Ok(after);
    }

    // The backup only applies full snapshots received from its primary.
    [HttpPost("replicate/{id:int}")]
    public IActionResult Replicate(int id, Book state)
    {
        if (!Backup || state.Id != id) return BadRequest();
        var result = _repo.Update(id, book =>
        {
            book.Title = state.Title;
            book.Topic = state.Topic;
            book.Quantity = state.Quantity;
            book.Price = state.Price;
            return true;
        });
        return result.Found ? NoContent() : NotFound();
    }

    // A returning backup asks the primary to replay a snapshot under the normal write gate.
    [HttpPost("sync")]
    public async Task<IActionResult> Sync(bool ifNeeded = false)
    {
        if (Backup) return BadRequest();
        if (ifNeeded && !_needsSync) return NoContent(); // Healthy backups need no disk access here.
        await Writes.WaitAsync();
        try
        {
            var client = _clients.CreateClient();
            foreach (var book in _repo.GetAll()) await Push(client, book);
            _needsSync = false;
            return NoContent();
        }
        finally { Writes.Release(); }
    }

    private async Task Push(HttpClient client, Book book)
    {
        using var response = await client.PostAsJsonAsync($"{_config["PEER_URL"]}/replicate/{book.Id}", book);
        response.EnsureSuccessStatusCode();
    }

    private async Task<IActionResult> Write(int id, UpdateRequest? body, Func<IActionResult> apply)
    {
        var client = _clients.CreateClient();
        if (Backup)
        {
            // Preserve status, JSON and invalidation timing across the forwarding hop.
            using var request = new HttpRequestMessage(new HttpMethod(Request.Method), $"{_config["PRIMARY_URL"]}{Request.Path}");
            if (body != null) request.Content = JsonContent.Create(body);
            try
            {
                using var upstream = await client.SendAsync(request);
                if (upstream.Headers.TryGetValues("X-Invalidate-Ms", out var timing))
                    Response.Headers["X-Invalidate-Ms"] = timing.First();
                return new ContentResult { StatusCode = (int)upstream.StatusCode, ContentType = "application/json",
                    Content = await upstream.Content.ReadAsStringAsync() };
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                return StatusCode(503, new { message = "Catalog primary unavailable" });
            }
        }

        await Writes.WaitAsync();
        try
        {
            var url = $"{_config["FRONTEND_URL"]}/invalidate/{id}";
            var elapsed = Stopwatch.StartNew();
            // Suspend cache fills until replication finishes; concurrent reads can still proceed.
            using var invalidated = await client.PostAsync(url + "?phase=begin", null);
            invalidated.EnsureSuccessStatusCode();
            elapsed.Stop();
            Response.Headers["X-Invalidate-Ms"] = elapsed.Elapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture);
            try
            {
                var result = apply();
                if (result is OkObjectResult)
                {
                    try { await Push(client, _repo.GetById(id)!); }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                    {
                        _needsSync = true;
                        _logger.LogWarning(ex, "Backup missed update for {Id}", id);
                    }
                }
                return result;
            }
            finally
            {
                // A failed completion leaves this item uncached, which is safe to read.
                try
                {
                    using var done = await client.PostAsync(url + "?phase=end", null);
                    done.EnsureSuccessStatusCode();
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not resume cache fills for {Id}", id);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return StatusCode(503, new { message = "Cache invalidation unavailable" });
        }
        finally { Writes.Release(); }
    }
}
