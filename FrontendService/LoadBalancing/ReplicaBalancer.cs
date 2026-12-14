using System.Net;

namespace FrontendService.LoadBalancing;

// Per-request round-robin over the replicas of one backend tier (Catalog or Order).
// The frontend is the only load balancer: backend replicas do not know about each other's clients.
public sealed class ReplicaBalancer
{
    private readonly string _name;
    private readonly Uri[] _replicas;
    private readonly ILogger _logger;
    private int _next = -1;

    public ReplicaBalancer(string name, IEnumerable<Uri> replicas, ILogger logger)
    {
        _name = name;
        _logger = logger;
        _replicas = replicas.Select(NormalizeOrigin).ToArray();
        if (_replicas.Length == 0)
            throw new InvalidOperationException($"{name} needs at least one replica URL.");
    }

    public int Count => _replicas.Length;

    // Reads "<section>:BaseUrls" (comma separated, used for replicas) and falls back to "<section>:BaseUrl".
    public static ReplicaBalancer Load(IConfiguration configuration, string section, string defaultUrl, ILogger logger)
    {
        var list = configuration[$"{section}:BaseUrls"];
        var urls = string.IsNullOrWhiteSpace(list)
            ? [configuration[$"{section}:BaseUrl"] ?? defaultUrl]
            : list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return new ReplicaBalancer(section, urls.Select(u => new Uri(u, UriKind.Absolute)), logger);
    }

    // Sends one request. Replicas are tried in round-robin order starting from the next one.
    // Only a failure to REACH the replica (refused connection, or a stopped container whose name no longer resolves) moves on to the next replica: the request never reached a server,
    // so retrying cannot repeat a purchase or an update. Timeouts and HTTP responses are returned as-is.
    public async Task<HttpResponseMessage> SendAsync(
        HttpClient client, Func<Uri, HttpRequestMessage> build, CancellationToken cancellationToken = default)
    {
        var start = (int)((uint)Interlocked.Increment(ref _next) % (uint)_replicas.Length);

        for (var attempt = 0; ; attempt++)
        {
            var replica = _replicas[(start + attempt) % _replicas.Length];
            using var request = build(replica);
            try
            {
                var response = await client.SendAsync(request, cancellationToken);
                _logger.LogInformation("{Tier} replica {Replica} handled {Method} {Path}",
                    _name, replica, request.Method, request.RequestUri!.PathAndQuery);
                return response;
            }
            catch (HttpRequestException ex) when (
                ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError && attempt + 1 < _replicas.Length)
            {
                _logger.LogWarning("{Tier} replica {Replica} refused the connection; trying the next replica", _name, replica);
            }
        }
    }

    // Every replica URL ends with "/" so a relative request path resolves against it.
    private static Uri NormalizeOrigin(Uri uri) =>
        uri.AbsolutePath.EndsWith('/') ? uri : new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
}
