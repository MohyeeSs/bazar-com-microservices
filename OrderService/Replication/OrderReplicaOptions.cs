namespace OrderService.Replication;

public sealed record OrderReplicaOptions(
    bool Enabled, string Role, Uri? PrimaryBaseUrl, Uri? SecondaryBaseUrl,
    string? DatabasePath, TimeSpan HttpTimeout)
{
    public bool IsPrimary => Enabled && Role == "Primary";
    public bool IsSecondary => Enabled && Role == "Secondary";

    public static OrderReplicaOptions Load(IConfiguration configuration)
    {
        var section = configuration.GetSection("Replication");
        var enabled = section.GetValue<bool>("Enabled");
        var path = section["DatabasePath"];
        var timeout = section.GetValue("HttpTimeoutSeconds", 2);
        if (timeout is < 1 or > 30)
            throw new InvalidOperationException("Replication:HttpTimeoutSeconds must be between 1 and 30.");

        if (!enabled)
            return new(false, "Standalone", null, null, path, TimeSpan.FromSeconds(timeout));

        var role = section["Role"]?.ToLowerInvariant() switch
        {
            "primary" => "Primary",
            "secondary" => "Secondary",
            _ => throw new InvalidOperationException("Replication:Role must be Primary or Secondary.")
        };
        if (string.IsNullOrWhiteSpace(path) || string.Equals(path, ":memory:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Order replication requires a durable Replication:DatabasePath.");

        var primary = role == "Secondary" ? ReadUrl(section, "PrimaryBaseUrl") : null;
        var secondary = role == "Primary" ? ReadUrl(section, "SecondaryBaseUrl") : null;
        return new(true, role, primary, secondary, path, TimeSpan.FromSeconds(timeout));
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
