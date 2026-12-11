# Bazar.com

Bazar.com is a university distributed systems lab that models an online bookstore. Three ASP.NET Core Web APIs exchange JSON over HTTP. Catalog and Order each keep a separate SQLite database.

| Directory | Role |
| --- | --- |
| `FrontendService/` | Client API for searching, viewing, and purchasing books |
| `CatalogService/` | Owns book information, prices, and stock |
| `OrderService/` | Coordinates purchases with Catalog and stores order history |
| `docs/` | Lab design and execution evidence |

The solution uses C#, .NET 10, ASP.NET Core, Microsoft.Data.Sqlite, and Docker Compose.

## Run with Docker

From the repository root, use Docker with a Linux container engine and the Compose plugin. Host port 5001 must be free. The first build needs access to Microsoft Container Registry and NuGet.

```sh
docker compose up --build -d
docker compose ps
docker compose logs --tail=50 catalog-service order-service frontend-service
```

Use `http://localhost:5001` for the client API. Catalog and Order communicate on the Compose network via `http://catalog-service:8080/` and `http://order-service:8080/`. Compose publishes only the frontend.

## REST API

| Method and path | Through Frontend | Handler and result |
| --- | --- | --- |
| `GET /search/{topic}` | Yes | Catalog returns matching book IDs and titles |
| `GET /info/{id}` | Yes | Catalog returns title, quantity, and price |
| `POST /purchase/{id}` | Yes | Order attempts to buy one copy and returns the result |
| `PUT /update/{id}` | Internal | Catalog accepts a JSON price, inventory delta, or both |

Examples for a Bash shell with the Compose stack running:

```sh
curl -i 'http://localhost:5001/search/distributed%20systems'
curl -i 'http://localhost:5001/search/undergraduate%20school'
curl -i 'http://localhost:5001/info/2'
curl -i -X POST 'http://localhost:5001/purchase/2'
curl -i 'http://localhost:5001/info/2'

# Use a disposable HTTP client on the default project network for a Catalog update.
docker run --rm --network bazar-com-microservices_default curlimages/curl \
  -i -X PUT -H 'Content-Type: application/json' \
  -d '{"price":55,"quantityChange":2}' http://catalog-service:8080/update/2
```

If you started Compose with a custom project name, replace the network name with `<project>_default`. Purchase and update requests change the database. The seed data and status codes are documented in the [design document](docs/design-document.md).

## Run locally with .NET

Install the .NET 10 SDK and run `dotnet build Bazar.slnx`. From the repository root, start each project in a separate terminal with its `http` profile.

```sh
dotnet run --project CatalogService --launch-profile http
dotnet run --project OrderService --launch-profile http
dotnet run --project FrontendService --launch-profile http
```

The local ports are 5183 for Catalog, 5216 for Order, and 5121 for Frontend. Each service has an `.http` file with example requests. The two databases are created in their services’ `Data/` directories.

## Shut down

```sh
docker compose down
```

Named volumes retain SQLite data after shutdown. See the [design document](docs/design-document.md) for the purchase workflow and the [execution output](docs/output.txt) for observed results and Compose demonstration commands.
