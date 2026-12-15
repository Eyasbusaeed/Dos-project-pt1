# Bazar.com performance

Frontend http://127.0.0.1:5000, catalog http://127.0.0.1:4001

| Operation | Requests/run | Runs | Client mean (ms) | Server mean (ms) |
|---|---:|---:|---:|---:|
| Info warm | 100 | 3 | 0.554079 | 0.045153 |
| Info cold | 100 | 3 | 1.462718 | 0.921188 |
| Search warm | 100 | 3 | 0.541903 | 0.045280 |
| Search cold | 100 | 3 | 1.335071 | 0.779412 |
| Purchase | 50 | 3 | 5.968670 | 5.137864 |
| Consistency hit | 1 | 3 | 0.576800 | 0.044900 |
| Invalidating purchase | 1 | 3 | 5.056200 | 4.433167 |
| First info after purchase | 1 | 3 | 1.416800 | 0.802400 |
| Update total | 1 | 3 | 47.957800 |  |
| Pre-write invalidation | 1 | 3 |  | 0.814333 |
| Update minus pre-write call (estimate) | 1 | 3 | 47.143467 |  |

Each value averages three independent run means. Each series reused an established HTTP connection. Client time ends after the full response body arrives. Frontend time ends when response headers start. Connection setup, JSON decoding, warm-ups and cache clears are outside the measured intervals.

Every warm read verified HIT and every cold read verified MISS. All three consistency probes filled the seven-book cache and checked the new quantity on the first miss after purchase and admin update.

Direct catalog updates bypass the frontend. Their server-side invalidation figure comes from X-Invalidate-Ms. Subtracting that duration from the client round trip estimates update time excluding the pre-write call. Empty cells indicate an inapplicable timing.
