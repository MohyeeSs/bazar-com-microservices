using FrontendService.Caching;

var builder = WebApplication.CreateBuilder(args);

// The controller logs operations; suppress duplicate HTTP client traces.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<CatalogReadCache>();

builder.Services.AddHttpClient("catalog", client =>
{
    var catalogUrl = builder.Configuration["CatalogService:BaseUrl"]
        ?? "http://localhost:5183/";

    client.BaseAddress = new Uri(catalogUrl);
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddHttpClient("order", client =>
{
    var orderUrl = builder.Configuration["OrderService:BaseUrl"]
        ?? "http://localhost:5216/";

    client.BaseAddress = new Uri(orderUrl);
    // Order can make two successive Catalog calls with five-second timeouts.
    client.Timeout = TimeSpan.FromSeconds(15);
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapControllers();

app.Run();
