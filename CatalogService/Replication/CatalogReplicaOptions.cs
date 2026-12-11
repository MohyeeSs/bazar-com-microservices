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

        var primary = ReadUrl(section, "PrimaryBaseUrl");
        var secondary = ReadUrl(section, "SecondaryBaseUrl");
        if (primary == secondary ||
            (primary.IsLoopback && secondary.IsLoopback && primary.Port == secondary.Port))
            throw new InvalidOperationException("Primary and secondary Catalog URLs must identify distinct endpoints.");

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
