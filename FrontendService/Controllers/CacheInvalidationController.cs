using FrontendService.Caching;
using Microsoft.AspNetCore.Mvc;

namespace FrontendService.Controllers;

// Catalog pushes invalidation before a database write and releases it after the outcome is known.
[ApiController]
[Route("internal/cache")]
public sealed class CacheInvalidationController(CatalogReadCache cache) : ControllerBase
{
    [HttpPost("invalidate/{id:int}")]
    public IActionResult Invalidate(int id, [FromQuery] Guid operationId)
    {
        if (operationId == Guid.Empty)
            return BadRequest(new { error = "A non-empty operationId is required." });

        cache.Invalidate(id, operationId);
        return NoContent();
    }

    [HttpPost("complete/{id:int}")]
    public IActionResult Complete(int id, [FromQuery] Guid operationId)
    {
        if (operationId == Guid.Empty)
            return BadRequest(new { error = "A non-empty operationId is required." });

        cache.Complete(id, operationId);
        return NoContent();
    }
}
