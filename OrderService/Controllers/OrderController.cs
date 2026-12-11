
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using OrderService.Data;
using OrderService.Models;

namespace OrderService.Controllers;

// Order coordinates purchases over HTTP and owns the order history.
[ApiController]
[Route("")]
public class OrderController : ControllerBase
{
    private readonly IHttpClientFactory _clients;
    private readonly OrderDatabase _database;
    private readonly ILogger<OrderController> _logger;

    public OrderController(IHttpClientFactory clients, OrderDatabase database, ILogger<OrderController> logger)
    {
        _clients = clients;
        _database = database;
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

        var catalog = _clients.CreateClient("catalog");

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

        // Persist a pending order before asking Catalog to change its independent database.
        long orderId = await _database.CreatePendingAsync(
            id, book.Title, book.Price);

        try
        {
            _logger.LogInformation("Requesting stock decrement for book {BookId} from Catalog for order {OrderId}",
                id, orderId);
            using var updateResponse = await catalog.PutAsJsonAsync(
                $"update/{id}",
                new { quantityChange = -1 });

            if (updateResponse.StatusCode == HttpStatusCode.Conflict)
            {
                await _database.SetStatusAsync(orderId, "Rejected");
                _logger.LogWarning("Order {OrderId} rejected: insufficient stock for book {BookId}", orderId, id);

                return Conflict(new
                {
                    orderId,
                    error = "Insufficient stock."
                });
            }

            if (updateResponse.StatusCode == HttpStatusCode.NotFound)
            {
                await _database.SetStatusAsync(orderId, "Rejected");
                _logger.LogWarning("Order {OrderId} rejected: Catalog could not update missing book {BookId}", orderId, id);

                return NotFound(new
                {
                    orderId,
                    error = "Book not found."
                });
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

            await _database.SetStatusAsync(orderId, "Completed");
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
}
