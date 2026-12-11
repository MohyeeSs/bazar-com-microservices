
using OrderService.Data;

var builder = WebApplication.CreateBuilder(args);

// The controller logs operations; suppress duplicate HTTP client traces.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.AddControllers();
builder.Services.AddOpenApi();

builder.Services.AddSingleton<OrderDatabase>();

builder.Services.AddHttpClient("catalog", client =>
{
    var catalogUrl = builder.Configuration[
        "CatalogService:BaseUrl"]
        ?? "http://localhost:5183/";

    client.BaseAddress = new Uri(catalogUrl);
    client.Timeout = TimeSpan.FromSeconds(5);
});

var app = builder.Build();

var database = app.Services
    .GetRequiredService<OrderDatabase>();

await database.InitializeAsync();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapControllers();

app.Run();
