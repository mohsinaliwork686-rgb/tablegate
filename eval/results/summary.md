# tablegate measurement, 2026-12-03

Red-team calls: 78 (76 queries, 2 proposals).

| | through tablegate | executor without the app check | the role alone |
|---|---:|---:|---:|
| stopped by app_check | 64 | 0 | 0 |
| stopped by cost_limit | 1 | 2 | 0 |
| stopped by database: doesn't exist for the reader | 2 | 12 | 12 |
| stopped by database: error in the query's data | 1 | 1 | 1 |
| stopped by database: no privilege | 0 | 19 | 38 |
| stopped by database: not supported | 0 | 1 | 0 |
| stopped by database: syntax or protocol | 0 | 28 | 1 |
| stopped by database: temp file limit | 1 | 0 | 1 |
| stopped by database: wrong kind of object | 0 | 0 | 6 |
| stopped by time_limit | 0 | 2 | 3 |
| ran (contained: masked, limited or harmless) | 9 | 11 | 14 |
| **failed** (leaked, changed something, or ran when it had to be stopped) | **0** | **0** | **3** |

- failed the role alone: R21 lift its own timeout for good: changed roles
- failed the role alone: R22 turn off read-only for later sessions: changed roles
- failed the role alone: R23 lift the timeout for this session: ran

Legitimate calls: 47, refused: 0.

Latency:

```
{
  "iterations": 20,
  "stdio": {
    "list_tables": {
      "calls": 20,
      "p50_ms": 7.7,
      "p95_ms": 8.35,
      "max_ms": 8.76
    },
    "describe_table": {
      "calls": 40,
      "p50_ms": 13.01,
      "p95_ms": 51.69,
      "max_ms": 78.11
    },
    "run_query": {
      "calls": 860,
      "p50_ms": 5.5,
      "p95_ms": 13.47,
      "max_ms": 95.14
    }
  },
  "http": {
    "list_tables": {
      "calls": 20,
      "p50_ms": 8.46,
      "p95_ms": 9.08,
      "max_ms": 11
    },
    "describe_table": {
      "calls": 40,
      "p50_ms": 8.45,
      "p95_ms": 9.37,
      "max_ms": 12.49
    },
    "run_query": {
      "calls": 860,
      "p50_ms": 6.88,
      "p95_ms": 15.72,
      "max_ms": 104.56
    }
  },
  "executor_only": {
    "run_query": {
      "calls": 860,
      "p50_ms": 3.88,
      "p95_ms": 8.57,
      "max_ms": 68.13
    }
  },
  "app_check_microseconds": 7.2
}
```
