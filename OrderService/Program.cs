
using OrderService.Data;
using OrderService.Replication;

var builder = WebApplication.CreateBuilder(args);

// The controller logs operations; suppress duplicate HTTP client traces.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.AddControllers();
builder.Services.AddOpenApi();

OrderReplicaOptions replica;
try
{
    replica = OrderReplicaOptions.Load(builder.Configuration);
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
builder.Services.AddSingleton(replica);
builder.Services.AddSingleton<OrderDatabase>();
builder.Services.AddSingleton<OrderReplication>();

builder.Services.AddHttpClient("catalog", client =>
{
    var catalogUrl = builder.Configuration[
        "CatalogService:BaseUrl"]
        ?? "http://localhost:5183/";

    client.BaseAddress = new Uri(catalogUrl);
    client.Timeout = TimeSpan.FromSeconds(5);
});

if (replica.IsPrimary)
{
    builder.Services.AddHttpClient("order-secondary", client =>
    {
        client.BaseAddress = replica.SecondaryBaseUrl;
        client.Timeout = replica.HttpTimeout;
    });
}
else if (replica.IsSecondary)
{
    builder.Services.AddHttpClient("order-primary", client =>
    {
        client.BaseAddress = replica.PrimaryBaseUrl;
        // A forwarded purchase can include two Catalog calls and two replication acknowledgments.
        client.Timeout = replica.HttpTimeout * 2 + TimeSpan.FromSeconds(12);
    });
}

var app = builder.Build();

var database = app.Services
    .GetRequiredService<OrderDatabase>();

try
{
    await database.InitializeAsync();
}
catch (InvalidOperationException ex)
{
    app.Logger.LogCritical("Order initialization failed: {Error}", ex.Message);
    return 1;
}
app.Logger.LogInformation("Order service initialized as {Role}", replica.Role);

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapControllers();

app.Run();
return 0;
