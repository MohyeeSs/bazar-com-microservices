#!/usr/bin/env python3
"""Lab 2 measurements for Bazar.com (standard library only).

  measure.py bench --label cache-on  --out docs/results/cache-on.json
  measure.py bench --label cache-off --out docs/results/cache-off.json
  measure.py consistency --out docs/results/consistency.json
  measure.py report            # writes docs/performance.md and the SVG charts

Needs the stack from docker-compose.yml + docker-compose.measure.yml:
  frontend http://localhost:5001, Catalog replica 1 :5002, Catalog replica 2 :5003.
"""
import argparse, http.client, json, random, socket, statistics, sys, time, uuid
from pathlib import Path
from urllib.parse import urlparse

FRONTEND, CATALOG1, CATALOG2 = "http://localhost:5001", "http://localhost:5002", "http://localhost:5003"
RESULTS = Path("docs/results")
_conns = {}


def call(method, url, body=None):
    """One HTTP call over a kept-alive connection. Returns (status, elapsed_ms, parsed_json)."""
    u = urlparse(url)
    payload = json.dumps(body) if body is not None else None
    headers = {"Content-Type": "application/json"} if payload else {}
    for attempt in (0, 1):
        conn = _conns.get(u.netloc) or _conns.setdefault(u.netloc, http.client.HTTPConnection(u.netloc, timeout=30))
        try:
            if conn.sock is None:
                conn.connect()
                conn.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)  # no Nagle delay in timings
            start = time.perf_counter()
            conn.request(method, u.path + ("?" + u.query if u.query else ""), payload, headers)
            resp = conn.getresponse()
            raw = resp.read()
            ms = (time.perf_counter() - start) * 1000
            try:
                data = json.loads(raw) if raw else None
            except ValueError:
                data = raw.decode(errors="replace")
            return resp.status, ms, data
        except (http.client.HTTPException, OSError):
            conn.close(); _conns.pop(u.netloc, None)
            if attempt: raise


def ok(status, what):
    if status >= 400:
        sys.exit(f"{what} failed with HTTP {status}")


def stats(values):
    v = sorted(values)
    return {"n": len(v), "mean": statistics.fmean(v), "median": statistics.median(v),
            "p95": v[min(len(v) - 1, int(0.95 * len(v)))], "min": v[0], "max": v[-1]}


def bench(label, queries, buys):
    rng = random.Random(42)  # same request mix for every run
    ok(call("PUT", f"{CATALOG1}/update/4", {"quantityChange": buys + 5})[0], "stock top-up")
    keys = [f"info/{i}" for i in range(1, 8)] + ["search/distributed%20systems", "search/undergraduate%20school"]
    query_ms = []
    for _ in range(queries):
        status, ms, _ = call("GET", f"{FRONTEND}/{rng.choice(keys)}")
        ok(status, "query"); query_ms.append(ms)
    buy_ms = []
    for _ in range(buys):
        status, ms, _ = call("POST", f"{FRONTEND}/purchase/4")
        ok(status, "purchase"); buy_ms.append(ms)
    return {"label": label, "query_ms": query_ms, "buy_ms": buy_ms}


def consistency(rounds):
    rows, stale, mismatch = [], 0, 0
    ok(call("PUT", f"{CATALOG1}/update/4", {"quantityChange": 30})[0], "stock top-up")
    for i in range(rounds):
        price = 100 + i
        call("GET", f"{FRONTEND}/info/1")                       # make sure the entry is cached
        _, hit, _ = call("GET", f"{FRONTEND}/info/1")           # cache hit
        status, upd, _ = call("PUT", f"{CATALOG1}/update/1", {"price": price})
        ok(status, "update")                                    # invalidate -> write -> replicate
        _, miss, body = call("GET", f"{FRONTEND}/info/1")       # first read after the write: cache miss
        stale += body.get("price") != price
        _, hit2, body2 = call("GET", f"{FRONTEND}/info/1")      # repopulated: hit again
        stale += body2.get("price") != price
        mismatch += call("GET", f"{CATALOG1}/info/1")[2] != call("GET", f"{CATALOG2}/info/1")[2]
        rows.append({"hit": hit, "update": upd, "miss_after_update": miss, "hit_after_update": hit2})

    buy_checks = 10
    for _ in range(buy_checks):                                 # a purchase must also invalidate the cached book
        before = call("GET", f"{FRONTEND}/info/4")[2]["quantity"]
        ok(call("POST", f"{FRONTEND}/purchase/4")[0], "purchase")
        stale += call("GET", f"{FRONTEND}/info/4")[2]["quantity"] != before - 1

    for i in range(5):                                          # an update sent to the secondary is forwarded
        price = 200 + i
        ok(call("PUT", f"{CATALOG2}/update/2", {"price": price})[0], "update via secondary")
        stale += call("GET", f"{FRONTEND}/info/2")[2]["price"] != price
        mismatch += call("GET", f"{CATALOG1}/info/2")[2] != call("GET", f"{CATALOG2}/info/2")[2]

    invalidate_ms, complete_ms = [], []                         # cost of the push itself, frontend side
    for _ in range(rounds):
        op = uuid.uuid4()
        invalidate_ms.append(call("POST", f"{FRONTEND}/internal/cache/invalidate/1?operationId={op}")[1])
        complete_ms.append(call("POST", f"{FRONTEND}/internal/cache/complete/1?operationId={op}")[1])

    return {"rounds": rounds, "rows": rows, "stale_reads": stale, "replica_mismatches": mismatch,
            "invalidate_ms": invalidate_ms, "complete_ms": complete_ms, "purchase_checks": buy_checks}


# ---------- report ----------
def svg_bars(title, unit, bars, path):
    width, row, left = 640, 34, 230
    height = 60 + row * len(bars)
    top = max(v for _, v in bars) or 1
    out = [f'<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" font-family="sans-serif" font-size="13">',
           '<rect width="100%" height="100%" fill="white"/>',
           f'<text x="10" y="24" font-size="15" font-weight="bold">{title}</text>']
    for n, (name, v) in enumerate(bars):
        y = 44 + n * row
        w = (width - left - 90) * v / top
        out += [f'<text x="10" y="{y + 16}">{name}</text>',
                f'<rect x="{left}" y="{y}" width="{max(w, 1):.1f}" height="22" fill="#3b6fb6"/>',
                f'<text x="{left + w + 6:.1f}" y="{y + 16}">{v:.2f} {unit}</text>']
    out.append("</svg>")
    path.write_text("\n".join(out))


def report():
    on = json.loads((RESULTS / "cache-on.json").read_text())
    off = json.loads((RESULTS / "cache-off.json").read_text())
    c = json.loads((RESULTS / "consistency.json").read_text())
    q_on, q_off = stats(on["query_ms"]), stats(off["query_ms"])
    b_on, b_off = stats(on["buy_ms"]), stats(off["buy_ms"])
    col = lambda k: stats([r[k] for r in c["rows"]])
    hit, upd, miss, hit2 = col("hit"), col("update"), col("miss_after_update"), col("hit_after_update")
    inv, comp = stats(c["invalidate_ms"]), stats(c["complete_ms"])
    row = lambda name, s: f"| {name} | {s['n']} | {s['mean']:.2f} | {s['median']:.2f} | {s['p95']:.2f} | {s['min']:.2f} | {s['max']:.2f} |"
    head = "| Operation | Requests | Mean (ms) | Median (ms) | p95 (ms) | Min (ms) | Max (ms) |\n| --- | --- | --- | --- | --- | --- | --- |"
    gain = 100 * (1 - q_on["mean"] / q_off["mean"])
    md = f"""# Lab 2 performance results

Generated by `scripts/measure.py` against the Compose stack (frontend with cache, 2 Catalog + 2 Order replicas). Times are
client-observed milliseconds on one machine, so absolute values depend on the host; compare rows with each other.

## 1. Response time with and without the cache

{head}
{row("Query, cache ON", q_on)}
{row("Query, cache OFF", q_off)}
{row("Buy, cache ON", b_on)}
{row("Buy, cache OFF", b_off)}

Queries are a fixed random mix of `/info/1..7` and two `/search` topics. Caching changed the mean query time from
{q_off['mean']:.2f} ms to {q_on['mean']:.2f} ms ({gain:.0f}% lower; {q_off['mean'] / q_on['mean']:.1f}x faster). Buy requests are
writes, so they are never served from the cache and should be about the same in both runs.

![Mean response time](performance-response-time.svg)

## 2. Cache consistency and its overhead

Each round caches book 1, updates its price on Catalog replica 1, then reads it again through the frontend.

{head}
{row("Query, cache hit", hit)}
{row("Query, first read after an update (cache miss)", miss)}
{row("Query, hit again after repopulation", hit2)}
{row("Catalog update (includes invalidate, write, replicate)", upd)}
{row("Frontend invalidate call alone", inv)}
{row("Frontend complete call alone", comp)}

| Check | Result |
| --- | --- |
| Stale reads (update, purchase and secondary-forwarded update tests) | {c['stale_reads']} |
| Catalog replicas disagreeing after a write | {c['replica_mismatches']} |

* A cache miss after an update costs {miss['mean']:.2f} ms against {hit['mean']:.2f} ms for a hit, an extra
  {miss['mean'] - hit['mean']:.2f} ms. That is one Catalog round trip.
* Invalidation adds about {inv['mean'] + comp['mean']:.2f} ms (invalidate plus complete) to each write, because Catalog waits for the
  frontend's acknowledgement before it changes its database.
* The frontend clears every cached entry on a write, not only the changed book, so the next read of any book is a miss.

![Consistency operations](performance-consistency.svg)
"""
    Path("docs/performance.md").write_text(md)
    svg_bars("Mean response time (ms)", "ms", [
        ("Query, cache OFF", q_off["mean"]), ("Query, cache ON", q_on["mean"]),
        ("Buy, cache OFF", b_off["mean"]), ("Buy, cache ON", b_on["mean"])], Path("docs/performance-response-time.svg"))
    svg_bars("Cache consistency operations (mean ms)", "ms", [
        ("Cache hit", hit["mean"]), ("Miss after update", miss["mean"]), ("Catalog update", upd["mean"]),
        ("Invalidate call", inv["mean"]), ("Complete call", comp["mean"])], Path("docs/performance-consistency.svg"))
    print(md)


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    b = sub.add_parser("bench"); b.add_argument("--label", required=True); b.add_argument("--out", required=True)
    b.add_argument("--queries", type=int, default=300); b.add_argument("--buys", type=int, default=6)
    k = sub.add_parser("consistency"); k.add_argument("--out", required=True); k.add_argument("--rounds", type=int, default=30)
    sub.add_parser("report")
    a = ap.parse_args()
    if a.cmd == "report":
        report()
    else:
        result = bench(a.label, a.queries, a.buys) if a.cmd == "bench" else consistency(a.rounds)
        Path(a.out).parent.mkdir(parents=True, exist_ok=True)
        Path(a.out).write_text(json.dumps(result))
        print(f"{a.cmd}: wrote {a.out}")
