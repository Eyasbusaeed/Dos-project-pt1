# Bazar.com bookstore

Distributed Operating Systems, Lab 2 — Replication, Caching and Consistency. The .NET 9 services communicate over HTTP. Run from the repository root with Docker Desktop in Linux container mode and Python 3 on the host.

| Service | Host port | Container port | Responsibility |
|---|---:|---:|---|
| frontend | 5000 | 5000 | Client API, shared LRU cache and round robin |
| catalog1 | 4001 | 4000 | Catalog reads and authoritative inventory writes |
| catalog2 | 4002 | 4000 | Catalog reads, write forwarding and recovery |
| order1 | 3001 | 3000 | Purchases, order IDs and authoritative order log |
| order2 | 3002 | 3000 | Purchases and replicated order log |

## Run the lab

~~~powershell
docker compose up --build -d
docker compose ps
python client/client.py search "distributed systems"
python client/client.py info 5
python client/client.py purchase 5
python client/client.py restock 5 1
python client/client.py demo
python client/client.py cache-demo
python client/client.py replicas
python client/bench.py
~~~

The demo sets book 1 to five copies and launches twenty concurrent purchases. The cache demo replenishes one copy when needed, then prints headers, stock and latency. The replica check compares book responses and full order histories. The benchmark adds its own stock and records real orders. Installing matplotlib enables its optional chart.

To exercise failover, stop the backup and make two cold reads so each round-robin choice is exercised.

~~~powershell
python client/client.py restock 1 1
docker stop catalog2
Invoke-RestMethod -Method Post http://localhost:5000/cache/clear
python client/client.py info 1
Invoke-RestMethod -Method Post http://localhost:5000/cache/clear
python client/client.py info 1
python client/client.py purchase 1
docker start catalog2
python client/client.py replicas
docker compose logs --no-color > docs/lab2/service-logs.txt
~~~

Use `docker compose down` to stop and preserve data. For the handout's fresh-volume test, `docker compose down -v` deletes the project volumes. Then start the stack again. Within the same Compose project, primaries reuse Lab 1's catalog and order volume names. Startup adds missing seed books and preserves existing stock and prices.

## How a request is served

- Info and search share a bounded LRU. A miss advances the catalog round-robin counter. Purchases use an independent order counter. Reads can retry the other replica on connection failure or HTTP 503. A purchase can retry when a connection failure establishes that the first replica never received it.
- Both catalogs read their own CSV. Catalog2 forwards writes to catalog1. Catalog1 serializes invalidation, the locked CSV mutation and the full-state push. Its atomic decrement checks stock under the same lock and returns 409 at zero. Catalog2 checks a primary recovery flag before serving info. First use after restart or a missed delivery triggers a full replay.
- Catalog1 evicts the book on the frontend before writing. The frontend suspends cache fills for that ID until replication finishes. A generation counter rejects in-flight responses that crossed an invalidation. Search results contain immutable IDs and titles, so stock writes leave them valid.
- Both order handlers look up the book, request an atomic decrement and send the succeeded or failed record to order1. Order1 allocates the ID and replicates the timestamped row in the same serialized append path. A missing ID or a history read on order2 triggers catch-up. Unknown books return 404.
- The primaries are fixed. A primary outage interrupts its writes. Inventory decrement and order append are separate durable operations, so a crash between them can leave an inventory change without a matching order.

## API and configuration

| Service | Method and path | Result |
|---|---|---|
| Frontend | GET /search/{topic}, GET /info/{id} | Catalog JSON and X-Cache HIT or MISS |
| Frontend | POST /purchase/{id} | Order ID on success, 409 when exhausted |
| Frontend | POST /invalidate/{id}, POST /cache/clear | Evict one info entry or clear the cache |
| Frontend | GET /cache/stats | Count, capacity and lifetime hits/misses |
| Catalog | PUT or POST /update/{id} | Set price or quantity, or apply delta. Returns the updated book and X-Invalidate-Ms |
| Catalog | POST /decrement/{id} | Atomic check-and-decrement |
| Order | GET /orders | Persisted order history |

Set `CACHE_CAPACITY` before starting Compose to change the default of 100. The client accepts `--frontend` and `--catalog` or the environment variables `FRONTEND_URL` and `CATALOG_URL`. The replicas command also accepts `CATALOG1_URL`, `CATALOG2_URL`, `ORDER1_URL` and `ORDER2_URL`.

The benchmark times 100 hits and 100 misses per read route, 50 purchases and individual consistency probes. Setup and cache clears are outside the timed intervals. The primary measures the pre-write invalidation call directly. The report identifies the execution environment. [Measurements](docs/lab2/performance.md) · [CSV](docs/lab2/performance.csv) · [Chart](docs/lab2/performance.png) · [Client output](docs/lab2/output.txt) · [Service logs](docs/lab2/service-logs.txt)
