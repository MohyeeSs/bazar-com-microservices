using Microsoft.AspNetCore.Mvc;

using FrontendService.Caching;
using FrontendService.LoadBalancing;

namespace FrontendService.Controllers;

// The frontend exposes the client API and delegates catalog and order operations over HTTP.
[ApiController]
[Route("")]
public class FrontendController : ControllerBase
{
    private readonly IHttpClientFactory _clients;
    private readonly CatalogReadCache _cache;
    private readonly ReplicaBalancer _catalogReplicas;
    private readonly ReplicaBalancer _orderReplicas;
    private readonly ILogger<FrontendController> _logger;

    public FrontendController(
        IHttpClientFactory clients, CatalogReadCache cache,
        [FromKeyedServices("catalog")] ReplicaBalancer catalogReplicas,
        [FromKeyedServices("order")] ReplicaBalancer orderReplicas,
        ILogger<FrontendController> logger)
    {
        _clients = clients;
        _cache = cache;
        _catalogReplicas = catalogReplicas;
        _orderReplicas = orderReplicas;
        _logger = logger;
    }

    [HttpGet("search/{topic}")]
    public Task<IActionResult> Search(string topic) =>
        ReadCatalogAsync($"search/{Uri.EscapeDataString(topic)}", CatalogReadCache.SearchKey(topic));

    [HttpGet("info/{id:int}")]
    public async Task<IActionResult> GetInfo(int id)
    {
        if (id <= 0)
            return BadRequest(new { error = "Invalid book ID." });

        return await ReadCatalogAsync($"info/{id}", CatalogReadCache.BookKey(id));
    }

    private async Task<IActionResult> ReadCatalogAsync(string path, string cacheKey)
    {
        if (!_cache.TryStartRead(cacheKey, out var generation, out var cached))
            return CatalogReadUnavailable();

        if (cached is not null)
            return ReturnResponse(cached);

        try
        {
            using var catalog = _clients.CreateClient("catalog");
            // A cache miss goes to the next Catalog replica in round-robin order.
            using var response = await _catalogReplicas.SendAsync(
                catalog, replica => new HttpRequestMessage(HttpMethod.Get, new Uri(replica, path)), HttpContext.RequestAborted);
            var result = await ReadResponseAsync(response);
            return _cache.TryFinishRead(cacheKey, generation, result)
                ? ReturnResponse(result)
                : CatalogReadUnavailable();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Catalog request {Path} failed: {Error}", path, ex.Message);
            return StatusCode(503, new { error = "Catalog service unavailable." });
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning("Catalog request {Path} timed out", path);
            return StatusCode(504, new { error = "Catalog service request timed out." });
        }
    }

    private ObjectResult CatalogReadUnavailable() =>
        StatusCode(503, new { error = "Catalog data is being updated or has changed. Try again." });

    [HttpPost("purchase/{id:int}")]
    public async Task<IActionResult> Purchase(int id)
    {
        _logger.LogInformation("Received purchase request for book {BookId}", id);
        if (id <= 0)
            return BadRequest(new { error = "Invalid book ID." });

        using var order = _clients.CreateClient("order");

        try
        {
            using var response = await _orderReplicas.SendAsync(
                order, replica => new HttpRequestMessage(HttpMethod.Post, new Uri(replica, $"purchase/{id}")),
                HttpContext.RequestAborted);

            return ReturnResponse(await ReadResponseAsync(response));
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Could not send purchase for book {BookId} to Order: {Error}", id, ex.Message);
            return StatusCode(503, new
            {
                error = "Order service unavailable."
            });
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning("Order purchase request for book {BookId} timed out", id);
            return StatusCode(504, new
            {
                error = "Order service request timed out."
            });
        }
    }

    private static async Task<CatalogReadCache.Response> ReadResponseAsync(HttpResponseMessage response) =>
        new((int)response.StatusCode, await response.Content.ReadAsStringAsync(),
            response.Content.Headers.ContentType?.ToString() ?? "application/json");

    private ContentResult ReturnResponse(CatalogReadCache.Response response)
    {
        _logger.Log(response.StatusCode >= 500 ? LogLevel.Warning : LogLevel.Information,
            "Returning HTTP {StatusCode} for {Path}", response.StatusCode, Request.Path);
        // Preserve the downstream HTTP status and JSON body for the caller.
        return new ContentResult
        {
            Content = response.Content,
            ContentType = response.ContentType,
            StatusCode = response.StatusCode
        };
    }
}
