#!/usr/bin/env bash
# Builds and starts the Lab 2 stack, runs a short demonstration, then the measurements.
# Everything printed is also saved to docs/output-lab2.txt. Needs Docker with Compose, curl and python3.
# It starts from fresh volumes (docker compose down -v), so any saved books and orders are reset.
set -euo pipefail
cd "$(dirname "$0")/.."

OUT=docs/output-lab2.txt
exec > >(tee "$OUT") 2>&1

COMPOSE="docker compose -f docker-compose.yml -f docker-compose.measure.yml"
FRONTEND=http://localhost:5001
CATALOG1=http://localhost:5002

# Ready = the replica-sync job finished and both Catalog replicas (the secondary only after
# synchronization) and the frontend answer reads.
wait_ready() {
  for _ in $(seq 1 120); do
    if [ "$(docker inspect -f '{{.State.Status}} {{.State.ExitCode}}' bazar-replica-sync 2>/dev/null)" = "exited 0" ] \
      && curl -fs "$FRONTEND/info/1" >/dev/null 2>&1 \
      && curl -fs "$CATALOG1/info/1" >/dev/null 2>&1 && curl -fs http://localhost:5003/info/1 >/dev/null 2>&1; then
      return 0
    fi
    sleep 2
  done
  echo "Stack did not become ready"; $COMPOSE logs --tail=40; exit 1
}
show() { printf '\n$ %s\n' "$*"; "$@"; echo; }
frontend_logs() { $COMPOSE logs --no-color --since "$1" frontend-service | sed 's/^[^|]*| *//' | grep -E "Cache|replica|invalidat" || true; }

echo "Bazar.com Lab 2 execution output ($(date -u +%Y-%m-%dT%H:%MZ))"
echo "================================================================"

echo; echo "## 1. Start two Catalog replicas, two Order replicas and the frontend"
$COMPOSE down -v --remove-orphans
$COMPOSE up --build -d
wait_ready
show $COMPOSE ps

echo "## 2. Load balancing: requests alternate between the replicas"
mark=$(date -u +%Y-%m-%dT%H:%M:%SZ)
for id in 1 2 3 4; do curl -s "$FRONTEND/info/$id" >/dev/null; done
for _ in 1 2; do curl -s -X POST "$FRONTEND/purchase/4"; echo; done
echo "--- frontend log (which replica handled each request)"; frontend_logs "$mark"

echo; echo "## 3. Caching: the second read of a book is served from the cache"
mark=$(date -u +%Y-%m-%dT%H:%M:%SZ)
curl -s "$FRONTEND/info/5"; echo; curl -s "$FRONTEND/info/5"; echo
echo "--- frontend log"; frontend_logs "$mark"

echo; echo "## 4. Cache consistency: an update invalidates the cached entry before the write"
mark=$(date -u +%Y-%m-%dT%H:%M:%SZ)
echo "before:"; curl -s "$FRONTEND/info/5"; echo
curl -s -X PUT -H 'Content-Type: application/json' -d '{"price":99}' "$CATALOG1/update/5"; echo
echo "after (must show price 99):"; curl -s "$FRONTEND/info/5"; echo
echo "--- frontend log"; frontend_logs "$mark"
echo "--- catalog replicas hold the same row"
curl -s http://localhost:5002/info/5; echo; curl -s http://localhost:5003/info/5; echo

echo; echo "## 5. Failover: stop Catalog replica 1, reads keep working through replica 2"
$COMPOSE stop catalog-1 >/dev/null
for id in 1 2 3; do curl -s -o /dev/null -w "GET /info/$id -> HTTP %{http_code}\n" "$FRONTEND/info/$id"; done
$COMPOSE start catalog-1 >/dev/null
# A restarted primary must synchronize with its secondary again before it accepts writes.
until curl -fs -X POST -d '' "$CATALOG1/internal/replication/synchronize" >/dev/null 2>&1; do sleep 2; done
wait_ready

echo; echo "## 6. Measurements (details in docs/performance.md)"
mkdir -p docs/results
python3 scripts/measure.py bench --label cache-on --out docs/results/cache-on.json
CACHE_ENABLED=false $COMPOSE up -d --force-recreate --no-deps frontend-service >/dev/null
wait_ready
python3 scripts/measure.py bench --label cache-off --out docs/results/cache-off.json
CACHE_ENABLED=true $COMPOSE up -d --force-recreate --no-deps frontend-service >/dev/null
wait_ready
python3 scripts/measure.py consistency --out docs/results/consistency.json
python3 scripts/measure.py report

$COMPOSE down -v --remove-orphans
echo "Done. Output saved to $OUT"
