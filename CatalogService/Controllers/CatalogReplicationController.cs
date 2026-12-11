using CatalogService.Replication;
using Microsoft.AspNetCore.Mvc;

namespace CatalogService.Controllers;

[ApiController]
[Route("internal/replication")]
public sealed class CatalogReplicationController(CatalogReplicaOptions options, CatalogReplication replication) : ControllerBase
{
    [HttpPost("synchronize")]
    public async Task<IActionResult> Synchronize(CancellationToken cancellationToken) =>
        options.IsPrimary ? await replication.SynchronizeAsync(cancellationToken) : NotFound();

    [HttpPost("session")]
    public async Task<IActionResult> OpenSession(CancellationToken cancellationToken) =>
        options.IsSecondary ? Ok(await replication.OpenSessionAsync(cancellationToken)) : NotFound();

    [HttpPost("snapshot/{session:guid}")]
    public async Task<IActionResult> InstallSnapshot(Guid session, [FromBody] List<CatalogRow> books,
        CancellationToken cancellationToken) =>
        options.IsSecondary ? await replication.InstallSnapshotAsync(session, books, cancellationToken) : NotFound();

    [HttpPost("prepare")]
    public async Task<IActionResult> Prepare(WriteAttempt attempt, CancellationToken cancellationToken) =>
        options.IsSecondary ? await replication.PrepareAsync(attempt, cancellationToken) : NotFound();

    [HttpPost("finish")]
    public async Task<IActionResult> Finish(WriteCompletion completion, CancellationToken cancellationToken) =>
        options.IsSecondary ? await replication.FinishAsync(completion, cancellationToken) : NotFound();
}
