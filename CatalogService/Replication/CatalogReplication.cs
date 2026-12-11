using System.Net;
using System.Text.Json;
using CatalogService.Caching;
using CatalogService.Data;
using CatalogService.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace CatalogService.Replication;

public sealed partial class CatalogReplication(
    CatalogReplicaOptions options, CatalogDatabase database, FrontendInvalidationClient invalidation,
    IHttpClientFactory clients, ILogger<CatalogReplication> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private object? _readGeneration = options.IsSecondary ? null : new object();
    private PendingWrite? _pending;
    private Guid _primarySession;
    private long _sequence;

    internal async Task InitializeAsync()
    {
        if (options.IsPrimary)
        {
            _pending = await database.ReadPendingWriteAsync();
            if (_pending is not null)
                SetReadable(false);
        }

        logger.LogInformation("Catalog {ReplicaId} initialized as {Role}; pending operation {OperationId}",
            options.ReplicaId, options.Enabled ? options.Role.ToString() : "Standalone", _pending?.OperationId);
    }

    internal object? ReadGeneration => Volatile.Read(ref _readGeneration);

    private void SetReadable(bool readable) =>
        Volatile.Write(ref _readGeneration, readable ? new object() : null);

    internal async Task<IActionResult> ForwardUpdateAsync(int id, UpdateBookRequest update)
    {
        logger.LogInformation("Secondary {ReplicaId} forwarding update for book {BookId} to the primary",
            options.ReplicaId, id);
        try
        {
            using var client = clients.CreateClient("catalog-primary");
            // The primary-only route also prevents loops when a hostname resolves back to this secondary.
            using var response = await client.PutAsJsonAsync($"internal/replication/update/{id}", update);
            return new ContentResult
            {
                StatusCode = (int)response.StatusCode,
                ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json",
                Content = await response.Content.ReadAsStringAsync()
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning("Forwarded Catalog update for book {BookId} could not be confirmed: {Error}", id, ex.Message);
            return Unavailable("Primary update outcome could not be confirmed.");
        }
    }

    internal async Task<IActionResult> WriteAsync(int id, Func<Task<(IActionResult Result, BookState? Book)>> update,
        CancellationToken cancellationToken)
    {
        // Serialize the entire primary workflow, including acknowledgment from both downstream services.
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_pending is not null || _primarySession == Guid.Empty)
            {
                logger.LogWarning("Primary {ReplicaId} blocked a write pending Catalog synchronization", options.ReplicaId);
                return Unavailable("Catalog replicas require synchronization. No book change was attempted.");
            }

            logger.LogInformation("Primary {ReplicaId} received update for book {BookId}", options.ReplicaId, id);
            var pending = new PendingWrite(id, Guid.NewGuid());
            if (!await BeginAsync(pending))
                return Unavailable("Cache invalidation could not be confirmed.");

            var attempt = new WriteAttempt(_primarySession, ++_sequence, pending.OperationId);
            if (!await SendSecondaryAsync("prepare", attempt))
                return Unavailable("Secondary preparation could not be confirmed. No book change was attempted.");

            var (result, book) = await update();
            if (!await SendSecondaryAsync("finish", new WriteCompletion(attempt, book)))
                return Unavailable(book is null
                    ? "No book change was committed. Secondary completion could not be confirmed."
                    : "Primary committed the book change, but secondary replication could not be confirmed.");

            if (!await EndAsync(pending))
                return Unavailable("Catalog outcome is known, but cache invalidation completion could not be confirmed.");

            return result;
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            logger.LogError(ex, "Primary {ReplicaId} could not establish the outcome of Catalog operation {OperationId}",
                options.ReplicaId, _pending?.OperationId);
            return Unavailable("Catalog update outcome could not be confirmed. Synchronize before retrying.");
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<IActionResult> SynchronizeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _primarySession = Guid.Empty;
            logger.LogInformation("Primary {ReplicaId} starting authoritative Catalog synchronization", options.ReplicaId);
            // Reassert the durable token after a restart. Book ID zero represents a whole-catalog bootstrap.
            var pending = _pending ?? new PendingWrite(0, Guid.NewGuid());
            if (!await BeginAsync(pending))
                return Unavailable("Cache invalidation could not be confirmed.");

            using var client = clients.CreateClient("catalog-secondary");
            using var sessionResponse = await client.PostAsync("internal/replication/session", null);
            if (sessionResponse.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning("Secondary session request failed with HTTP {StatusCode}", (int)sessionResponse.StatusCode);
                return Unavailable("Secondary synchronization session could not be opened.");
            }

            var session = await sessionResponse.Content.ReadFromJsonAsync<Guid>();
            if (session == Guid.Empty)
                return Unavailable("Secondary did not provide a synchronization session.");

            var books = await database.ReadSnapshotAsync();
            if (!await SendSecondaryAsync($"snapshot/{session}", books))
                return Unavailable("Secondary snapshot application could not be confirmed.");

            if (!await EndAsync(pending))
                return Unavailable("Catalog snapshot applied, but cache invalidation completion could not be confirmed.");

            _primarySession = session;
            _sequence = 0;
            logger.LogInformation("Primary {ReplicaId} completed synchronization of {Count} books", options.ReplicaId, books.Count);
            return new NoContentResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
            or SqliteException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Catalog synchronization failed for primary {ReplicaId}", options.ReplicaId);
            return Unavailable("Catalog synchronization could not be confirmed.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> BeginAsync(PendingWrite pending)
    {
        if (!await invalidation.InvalidateAsync(pending.BookId, pending.OperationId))
            return false;

        // Persist the frontend token before either replica can change data.
        SetReadable(false);
        _pending = pending;
        await database.RecordPendingWriteAsync(pending);
        return true;
    }

    private async Task<bool> EndAsync(PendingWrite pending)
    {
        if (!await invalidation.CompleteAsync(pending.BookId, pending.OperationId))
            return false;

        await database.ClearPendingWriteAsync();
        _pending = null;
        SetReadable(true);
        return true;
    }

    private async Task<bool> SendSecondaryAsync<T>(string action, T message)
    {
        try
        {
            using var client = clients.CreateClient("catalog-secondary");
            logger.LogInformation("Primary {ReplicaId} sending replication request {Action}", options.ReplicaId, action);
            using var response = await client.PostAsJsonAsync($"internal/replication/{action}", message);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                logger.LogInformation("Secondary acknowledged replication request {Action}", action);
                return true;
            }

            logger.LogWarning("Replication request {Action} failed with HTTP {StatusCode}", action, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning("Replication request {Action} could not be confirmed: {Error}", action, ex.Message);
        }

        return false;
    }

    internal static ObjectResult Unavailable(string error) => new(new { error }) { StatusCode = 503 };
}
