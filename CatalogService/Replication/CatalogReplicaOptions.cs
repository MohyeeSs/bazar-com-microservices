namespace CatalogService.Replication;

public enum CatalogRole
{
    Primary,
    Secondary
}

public sealed record CatalogReplicaOptions(
    bool Enabled, string ReplicaId, CatalogRole Role, Uri? PrimaryBaseUrl,
    Uri? SecondaryBaseUrl, string? DatabasePath, TimeSpan HttpTimeout)
{
    public bool IsPrimary => Enabled && Role == CatalogRole.Primary;
    public bool IsSecondary => Enabled && Role == CatalogRole.Secondary;

    public static CatalogReplicaOptions Load(IConfiguration configuration)
    {
        var section = configuration.GetSection("Replication");
        var enabled = section.GetValue<bool>("Enabled");
        var replicaId = section["ReplicaId"];
        var path = section["DatabasePath"];
        var role = section["Role"];
        var timeout = section.GetValue("HttpTimeoutSeconds", 2);

        if (timeout is < 1 or > 30)
            throw new InvalidOperationException("Replication:HttpTimeoutSeconds must be between 1 and 30.");

        if (!enabled)
            return new(false, replicaId ?? "catalog", CatalogRole.Primary, null, null, path, TimeSpan.FromSeconds(timeout));

        if (string.IsNullOrWhiteSpace(replicaId) || string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("Replication requires ReplicaId and DatabasePath.");
        if (string.Equals(path, ":memory:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Replication requires a durable SQLite database path.");
        if (!Enum.TryParse<CatalogRole>(role, true, out var parsedRole) ||
            !string.Equals(role, parsedRole.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Replication:Role must be Primary or Secondary.");

        var primary = parsedRole == CatalogRole.Secondary ? ReadUrl(section, "PrimaryBaseUrl") : null;
        var secondary = parsedRole == CatalogRole.Primary ? ReadUrl(section, "SecondaryBaseUrl") : null;
        return new(true, replicaId, parsedRole, primary, secondary, path, TimeSpan.FromSeconds(timeout));
    }

    private static Uri ReadUrl(IConfiguration section, string key)
    {
        if (!Uri.TryCreate(section[key], UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new InvalidOperationException($"Replication:{key} must be an HTTP(S) origin.");

        return uri;
    }
}
