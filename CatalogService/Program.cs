
using CatalogService.Caching;
using CatalogService.Data;
using CatalogService.Replication;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.AddControllers();
builder.Services.AddOpenApi();

CatalogReplicaOptions replica;
try
{
    replica = CatalogReplicaOptions.Load(builder.Configuration);
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
builder.Services.AddSingleton(replica);
builder.Services.AddSingleton<CatalogDatabase>();
builder.Services.AddSingleton<CatalogReplication>();
builder.Services.AddSingleton<FrontendInvalidationClient>();
builder.Services.AddHttpClient("frontend", client =>
{
    var frontendUrl = builder.Configuration["FrontendService:BaseUrl"]
        ?? "http://localhost:5121/";

    client.BaseAddress = new Uri(frontendUrl);
    client.Timeout = TimeSpan.FromSeconds(2);
});

if (replica.IsPrimary)
{
    builder.Services.AddHttpClient("catalog-secondary", client =>
    {
        client.BaseAddress = replica.SecondaryBaseUrl;
        client.Timeout = replica.HttpTimeout;
    });
}
else if (replica.IsSecondary)
{
    builder.Services.AddHttpClient("catalog-primary", client =>
    {
        client.BaseAddress = replica.PrimaryBaseUrl;
        // Forwarding includes the primary's replica calls and both frontend acknowledgments.
        client.Timeout = replica.HttpTimeout * 2 + TimeSpan.FromSeconds(6);
    });
}

var app = builder.Build();

var database = app.Services.GetRequiredService<CatalogDatabase>();
try
{
    await database.InitializeAsync();
    await app.Services.GetRequiredService<CatalogReplication>().InitializeAsync();
}
catch (InvalidOperationException ex)
{
    app.Logger.LogCritical("Catalog initialization failed: {Error}", ex.Message);
    return 1;
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapControllers();

app.Run();
return 0;
