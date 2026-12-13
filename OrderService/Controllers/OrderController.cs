
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using OrderService.Data;
using OrderService.Models;
using OrderService.Replication;

namespace OrderService.Controllers;

// Order coordinates purchases over HTTP and owns the order history.
[ApiController]
[Route("")]
public class OrderController : ControllerBase
{
    private readonly IHttpClientFactory _clients;
    private readonly OrderDatabase _database;
    private readonly OrderReplicaOptions _replica;
    private readonly OrderReplication _replication;
    private readonly ILogger<OrderController> _logger;

    public OrderController(IHttpClientFactory clients, OrderDatabase database, OrderReplicaOptions replica,
        OrderReplication replication, ILogger<OrderController> logger)
    {
        _clients = clients;
        _database = database;
        _replica = replica;
        _replication = replication;
        _logger = logger;
    }

    [HttpPost("purchase/{id:int}")]
    public async Task<IActionResult> Purchase(int id)
    {
        _logger.LogInformation("Received purchase request for book {BookId}", id);
        if (id <= 0)
        {
            _logger.LogWarning("Rejected purchase request with invalid book ID {BookId}", id);
            return BadRequest(new { error = "Invalid book ID." });
        }

        if (_replica.IsSecondary)
            return await _replication.ForwardAsync(id, HttpContext.RequestAborted);
        if (_replica.IsPrimary)
            return await _replication.PurchaseAsync(() => PurchaseCoreAsync(id), HttpContext.RequestAborted);

        return await PurchaseCoreAsync(id);
    }

    [HttpPost("internal/replication/purchase/{id:int}")]
    public async Task<IActionResult> ForwardedPurchase(int id) =>
        _replica.IsPrimary ? await Purchase(id)
            : OrderReplication.Unavailable("Forwarded purchase did not reach the primary Order replica.");

    private async Task<IActionResult> PurchaseCoreAsync(int id)
    {
        using var catalog = _clients.CreateClient("catalog");

        CatalogBookInfo? book;

        try
        {
            _logger.LogInformation("Requesting information for book {BookId} from Catalog", id);
            using var infoResponse =
                await catalog.GetAsync($"info/{id}");

            if (infoResponse.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogWarning("Purchase rejected: Catalog could not find book {BookId}", id);
                return NotFound(new { error = "Book not found." });
            }

            if (!infoResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("Purchase failed: Catalog returned HTTP {StatusCode} for book {BookId}",
                    (int)infoResponse.StatusCode, id);
                return StatusCode(502,
                    new { error = "Catalog service error." });
            }

            book = await infoResponse.Content
                .ReadFromJsonAsync<CatalogBookInfo>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning("Could not read book {BookId} from Catalog: {Error}", id, ex.Message);
            return StatusCode(503,
                new { error = "Catalog service unavailable." });
        }

        if (book is null || string.IsNullOrWhiteSpace(book.Title))
        {
            _logger.LogWarning("Purchase failed: Catalog returned invalid information for book {BookId}", id);
            return StatusCode(502,
                new { error = "Invalid catalog response." });
        }

        // This read can be stale. Catalog's conditional update decides who gets the last copy.
        if (book.Quantity <= 0)
        {
            _logger.LogWarning("Purchase rejected: book {BookId} is out of stock", id);
            return Conflict(new { error = "Book is out of stock." });
        }

        // Both replicated histories must contain the pending order before asking Catalog to decrement stock.
        var order = await _database.CreatePendingAsync(
            id, book.Title, book.Price);
        var orderId = order.Id;
        _logger.LogInformation("Created pending order {OrderId} for book {BookId}", orderId, id);
        if (!await _replication.ReplicateAsync(order))
            return StatusCode(503, new { orderId, status = order.Status,
                error = "Order creation replication could not be confirmed. No stock change was requested." });

        try
        {
            _logger.LogInformation("Requesting stock decrement for book {BookId} from Catalog for order {OrderId}",
                id, orderId);
            using var updateResponse = await catalog.PutAsJsonAsync(
                $"update/{id}",
                new { quantityChange = -1 });

            if (updateResponse.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            {
                if (!await SaveStatusAsync(order, "Rejected"))
                    return StatusReplicationUnavailable(orderId);

                var error = updateResponse.StatusCode == HttpStatusCode.Conflict
                    ? "Insufficient stock."
                    : "Book not found.";
                _logger.LogWarning("Order {OrderId} rejected for book {BookId}: {Reason}", orderId, id, error);
                return StatusCode((int)updateResponse.StatusCode, new { orderId, error });
            }

            if (!updateResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("Order {OrderId} is pending: Catalog returned HTTP {StatusCode} for the stock update of book {BookId}",
                    orderId, (int)updateResponse.StatusCode, id);
                return StatusCode(502, new
                {
                    orderId,
                    status = "Pending",
                    error = "Catalog update could not be confirmed."
                });
            }

            if (!await SaveStatusAsync(order, "Completed"))
                return StatusReplicationUnavailable(orderId);

            _logger.LogInformation("bought book {BookName}", book.Title);

            return Ok(new
            {
                orderId,
                bookId = id,
                title = book.Title,
                price = book.Price,
                status = "Completed"
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // The update may already have committed. Leave the order pending for investigation.
            _logger.LogWarning("Order {OrderId} is pending: stock update for book {BookId} could not be confirmed: {Error}",
                orderId, id, ex.Message);
            return StatusCode(502, new
            {
                orderId,
                status = "Pending",
                error = "Purchase result could not be confirmed."
            });
        }
        catch (SqliteException ex)
        {
            _logger.LogError(ex, "Could not save the final status for order {OrderId} for book {BookId}", orderId, id);
            throw;
        }
    }

    private async Task<bool> SaveStatusAsync(OrderRecord order, string status)
    {
        await _database.SetStatusAsync(order.Id, status);
        _logger.LogInformation("Saved order {OrderId} status {Status}", order.Id, status);
        return await _replication.ReplicateAsync(order with { Status = status });
    }

    private ObjectResult StatusReplicationUnavailable(long orderId) =>
        StatusCode(503, new { orderId, error = "Order status replication could not be confirmed." });
}
