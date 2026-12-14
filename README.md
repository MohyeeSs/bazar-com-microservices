# Bazar.com

Bazar.com is a university distributed systems lab that models an online bookstore. Three ASP.NET Core Web APIs exchange JSON over HTTP. Catalog and Order each keep a separate SQLite database. Lab 2 adds an in-memory cache and a load balancer to the frontend and runs Catalog and Order as two replicas each. See the [Lab 2 design](docs/design-document-lab2.md).

| Directory | Role |
| --- | --- |
| `FrontendService/` | Client API with the read cache and the round-robin load balancer |
| `CatalogService/` | Owns book information, prices, and stock |
| `OrderService/` | Coordinates purchases with Catalog and stores order history |
| `docs/` | Lab design, execution output and performance results |
| `scripts/` | Lab 2 demonstration and measurement scripts |

The solution uses C#, .NET 10, ASP.NET Core, Microsoft.Data.Sqlite, and Docker Compose.

## Run with Docker

From the repository root, use Docker with a Linux container engine and the Compose plugin. Host port 5001 must be free. The first build needs access to Microsoft Container Registry and NuGet.

```sh
docker compose up --build -d
docker compose ps
docker compose logs --tail=50 catalog-1 catalog-2 order-1 order-2 frontend-service
```

Compose starts the frontend, two Catalog replicas (`catalog-1` primary, `catalog-2` secondary), two Order replicas (`order-1`, `order-2`) and a one-shot `replica-sync` job that synchronizes each primary with its secondary. Use `http://localhost:5001` for the client API. Compose publishes only the frontend; the replicas are reachable on the Compose network as `http://catalog-1:8080/` and so on. Add `-f docker-compose.measure.yml` to also publish the Catalog replicas on `localhost:5002` and `localhost:5003`.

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
  -d '{"price":55,"quantityChange":2}' http://catalog-1:8080/update/2
```

If you started Compose with a custom project name, replace the network name with `<project>_default`. Purchase and update requests change the database. The seed data and status codes are documented in the [design document](docs/design-document.md).

## Lab 2 demonstration and measurements

```sh
./scripts/run-lab2.sh
```

The script starts the stack from fresh volumes, demonstrates load balancing, caching, invalidation and failover, then measures response times with and without the cache. It writes `docs/output-lab2.txt`, `docs/performance.md` and two SVG charts. It needs Docker Compose, curl and python3, and it deletes the saved Compose volumes.

## Run locally with .NET

Install the .NET 10 SDK and run `dotnet build Bazar.slnx`. From the repository root, start each project in a separate terminal with its `http` profile.

```sh
dotnet run --project CatalogService --launch-profile http
dotnet run --project OrderService --launch-profile http
dotnet run --project FrontendService --launch-profile http
```

The local ports are 5183 for Catalog, 5216 for Order, and 5121 for Frontend. Local runs use one instance of each service without replication, which is how Lab 1 ran; the frontend accepts a single `CatalogService:BaseUrl` and `OrderService:BaseUrl` as before. Each service has an `.http` file with example requests. The two databases are created in their services’ `Data/` directories.

## Shut down

```sh
docker compose down
```

Named volumes retain SQLite data after shutdown. After restarting a primary, call `POST /internal/replication/synchronize` on it before sending writes. See the [design document](docs/design-document.md) for the purchase workflow and the [execution output](docs/output.txt) for observed results and Compose demonstration commands.
