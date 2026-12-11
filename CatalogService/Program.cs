
using CatalogService.Caching;
using CatalogService.Data;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Services.AddControllers();
builder.Services.AddOpenApi();

builder.Services.AddSingleton<CatalogDatabase>();
builder.Services.AddSingleton<FrontendInvalidationClient>();
builder.Services.AddHttpClient("frontend", client =>
{
    var frontendUrl = builder.Configuration["FrontendService:BaseUrl"]
        ?? "http://localhost:5121/";

    client.BaseAddress = new Uri(frontendUrl);
    client.Timeout = TimeSpan.FromSeconds(2);
});

var app = builder.Build();

var database = app.Services.GetRequiredService<CatalogDatabase>();
await database.InitializeAsync();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapControllers();

app.Run();
