# Bazar.com Lab 1 Design

> Lab 2 (replication and caching) is described in [design-document-lab2.md](design-document-lab2.md).

## Overview and architecture

Bazar.com supports topic search, book details, price and stock updates, and ordering a single copy. For example, a client searches for books on distributed systems, selects a book by ID, and places an order. Catalog tracks the available copies. Order records the purchase result. A separate frontend exposes the client-facing HTTP endpoints.

```text
Client
  |  HTTP/JSON (Compose host port 5001)
  v
FrontendService
  |-- GET /search, GET /info ------> CatalogService --> catalog.db
  |
  +-- POST /purchase --------------> OrderService ---> orders.db
                                          |
                                          +-- GET /info, PUT /update --> CatalogService

Catalog maintenance clients on the Compose network can call PUT /update directly.
```

**FrontendService** has no database. It routes search and book information requests to Catalog and purchase requests to Order. It forwards the downstream status, content type, and body. It returns HTTP 503 when a downstream HTTP request fails and HTTP 504 when it times out.

**CatalogService** owns the books, their topics, their prices, and their quantities. It initializes its schema and seeds four books across the `distributed systems` and `undergraduate school` topics. **OrderService** owns the purchase workflow and its order history. It stores the book ID, title, price snapshot, UTC creation timestamp, and status in each order row.

## API and purchase flow

| Operation | Implementation |
| --- | --- |
| Search | `GET /search/{topic}` does a case-insensitive exact topic match and returns objects with `id` and `title`, ordered by ID. A topic without matches returns an empty array. |
| Info | `GET /info/{id}` returns `title`, `quantity`, and `price`. An unknown book returns HTTP 404. |
| Update | `PUT /update/{id}` on Catalog accepts `price`, `quantityChange`, or both. A positive delta adds copies and a negative delta removes copies. Success returns the updated book, invalid fields return HTTP 400, a missing book returns HTTP 404, and insufficient stock returns HTTP 409. |
| Purchase | `POST /purchase/{id}` buys one copy through Order and returns the order ID, book ID, title, price, and `Completed` status on success. A missing or out-of-stock book returns HTTP 404 or HTTP 409, respectively. |

Order first reads book information from Catalog. If the book is missing or already sold out, the request ends before an order row is created. Otherwise, Order writes a `Pending` row and sends `{"quantityChange":-1}` to Catalog. Once Catalog confirms the update and Order persists `Completed`, Order logs `bought book <book_name>` and returns HTTP 200. If Catalog definitively rejects the update with a 404 or 409, Order stores `Rejected` and returns the corresponding status with the order ID.

The services use named ASP.NET Core HTTP clients and JSON. Order and Frontend get the Catalog address from `CatalogService:BaseUrl`. Frontend reads the Order address from `OrderService:BaseUrl`. Compose sets these with the corresponding double-underscore environment variables. The standalone defaults target the local HTTP launch profiles. Calls to Catalog have a five-second timeout. Frontend allows 15 seconds for an Order call because a purchase can make two successive Catalog requests.

## SQLite and concurrency

Catalog stores `Data/catalog.db` and Order stores `Data/orders.db`, each under its own content root. Both initialize the schema before accepting requests. Catalog uses `INSERT OR IGNORE` so initialization preserves previously saved stock and prices. Order initializes its table without resetting any saved rows. Each operation opens a connection for its database work.

Catalog changes stock with one conditional SQL `UPDATE`. Its predicate allows a change only if the resulting quantity is at least zero. SQLite serializes writes, so two simultaneous requests may both see the last copy during their initial reads, but only one decrement can succeed. The Books table also has a nonnegative quantity constraint. `RETURNING` supplies the values written by the update itself. Catalog closes the result reader and explicitly commits the local transaction before reporting success. A zero-row result is followed by an existence check to distinguish a missing book from insufficient stock.

This gives stock a single owner and avoids application-wide locks. It also keeps order records in their own database. The trade-off is that stock and orders commit independently. The price saved in an order is the value read at the start of the purchase and can differ from the price after a concurrent update.

## Deployment and operation

Each service builds from its own Docker context and Dockerfile with a .NET 10 SDK stage and an ASP.NET Core runtime stage. The context excludes local build artifacts. The Catalog and Order contexts also exclude local SQLite files. Compose starts three Linux containers. The default network resolves the service names `catalog-service` and `order-service`, each on port 8080. Only Frontend publishes a host port. Separate named volumes, `catalog-data` and `order-data`, mount at `/app/Data` in their respective containers.

From the repository root, use a Docker engine in Linux-container mode and run:

```sh
docker compose up --build -d
docker compose ps
curl -i 'http://localhost:5001/info/2'
docker compose logs --tail=50 catalog-service order-service frontend-service
docker compose down
```

If an initial request arrives before a service is ready, wait until its logs report that it is listening and repeat the read. Compose uses startup ordering without readiness checks. Plain `docker compose down` keeps the named volumes. The [README](../README.md) includes local .NET startup commands. The [execution output](output.txt) includes a Compose replay with separate demonstration volumes.

## Known limitations and future work

- If Catalog returns an unexpected status, times out, or drops the connection during the stock update, Order can return HTTP 502 with a `Pending` order. Catalog might already have decremented stock or might finish the update after Order gives up. A process crash or a failed status write can also leave an order pending after stock changes. There is no automatic reconciliation. Inspect both databases before deciding whether to retry.
- A client can lose the HTTP response after the purchase completes. An ordinary retry submits a new purchase and can decrement stock again. A future API could accept a client-generated purchase ID, give it a uniqueness constraint in Order, and record that same ID with the decrement transaction in Catalog. This would allow safe replay and a recovery process for pending orders.
- SQLite serializes writes and can return errors under persistent contention. Health checks could improve startup readiness. A later deployment could move each service to its own server database if write volume exceeds what SQLite supports.
- The lab uses plain HTTP and an internal Catalog update route without authentication. An environment that accepts untrusted traffic would need authenticated access for stock and price changes, plus HTTPS at the public boundary.
