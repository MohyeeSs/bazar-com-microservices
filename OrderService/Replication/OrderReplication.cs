using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using OrderService.Data;
using OrderService.Models;

namespace OrderService.Replication;

public sealed class OrderReplication(
    OrderReplicaOptions options, OrderDatabase database,
    IHttpClientFactory clients, ILogger<OrderReplication> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Guid _session;
    private bool _snapshotApplied;

    internal Task<IActionResult> PurchaseAsync(Func<Task<IActionResult>> purchase, CancellationToken cancellationToken) =>
        SerializedAsync(async () =>
        {
            if (_session != Guid.Empty)
                return await purchase();

            logger.LogWarning("Primary Order replica blocked a purchase until synchronization");
            return Unavailable("Order replicas require synchronization. No stock change was requested.");
        }, cancellationToken);

    internal async Task<IActionResult> ForwardAsync(int id, CancellationToken cancellationToken)
    {
        logger.LogInformation("Secondary Order replica forwarding purchase for book {BookId}", id);
        try
        {
            using var client = clients.CreateClient("order-primary");
            using var response = await client.PostAsync($"internal/replication/purchase/{id}", null, cancellationToken);
            return new ContentResult
            {
                StatusCode = (int)response.StatusCode,
                ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json",
                Content = await response.Content.ReadAsStringAsync(cancellationToken)
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning("Forwarded purchase for book {BookId} could not be confirmed: {Error}", id, ex.Message);
            return Unavailable("Primary purchase outcome could not be confirmed.");
        }
    }

    // Called from the serialized primary purchase after a local insert or status change.
    internal async Task<bool> ReplicateAsync(OrderRecord order)
    {
        if (!options.Enabled)
            return true;

        var operation = $"replicating order {order.Id} as {order.Status}";
        if (await SendAsync($"record/{_session}", order, operation))
            return true;

        // A fresh authoritative snapshot is required before accepting any more purchases.
        _session = Guid.Empty;
        return false;
    }

    internal Task<IActionResult> SynchronizeAsync(CancellationToken cancellationToken) =>
        SerializedAsync(async () =>
        {
            _session = Guid.Empty;
            try
            {
                using var client = clients.CreateClient("order-secondary");
                using var response = await client.PostAsync("internal/replication/session", null);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    logger.LogWarning("Order secondary session request returned HTTP {StatusCode}", (int)response.StatusCode);
                    return Unavailable("Order secondary did not open a synchronization session.");
                }

                var session = await response.Content.ReadFromJsonAsync<Guid>();
                var orders = await database.ReadSnapshotAsync();
                if (session == Guid.Empty || !await SendAsync($"snapshot/{session}", orders, "replicating the Order snapshot"))
                    return Unavailable("Order snapshot replication could not be confirmed.");

                _session = session;
                logger.LogInformation("Order replicas synchronized {Count} orders", orders.Count);
                return new NoContentResult();
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                logger.LogWarning("Order snapshot synchronization failed: {Error}", ex.Message);
                return Unavailable("Order snapshot replication could not be confirmed.");
            }
        }, cancellationToken);

    internal Task<IActionResult> OpenSessionAsync(CancellationToken cancellationToken) =>
        SerializedAsync(() =>
        {
            // A new session fences messages from a previous synchronization or process lifetime.
            _session = Guid.NewGuid();
            _snapshotApplied = false;
            return Task.FromResult<IActionResult>(new OkObjectResult(_session));
        }, cancellationToken);

    internal Task<IActionResult> InstallSnapshotAsync(Guid session, IReadOnlyList<OrderRecord> orders,
        CancellationToken cancellationToken) => SerializedAsync(async () =>
    {
        if (session == Guid.Empty || session != _session)
            return Conflict("Order snapshot session is outdated.");

        if (!_snapshotApplied)
        {
            await database.ApplySnapshotAsync(orders);
            _snapshotApplied = true;
            logger.LogInformation("Secondary installed the authoritative snapshot of {Count} orders", orders.Count);
        }
        return new NoContentResult();
    }, cancellationToken);

    internal Task<IActionResult> ApplyRecordAsync(Guid session, OrderRecord order, CancellationToken cancellationToken) =>
        SerializedAsync(async () =>
        {
            if (!_snapshotApplied || session != _session)
                return Conflict("Order secondary is not synchronized for this session.");
            if (!await database.ApplyRecordAsync(order))
                return Conflict("Replicated order conflicts with the secondary history.");

            logger.LogInformation("Secondary acknowledged order {OrderId} record with status {Status}", order.Id, order.Status);
            return new NoContentResult();
        }, cancellationToken);

    private async Task<bool> SendAsync<T>(string path, T payload, string operation)
    {
        try
        {
            using var client = clients.CreateClient("order-secondary");
            using var response = await client.PostAsJsonAsync($"internal/replication/{path}", payload);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                logger.LogInformation("Order secondary acknowledged {Operation}", operation);
                return true;
            }

            logger.LogWarning("Order secondary returned HTTP {StatusCode} while {Operation}", (int)response.StatusCode, operation);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning("Order replication failed while {Operation}: {Error}", operation, ex.Message);
        }
        return false;
    }

    private async Task<IActionResult> SerializedAsync(Func<Task<IActionResult>> action, CancellationToken cancellationToken)
    {
        // The primary holds this gate across purchase and replication, and across snapshot recovery.
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            _session = Guid.Empty;
            _snapshotApplied = false;
            logger.LogError(ex, "{Role} Order replica could not finish database work", options.Role);
            return Unavailable("Order database outcome could not be confirmed. Synchronize before retrying.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static ConflictObjectResult Conflict(string error) => new(new { error });

    internal static ObjectResult Unavailable(string error) => new(new { error }) { StatusCode = 503 };
}
