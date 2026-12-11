using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace FrontendService.Caching;

// Frontend owns cached Catalog responses and the write barrier that protects them.
public sealed class CatalogReadCache(
    IMemoryCache cache,
    IConfiguration configuration,
    ILogger<CatalogReadCache> logger)
{
    private readonly bool _enabled = configuration.GetValue("Cache:Enabled", true);
    private readonly object _gate = new();
    private readonly HashSet<(int BookId, Guid OperationId)> _activeWrites = [];
    private CancellationTokenSource _generation = new();

    internal sealed record Response(int StatusCode, string Content, string ContentType);

    internal static string BookKey(int id) => $"info:{id}";

    internal static string SearchKey(string topic) =>
        // SQLite NOCASE folds ASCII letters and preserves spaces and non-ASCII characters.
        "search:" + string.Create(topic.Length, topic, static (key, original) =>
        {
            for (var i = 0; i < original.Length; i++)
                key[i] = char.IsAsciiLetterUpper(original[i]) ? char.ToLowerInvariant(original[i]) : original[i];
        });

    internal bool TryStartRead(string key, out CancellationToken generation, out Response? response)
    {
        lock (_gate)
        {
            generation = _generation.Token;
            response = null;
            if (_activeWrites.Count != 0)
            {
                logger.LogInformation("Cache repopulation prevented for {CacheKey}: write in progress", key);
                return false;
            }

            if (!_enabled)
                logger.LogInformation("Cache disabled; bypassing {CacheKey}", key);
            else if (cache.TryGetValue(key, out response))
                logger.LogInformation("Cache HIT for {CacheKey}", key);
            else
                logger.LogInformation("Cache MISS for {CacheKey}", key);

            return true;
        }
    }

    internal bool TryFinishRead(string key, CancellationToken generation, Response response)
    {
        // The Catalog HTTP request runs outside the lock. Recheck its generation before using its result.
        lock (_gate)
        {
            if (_activeWrites.Count != 0 || generation != _generation.Token)
            {
                logger.LogInformation("Cache repopulation prevented for {CacheKey}: read overlapped invalidation", key);
                return false;
            }

            if (_enabled && response.StatusCode is >= 200 and < 300)
            {
                cache.Set(key, response, new MemoryCacheEntryOptions()
                    .SetAbsoluteExpiration(TimeSpan.FromMinutes(5))
                    .AddExpirationToken(new CancellationChangeToken(generation)));
                logger.LogInformation("Cache entry stored for {CacheKey}", key);
            }

            return true;
        }
    }

    internal void Invalidate(int bookId, Guid operationId)
    {
        lock (_gate)
        {
            // Conservatively expire all information and search entries when the first write starts.
            if (_activeWrites.Add((bookId, operationId)) && _activeWrites.Count == 1)
            {
                var previous = _generation;
                _generation = new CancellationTokenSource();
                previous.Cancel();
                previous.Dispose();
            }

            logger.LogInformation("Cache invalidation received for book {BookId}, operation {OperationId}",
                bookId, operationId);
        }
    }

    internal void Complete(int bookId, Guid operationId)
    {
        lock (_gate)
        {
            if (_activeWrites.Remove((bookId, operationId)))
            {
                logger.LogInformation(
                    "Cache invalidation completed for book {BookId}, operation {OperationId}; {ActiveWrites} writes still active",
                    bookId, operationId, _activeWrites.Count);
            }
        }
    }
}
