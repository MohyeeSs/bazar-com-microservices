using Microsoft.AspNetCore.Mvc;

using FrontendService.Caching;

namespace FrontendService.Controllers;

// The frontend exposes the client API and delegates catalog and order operations over HTTP.
[ApiController]
[Route("")]
public class FrontendController : ControllerBase
{
    private readonly IHttpClientFactory _clients;
    private readonly CatalogReadCache _cache;
    private readonly ILogger<FrontendController> _logger;

    public FrontendController(IHttpClientFactory clients, CatalogReadCache cache, ILogger<FrontendController> logger)
    {
        _clients = clients;
        _cache = cache;
        _logger = logger;
    }

    [HttpGet("search/{topic}")]
    public async Task<IActionResult> Search(string topic)
    {
        _logger.LogInformation("Received search request for {Topic}", topic);
        try
        {
            return await ReadCatalogAsync($"search/{Uri.EscapeDataString(topic)}", CatalogReadCache.SearchKey(topic));
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Could not search Catalog for {Topic}: {Error}", topic, ex.Message);
            return StatusCode(503, new { error = "Catalog service unavailable." });
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning("Catalog search for {Topic} timed out", topic);
            return StatusCode(504, new { error = "Catalog service request timed out." });
        }
    }

    [HttpGet("info/{id:int}")]
    public async Task<IActionResult> GetInfo(int id)
    {
        _logger.LogInformation("Received information request for book {BookId}", id);
        if (id <= 0)
            return BadRequest(new { error = "Invalid book ID." });

        try
        {
            return await ReadCatalogAsync($"info/{id}", CatalogReadCache.BookKey(id));
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Could not read book {BookId} from Catalog: {Error}", id, ex.Message);
            return StatusCode(503, new { error = "Catalog service unavailable." });
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning("Catalog information request for book {BookId} timed out", id);
            return StatusCode(504, new { error = "Catalog service request timed out." });
        }
    }

    // Read through to Catalog only when a valid cached response is unavailable.
    private async Task<IActionResult> ReadCatalogAsync(string path, string cacheKey)
    {
        if (!_cache.TryStartRead(cacheKey, out var generation, out var cached))
            return CatalogReadUnavailable();

        if (cached is not null)
            return ReturnResponse(cached);

        var catalog = _clients.CreateClient("catalog");

        using var response = await catalog.GetAsync(path);
        var result = await ReadResponseAsync(response);
        if (!_cache.TryFinishRead(cacheKey, generation, result))
            return CatalogReadUnavailable();

        return ReturnResponse(result);
    }

    private ObjectResult CatalogReadUnavailable() =>
        StatusCode(503, new { error = "Catalog data is being updated or has changed. Try again." });

    [HttpPost("purchase/{id:int}")]
    public async Task<IActionResult> Purchase(int id)
    {
        _logger.LogInformation("Received purchase request for book {BookId}", id);
        if (id <= 0)
            return BadRequest(new { error = "Invalid book ID." });

        var order = _clients.CreateClient("order");

        try
        {
            using var response = await order.PostAsync(
                $"purchase/{id}", null);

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
            "Returning HTTP {StatusCode} for {Path}: {Result}", response.StatusCode, Request.Path, response.Content);
        // Preserve the downstream HTTP status and JSON body for the caller.
        return new ContentResult
        {
            Content = response.Content,
            ContentType = response.ContentType,
            StatusCode = response.StatusCode
        };
    }
}
