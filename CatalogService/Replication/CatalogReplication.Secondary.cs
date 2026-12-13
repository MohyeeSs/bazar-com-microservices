using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace CatalogService.Replication;

public sealed partial class CatalogReplication
{
    private bool _snapshotApplied;
    private WriteAttempt? _prepared;
    private WriteCompletion? _lastCompletion;

    internal Task<IActionResult> OpenSessionAsync(CancellationToken cancellationToken) => ReceiveAsync(() =>
    {
        // A new session fences delayed messages and keeps reads closed until a snapshot arrives.
        SetReadable(false);
        _session = Guid.NewGuid();
        _snapshotApplied = false;
        _prepared = null;
        _lastCompletion = null;
        return Task.FromResult<IActionResult>(new OkObjectResult(_session));
    }, cancellationToken);

    internal Task<IActionResult> InstallSnapshotAsync(Guid session, IReadOnlyList<CatalogRow> books,
        CancellationToken cancellationToken) => ReceiveAsync(async () =>
    {
        if (session == Guid.Empty || session != _session)
            return Conflict("Snapshot session is outdated.");
        if (_snapshotApplied)
        {
            logger.LogInformation("Secondary ignored duplicate snapshot for session {SessionId}", session);
            return new NoContentResult();
        }

        await database.ApplySnapshotAsync(books);
        _snapshotApplied = true;
        SetReadable(true);
        logger.LogInformation("Secondary {ReplicaId} applied the authoritative snapshot of {Count} books",
            options.ReplicaId, books.Count);
        return new NoContentResult();
    }, cancellationToken);

    internal Task<IActionResult> PrepareAsync(WriteAttempt attempt, CancellationToken cancellationToken) =>
        ReceiveAsync(() => Task.FromResult(Prepare(attempt)), cancellationToken);

    private IActionResult Prepare(WriteAttempt attempt)
    {
        if (!IsCurrentSession(attempt))
            return Conflict("Secondary session is not synchronized.");
        if (_prepared == attempt)
            return new NoContentResult();
        if (_prepared is not null || attempt.Sequence != (_lastCompletion?.Attempt.Sequence ?? 0) + 1)
            return Conflict("Write sequence does not match the next secondary operation.");

        SetReadable(false);
        _prepared = attempt;
        logger.LogInformation("Secondary {ReplicaId} blocked reads for sequence {Sequence}", options.ReplicaId, attempt.Sequence);
        return new NoContentResult();
    }

    internal Task<IActionResult> FinishAsync(WriteCompletion completion, CancellationToken cancellationToken) =>
        ReceiveAsync(async () =>
        {
            var attempt = completion.Attempt;
            if (!IsCurrentSession(attempt))
                return Conflict("Secondary session is not synchronized.");

            // The session and sequence identify one write. An exact replay does not write again.
            if (_lastCompletion == completion)
            {
                logger.LogInformation("Secondary ignored duplicate completion for sequence {Sequence}", attempt.Sequence);
                return new NoContentResult();
            }
            if (_prepared != attempt)
                return Conflict("Completion does not match the prepared secondary operation.");

            if (completion.Book is { } book)
            {
                await database.ApplyBookStateAsync(book);
                logger.LogInformation("Secondary {ReplicaId} applied book {BookId} with stock {Quantity}, price {Price}, sequence {Sequence}",
                    options.ReplicaId, book.Id, book.Quantity, book.Price, attempt.Sequence);
            }

            _lastCompletion = completion;
            _prepared = null;
            SetReadable(true);
            return new NoContentResult();
        }, cancellationToken);

    private bool IsCurrentSession(WriteAttempt attempt) =>
        _snapshotApplied && attempt.SessionId == _session;

    private async Task<IActionResult> ReceiveAsync(Func<Task<IActionResult>> receive, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await receive();
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Secondary {ReplicaId} could not apply replication", options.ReplicaId);
            return Unavailable("Secondary could not apply the Catalog replication request.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private ConflictObjectResult Conflict(string error)
    {
        logger.LogWarning("Secondary {ReplicaId} ignored outdated or conflicting replication: {Reason}", options.ReplicaId, error);
        return new(new { error });
    }

}
