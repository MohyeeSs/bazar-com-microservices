using System.Net;

namespace CatalogService.Caching;

public sealed class FrontendInvalidationClient(
    IHttpClientFactory clients,
    ILogger<FrontendInvalidationClient> logger)
{
    internal async Task<bool> InvalidateAsync(int bookId, Guid operationId)
    {
        if (!await SendAsync("invalidate", bookId, operationId))
            return false;

        logger.LogInformation(
            "Cache invalidation acknowledged before SQLite update for book {BookId}, operation {OperationId}",
            bookId, operationId);
        return true;
    }

    internal async Task CompleteAsync(int bookId, Guid operationId)
    {
        await SendAsync("complete", bookId, operationId);
    }

    private async Task<bool> SendAsync(string action, int bookId, Guid operationId)
    {
        try
        {
            using var frontend = clients.CreateClient("frontend");
            using var response = await frontend.PostAsync($"internal/cache/{action}/{bookId}?operationId={operationId}", null);
            if (response.StatusCode == HttpStatusCode.NoContent)
                return true;

            logger.LogWarning(
                "Cache {Action} failed for book {BookId}, operation {OperationId}: frontend returned HTTP {StatusCode}",
                action, bookId, operationId, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(
                "Cache {Action} failed for book {BookId}, operation {OperationId}: {Error}",
                action, bookId, operationId, ex.Message);
        }

        return false;
    }
}
