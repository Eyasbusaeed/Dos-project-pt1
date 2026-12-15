"""Persistent loopback HTTP transport for the Lab 2 timing experiment."""
from contextlib import contextmanager
from dataclasses import dataclass
from http.client import HTTPConnection
import json
import math
from time import perf_counter_ns
from urllib.parse import urlsplit


@dataclass
class Sample:
    body: object
    client_ms: float
    server_ms: float | None
    headers: object


@contextmanager
def target(url, *, frontend=False):
    """Connect before timing and reuse the same socket throughout the series."""
    endpoint = urlsplit(url)
    if endpoint.scheme != "http" or not endpoint.hostname:
        raise ValueError(f"Expected an HTTP target: {url}")
    host = "127.0.0.1" if endpoint.hostname == "localhost" else endpoint.hostname
    connection = HTTPConnection(host, endpoint.port, timeout=15)
    base = endpoint.path.rstrip("/")

    def request(method, path, payload=None, *, cache=None):
        # Prepare payloads outside the interval; include receipt of the full HTTP body.
        data = None if payload is None else json.dumps(payload).encode()
        headers = {} if data is None else {"Content-Type": "application/json"}
        started = perf_counter_ns()
        connection.request(method, base + path, body=data, headers=headers)
        with connection.getresponse() as response:
            raw = response.read()
            elapsed = (perf_counter_ns() - started) / 1_000_000
            if response.status not in (200, 204):
                raise RuntimeError(f"{method} {path}: HTTP {response.status} {raw[:200]!r}")
            if cache and response.getheader("X-Cache") != cache:
                raise RuntimeError(f"{path}: expected X-Cache {cache}, received {response.getheader('X-Cache')}")
            # Refuse old frontend builds before any benchmark inventory adjustments.
            server_ms = None
            if frontend:
                value = response.getheader("X-Elapsed-Ms")
                if value is None:
                    raise RuntimeError("Frontend omitted X-Elapsed-Ms. Rebuild the frontend before benchmarking.")
                server_ms = float(value)
                if not math.isfinite(server_ms) or server_ms < 0:
                    raise ValueError(f"Invalid X-Elapsed-Ms: {value}")
            return Sample(json.loads(raw) if raw else None, elapsed, server_ms, response.headers)
    try:
        connection.connect()
        yield request
    finally:
        connection.close()
