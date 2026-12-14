using FrontendService.Caching;
using FrontendService.LoadBalancing;

var builder = WebApplication.CreateBuilder(args);

// The controller logs operations; suppress duplicate HTTP client traces.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddSingleton<CatalogReadCache>();

// Catalog and Order are each replicated. "<Service>:BaseUrls" lists the replicas (comma separated);
// a single "<Service>:BaseUrl" still works for the one-instance Lab 1 setup.
using var startupLogs = LoggerFactory.Create(logging => logging.AddConsole());
var startupLogger = startupLogs.CreateLogger("LoadBalancer");
var catalogReplicas = ReplicaBalancer.Load(builder.Configuration, "CatalogService", "http://localhost:5183/", startupLogger);
var orderReplicas = ReplicaBalancer.Load(builder.Configuration, "OrderService", "http://localhost:5216/", startupLogger);
builder.Services.AddKeyedSingleton("catalog", catalogReplicas);
builder.Services.AddKeyedSingleton("order", orderReplicas);

// The balancer supplies absolute replica URLs, so these clients set only timeouts.
builder.Services.AddHttpClient("catalog", client => client.Timeout = TimeSpan.FromSeconds(5));

builder.Services.AddHttpClient("order", client =>
{
    // Allow time for a forwarded purchase and the default replication acknowledgments.
    client.Timeout = TimeSpan.FromSeconds(20);
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapControllers();

app.Run();
