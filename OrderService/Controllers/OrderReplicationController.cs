using Microsoft.AspNetCore.Mvc;
using OrderService.Models;
using OrderService.Replication;

namespace OrderService.Controllers;

[ApiController]
[Route("internal/replication")]
public sealed class OrderReplicationController(OrderReplicaOptions options, OrderReplication replication) : ControllerBase
{
    [HttpPost("synchronize")]
    public async Task<IActionResult> Synchronize(CancellationToken cancellationToken) =>
        options.IsPrimary ? await replication.SynchronizeAsync(cancellationToken) : NotFound();

    [HttpPost("session")]
    public async Task<IActionResult> OpenSession(CancellationToken cancellationToken) =>
        options.IsSecondary ? await replication.OpenSessionAsync(cancellationToken) : NotFound();

    [HttpPost("snapshot/{session:guid}")]
    public async Task<IActionResult> InstallSnapshot(Guid session, [FromBody] List<OrderRecord> orders,
        CancellationToken cancellationToken) =>
        options.IsSecondary ? await replication.InstallSnapshotAsync(session, orders, cancellationToken) : NotFound();

    [HttpPost("record/{session:guid}")]
    public async Task<IActionResult> ApplyRecord(Guid session, OrderRecord order, CancellationToken cancellationToken) =>
        options.IsSecondary ? await replication.ApplyRecordAsync(session, order, cancellationToken) : NotFound();
}
