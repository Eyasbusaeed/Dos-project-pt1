"""Measure warm/cold reads, purchases and invalidations over three independent runs."""
import csv
import os
from pathlib import Path
from statistics import mean

from bench_http import target

FRONT = os.getenv("FRONTEND_URL", "http://127.0.0.1:5000")
CAT = os.getenv("CATALOG_URL", "http://127.0.0.1:4001")
OUT = Path(__file__).resolve().parents[1] / "docs" / "lab2"
RUNS = 3


def series():
    rows = {}

    def record(name, samples):
        # Each run contributes one mean per clock, independent of the other runs.
        times = [sample.server_ms for sample in samples if sample.server_ms is not None]
        rows[name] = (len(samples), mean(s.client_ms for s in samples), mean(times) if times else None)

    for name, path in [("Info", "/info/1"), ("Search", "/search/distributed%20systems")]:
        for warm in (True, False):
            with target(FRONT, frontend=True) as front:
                front("GET", "/cache/stats")  # Validate timing and warm the TCP connection.
                front("POST", "/cache/clear")
                front("GET", path, cache="MISS")
                samples = []
                for _ in range(100):
                    if not warm:
                        front("POST", "/cache/clear")
                    samples.append(front("GET", path, cache="HIT" if warm else "MISS"))
                record(name + (" warm" if warm else " cold"), samples)

    with target(CAT) as catalog, target(FRONT, frontend=True) as front:
        # Fund 50 measured purchases and one consistency purchase.
        front("GET", "/cache/stats")
        catalog("PUT", "/update/1", {"delta": 51})
        record("Purchase", [front("POST", "/purchase/1") for _ in range(50)])
        front("POST", "/cache/clear")
        for book_id in range(1, 8):
            front("GET", f"/info/{book_id}", cache="MISS")
        hit = front("GET", "/info/1", cache="HIT")
        record("Consistency hit", [hit])
        record("Invalidating purchase", [front("POST", "/purchase/1")])
        miss = front("GET", "/info/1", cache="MISS")
        if miss.body["quantity"] != hit.body["quantity"] - 1:
            raise RuntimeError("Stale stock after purchase")
        record("First info after purchase", [miss])

        # The catalog exposes the pre-write invalidation duration separately from total update time.
        update = catalog("PUT", "/update/1", {"delta": 1})
        try:
            record("Update total", [update])
            inval = float(update.headers["X-Invalidate-Ms"])
            rows["Pre-write invalidation"] = (1, None, inval)
            rows["Update minus pre-write call (estimate)"] = (1, update.client_ms - inval, None)
            if front("GET", "/info/1", cache="MISS").body["quantity"] != hit.body["quantity"]:
                raise RuntimeError("Stale stock after admin update")
        finally:
            catalog("PUT", "/update/1", {"delta": -1})
    return rows


def report(runs):
    rows = []
    for label in runs[0]:
        # Average unrounded per-run means; blank cells denote inapplicable clocks.
        n = runs[0][label][0]
        client, server = [
            mean(run[label][i] for run in runs) if runs[0][label][i] is not None else None
            for i in (1, 2)
        ]
        rows.append((label, n, client, server))

    def fmt(value):
        return "" if value is None else f"{value:.6f}"

    OUT.mkdir(parents=True, exist_ok=True)
    with (OUT / "performance.csv").open("w", newline="", encoding="utf-8") as f:
        writer = csv.writer(f)
        writer.writerow(("operation", "requests_per_run", "runs", "client_mean_ms", "server_mean_ms"))
        writer.writerows((name, n, len(runs), fmt(client), fmt(server)) for name, n, client, server in rows)
    lines = ["# Bazar.com performance", "", os.getenv("BENCH_ENVIRONMENT", f"Frontend {FRONT}, catalog {CAT}"), "",
             "| Operation | Requests/run | Runs | Client mean (ms) | Server mean (ms) |",
             "|---|---:|---:|---:|---:|"]
    lines.extend(f"| {name} | {n} | {len(runs)} | {fmt(client)} | {fmt(server)} |"
                 for name, n, client, server in rows)
    lines += ["", "Each value averages three independent run means. Each series reused an established HTTP connection. "
              "Client time ends after the full response body arrives. Frontend time ends when response headers start. "
              "Connection setup, JSON decoding, warm-ups and cache clears are outside the measured intervals.",
              "", "Every warm read verified HIT and every cold read verified MISS. All three consistency probes "
              "filled the seven-book cache and checked the new quantity on the first miss after purchase and admin update.",
              "", "Direct catalog updates bypass the frontend. Their server-side invalidation figure comes from "
              "X-Invalidate-Ms. Subtracting that duration from the client round trip estimates update time excluding "
              "the pre-write call. Empty cells indicate an inapplicable timing."]
    (OUT / "performance.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))

    try:
        import matplotlib
        matplotlib.use("Agg")
        import matplotlib.pyplot as plt
    except ImportError:
        print("Chart skipped (matplotlib unavailable).")
        return
    # Compare both clocks on a shared scale for the five repeated workloads.
    fig, ax = plt.subplots(figsize=(8, 4))
    workloads = rows[:5]
    for offset, column, clock in [(-0.18, 2, "Client"), (0.18, 3, "Frontend")]:
        ax.barh([i + offset for i in range(len(workloads))], [row[column] for row in workloads],
                height=0.34, label=clock)
    ax.set_yticks(range(len(workloads)), [row[0] for row in workloads])
    ax.set_xlabel("Mean response time across three runs (ms)")
    ax.legend()
    fig.tight_layout()
    fig.savefig(OUT / "performance.png", dpi=160)
    plt.close(fig)


if __name__ == "__main__":
    report([series() for _ in range(RUNS)])
