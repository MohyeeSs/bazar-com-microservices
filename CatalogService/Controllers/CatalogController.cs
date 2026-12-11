
using CatalogService.Data;
using CatalogService.Caching;
using CatalogService.Models;
using CatalogService.Replication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace CatalogService.Controllers;

// Catalog owns book metadata, prices, and inventory.
[ApiController]
[Route("")]
public class CatalogController : ControllerBase
{
    private readonly CatalogDatabase _database;
    private readonly FrontendInvalidationClient _invalidation;
    private readonly CatalogReplicaOptions _replica;
    private readonly CatalogReplication _replication;
    private readonly ILogger<CatalogController> _logger;

    public CatalogController(CatalogDatabase database, FrontendInvalidationClient invalidation,
        CatalogReplicaOptions replica, CatalogReplication replication,
        ILogger<CatalogController> logger)
    {
        _database = database;
        _invalidation = invalidation;
        _replica = replica;
        _replication = replication;
        _logger = logger;
    }

    [HttpGet("search/{topic}")]
    public Task<IActionResult> Search(string topic) => ReadAsync(() => SearchLocalAsync(topic));

    private async Task<IActionResult> SearchLocalAsync(string topic)
    {
        _logger.LogInformation("Searching for books on {Topic}", topic);

        await using var connection = _database.CreateConnection();

        await connection.OpenAsync();

        var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Title
            FROM Books
            WHERE Topic = $topic COLLATE NOCASE
            ORDER BY Id;
            """;

        command.Parameters.AddWithValue("$topic", topic);

        var items = new List<SearchResult>();

        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            items.Add(new SearchResult(reader.GetInt32(0), reader.GetString(1)));
        }

        _logger.LogInformation("Search for {Topic} matched {Count} books: [{Books}]",
            topic, items.Count, string.Join(", ", items.Select(book => $"{book.Id}: {book.Title}")));
        return Ok(items);
    }

    [HttpGet("info/{id:int}")]
    public Task<IActionResult> GetInfo(int id) => ReadAsync(() => GetLocalInfoAsync(id));

    private async Task<IActionResult> GetLocalInfoAsync(int id)
    {
        _logger.LogInformation("Reading information for book {BookId}", id);

        await using var connection = _database.CreateConnection();

        await connection.OpenAsync();

        var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Title, Quantity, Price
            FROM Books
            WHERE Id = $id;
            """;

        command.Parameters.AddWithValue("$id", id);

        await using var reader = await command.ExecuteReaderAsync();

        if (!await reader.ReadAsync())
        {
            _logger.LogWarning("Book {BookId} was not found", id);
            return NotFound(new
            {
                error = "Book not found."
            });
        }

        return Ok(ReadBookDetails(reader));
    }

    private async Task<IActionResult> ReadAsync(Func<Task<IActionResult>> read)
    {
        var generation = _replication.ReadGeneration;
        if (generation is not null)
        {
            var result = await read();
            // A prepare or bootstrap can overlap a SQLite read without holding a lock during HTTP.
            if (ReferenceEquals(generation, _replication.ReadGeneration))
                return result;
        }

        _logger.LogWarning("Catalog {ReplicaId} blocked a read during replication or pending synchronization", _replica.ReplicaId);
        return CatalogReplication.Unavailable("Catalog replica is not ready to serve reads.");
    }

    [HttpPut("update/{id:int}")]
    public async Task<IActionResult> Update([FromRoute] int id, [FromBody] UpdateBookRequest request)
    {
        if (request.Price is null && request.QuantityChange is null)
        {
            return BadRequest(new
            {
                error = "At least one field must be provided."
            });
        }

        if (request.Price.HasValue && (!double.IsFinite(request.Price.Value) || request.Price.Value < 0))
        {
            return BadRequest(new
            {
                error = "Price must be a valid non-negative number."
            });
        }

        if (_replica.IsSecondary)
            return await _replication.ForwardUpdateAsync(id, request);
        if (_replica.IsPrimary)
            return await _replication.WriteAsync(id, () => ApplyReplicatedUpdateAsync(id, request), HttpContext.RequestAborted);

        return await UpdateStandaloneAsync(id, request);
    }

    [HttpPut("internal/replication/update/{id:int}")]
    public async Task<IActionResult> ForwardedUpdate(int id, UpdateBookRequest request) =>
        _replica.IsPrimary ? await Update(id, request)
            : CatalogReplication.Unavailable("Forwarded update did not reach the primary Catalog replica.");

    private async Task<(IActionResult Result, BookState? Book)> ApplyReplicatedUpdateAsync(int id, UpdateBookRequest request)
    {
        await using var connection = _database.CreateConnection();
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        var result = await ApplyUpdateAsync(id, request, connection, transaction);
        var book = (result as OkObjectResult)?.Value as BookDetails;
        return (result, book is null ? null : new BookState(id, book.Quantity, book.Price));
    }

    private async Task<IActionResult> UpdateStandaloneAsync(int id, UpdateBookRequest request)
    {
        // Obtain the frontend acknowledgment before opening a SQLite write transaction.
        var operationId = Guid.NewGuid();
        if (!await _invalidation.InvalidateAsync(id, operationId))
            return StatusCode(503, new { error = "Cache invalidation could not be confirmed." });

        var outcomeKnown = true; // No book change has been attempted yet.
        try
        {
            await using var connection = _database.CreateConnection();
            await connection.OpenAsync();
            await using var transaction = connection.BeginTransaction();
            outcomeKnown = false;

            try
            {
                var result = await ApplyUpdateAsync(id, request, connection, transaction);
                outcomeKnown = true;
                return result;
            }
            catch
            {
                try
                {
                    await transaction.RollbackAsync();
                    outcomeKnown = true;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not confirm rollback for book {BookId}, operation {OperationId}",
                        id, operationId);
                }

                throw;
            }
        }
        finally
        {
            if (outcomeKnown)
                await _invalidation.CompleteAsync(id, operationId);
            else
                _logger.LogError("Cache invalidation left active for book {BookId}, operation {OperationId}: SQLite outcome unknown",
                    id, operationId);
        }
    }

    private async Task<IActionResult> ApplyUpdateAsync(int id, UpdateBookRequest request,
        SqliteConnection connection, SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;

        // SQLite serializes writers. Check and change stock in one statement so concurrent
        // buyers cannot both claim the last copy. RETURNING reads the row written by this update.
        command.CommandText = """
            UPDATE Books
            SET
                Price = COALESCE($price, Price),
                Quantity = Quantity + COALESCE($quantityChange, 0)
            WHERE
                Id = $id
                AND Quantity + COALESCE($quantityChange, 0) >= 0
            RETURNING Title, Quantity, Price;
            """;

        command.Parameters.AddWithValue(
            "$price",
            request.Price.HasValue
                ? request.Price.Value
                : DBNull.Value
        );

        command.Parameters.AddWithValue(
            "$quantityChange",
            request.QuantityChange.HasValue
                ? request.QuantityChange.Value
                : DBNull.Value
        );

        command.Parameters.AddWithValue("$id", id);

        BookDetails? updatedBook = null;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync())
                updatedBook = ReadBookDetails(reader);
        }

        if (updatedBook is null)
        {
            var existsCommand = connection.CreateCommand();
            existsCommand.Transaction = transaction;

            existsCommand.CommandText = """
                SELECT EXISTS(
                    SELECT 1 FROM Books WHERE Id = $id
                );
                """;

            existsCommand.Parameters.AddWithValue("$id", id);

            var exists = Convert.ToInt32(
                await existsCommand.ExecuteScalarAsync()
            );
            await transaction.RollbackAsync();

            if (exists == 0)
            {
                _logger.LogWarning("Cannot update book {BookId}: book not found", id);
                return NotFound(new
                {
                    error = "Book not found."
                });
            }

            _logger.LogWarning("Cannot change inventory for book {BookId} by {QuantityChange}: insufficient stock",
                id, request.QuantityChange);
            return Conflict(new
            {
                error = "Insufficient stock."
            });
        }

        // Finish the RETURNING reader before committing so SQLite can wait for active readers.
        await transaction.CommitAsync();

        if (request.Price.HasValue)
        {
            _logger.LogInformation("Updated price for book {BookId} to {Price}", id, updatedBook.Price);
        }

        if (request.QuantityChange.HasValue)
        {
            _logger.LogInformation("Changed inventory for book {BookId} by {QuantityChange}; new quantity {Quantity}",
                id, request.QuantityChange.Value, updatedBook.Quantity);
        }

        return Ok(updatedBook);
    }

    private static BookDetails ReadBookDetails(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetInt64(1), reader.GetDouble(2));

    private sealed record SearchResult(int Id, string Title);
    private sealed record BookDetails(string Title, long Quantity, double Price);
}
