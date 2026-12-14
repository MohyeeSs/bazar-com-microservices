# Bazar.com Lab 2 Design: Replication, Caching and Consistency

Lab 2 builds on the Lab 1 services (see [design-document.md](design-document.md)). The frontend gains an in-memory cache and a
load balancer. Catalog and Order each run as two replicas that keep their own SQLite file in sync.

## Architecture

```text
Client
  |  HTTP/JSON (host port 5001)
  v
FrontendService  (not replicated)
  |  - in-memory cache for GET /info and GET /search
  |  - round-robin load balancer over the replicas of each tier
  |
  |-- cache miss, GET --> catalog-1 (primary)   <-- prepare / finish --> catalog-2 (secondary)
  |                           ^  |                                          (own SQLite file)
  |                           |  +-- invalidate / complete --> FrontendService (before and after every write)
  |
  +-- POST /purchase --> order-1 (primary)  <-- record / snapshot --> order-2 (secondary)
                              |
                              +-- PUT /update --> Catalog (same write path as any update)
```

All components talk REST/JSON. Each replica is the same code started with a different `Replication__*` configuration (role,
replica ID, peer URL, database path), so one Docker image serves both replicas of a tier.

## How it works

**Load balancing.** `FrontendService/LoadBalancing/ReplicaBalancer.cs` picks the next replica for every request (per-request
round-robin, kept with an atomic counter). `CatalogService__BaseUrls` and `OrderService__BaseUrls` list the replicas. If a replica cannot be reached
(connection refused, or its name no longer resolves), the request goes to the next one. The frontend does not retry after a timeout or an HTTP error, so a
purchase can never be applied twice. Any Catalog or Order replica accepts a write: a secondary forwards it to its primary.

**Caching.** The cache lives inside the frontend process (`Caching/CatalogReadCache.cs`), so a lookup is a function call.
It stores successful `GET /info/{id}` and `GET /search/{topic}` responses and never stores writes. Entries expire after five
minutes as a safety net, but correctness comes from invalidation. `Cache__Enabled=false` turns the cache off for measurements.

**Consistency.** Catalog's primary runs every write like this:

1. Send `invalidate` to the frontend and wait for the acknowledgement. The frontend clears its cache and refuses to cache
   anything until the write finishes.
2. Send `prepare` to the secondary, which stops serving reads.
3. Commit the change in the primary's SQLite file.
4. Send `finish` with the new book state to the secondary, which applies it and serves reads again.
5. Send `complete` to the frontend.

A purchase reaches the same path because Order decrements stock with a Catalog update. Order's primary also copies each order to
its secondary before it asks Catalog for the decrement and again after the final status, so both histories always agree.
Because the frontend is told before any database changes, a read can never return a value that a finished write has replaced.

**Synchronization.** A primary refuses writes, and a secondary refuses reads, until the primary has sent a snapshot to the
secondary (`POST /internal/replication/synchronize`). Each snapshot opens a new session. Messages carry the session ID and a
sequence number, so stale or duplicated messages are rejected. The `replica-sync` job in `docker-compose.yml` does this once at
startup. Run the same call again after restarting a primary.

## Design decisions and trade-offs

- **Strong consistency over availability.** If the frontend, the secondary or the Catalog primary cannot acknowledge a step, the
  write returns HTTP 503 and nothing is committed (or the replicas are blocked until re-synchronized). This is simple to reason
  about and never serves stale data, but one failed replica stops writes.
- **Primary and secondary instead of two equal writers.** One writer per tier removes write conflicts. The cost is that the
  primary is a single point of failure for writes. Reads still work from the secondary.
- **The write clears the whole cache.** One invalidation clears every entry, not only the changed book, and fences reads that
  were already in flight. It is easy to prove correct and the cache refills in a few requests, but the next read of every book
  is a miss. Per-key invalidation would keep other entries warm.
- **Integrated cache.** A separate cache service would add an HTTP hop to every lookup. The frontend is not replicated, so one
  in-process cache is always coherent.
- **Round-robin.** It is stateless and spreads reads evenly while replicas have similar speed. Least-loaded balancing would help
  when they differ, but needs load information from the replicas.
- **Separate SQLite file per replica.** Replicas share nothing, as they would on separate machines. The replication protocol is
  what keeps the files equal.

## Possible improvements

- Invalidate only the changed book and the searches that list it, and cap the cache size with LRU eviction.
- Call `synchronize` automatically when a primary starts, and add health checks so Compose waits for readiness.
- Promote the secondary when the primary fails, with leader election instead of fixed roles.
- Add a client-generated purchase ID so a lost response can be retried safely (also noted in the Lab 1 design).
- Retry a read on another replica after an HTTP 503 as well as after a refused connection.

## How to run

Requirements: Docker with the Compose plugin, curl and python3. Host ports 5001 to 5003 must be free.

```sh
docker compose up --build -d      # frontend, 2 Catalog replicas, 2 Order replicas and the replica-sync job
curl -i 'http://localhost:5001/info/5'
docker compose logs --tail=30 frontend-service
docker compose down
```

`scripts/run-lab2.sh` runs the full demonstration and the measurements from fresh volumes. It saves the printed output to
`docs/output-lab2.txt` and the results to [performance.md](performance.md) with the two SVG charts. It uses
`docker-compose.measure.yml`, which publishes the Catalog replicas on localhost:5002 and :5003 for the tests only.

## Measurements

[performance.md](performance.md) contains the tables and charts for the average query and buy time with and without the cache,
the cost of a cache miss after an update, and the overhead of the invalidation calls. It also reports the stale reads and replica
mismatches found by the consistency tests.
