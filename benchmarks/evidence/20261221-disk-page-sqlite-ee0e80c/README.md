# 2026-12-21 — Polar.DB vs SQLite paging pilot

Exact source: `ee0e80c61dd50f8e650ebf70d74e395d05dc7d2f`. Pilot only; one fresh process per engine and size, no interleaving or controlled cache state. No claim of universal advantage.

## Procedure

.NET SDK 10.0.400, Microsoft.Data.Sqlite 10.0.16, native SQLite version reported in CSV. Deterministic integer data: `id=0..N-1`, `score=(id*7919)%N`; N=100,000 and 1,000,000. All pages validated row-by-row using the modular inverse 17679. Page sizes 5 and 50, first/middle/final positions, six successive queries each; repetition zero is first access for that page, NOT controlled cold cache. Median of repetitions 1–5 reported separately. Each engine stores the base data and scratch on the same tmpfs (`/tmp`), so these are **not physical disk latency measurements**.

- Polar uses an unindexed scalar `IndexView.OrderBy` and external sort, retaining 8-byte offsets.
- SQLite direct with no score index, then materialized rank table (`rank INTEGER PRIMARY KEY, id` with the base-table join to hydrate), then direct with score/id index. A rank-addressable materialized table is a stronger baseline than OFFSET alone. `temp_store=FILE`, `cache_size=-16384`, journal DELETE. The materialized result is committed, unlike the Polar temporary file; file lengths are not equivalent in durability, overhead or I/O.
- Setup, preparation and page timings are measured separately; terminal process maximum RSS covers entire process including setup and all methods (SQLite modes share process) and is not peak query-only memory.

Source: [Program.cs](../../src/DiskPageComparison/Program.cs), [project](../../src/DiskPageComparison/DiskPageComparison.csproj). To reproduce:

```sh
git checkout ee0e80c61dd50f8e650ebf70d74e395d05dc7d2f
dotnet build benchmarks/src/DiskPageComparison/DiskPageComparison.csproj -c Release
for n in 100000 1000000; do
  for mode in polar sqlite; do
    dotnet benchmarks/src/DiskPageComparison/bin/Release/net10.0/DiskPageComparison.dll "$mode" "$n" /tmp > "$mode-$n.csv"
  done
done
```

CSV rows: `setup,mode,N,ms`; `prepare,mode,N,ms[,bytes]`; `page,mode,N,size,offset,repetition,ms`; SQLite version row. The RSS sidecar was collected via a fresh Python process spawning each dotnet invocation, with `resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss` (KiB on Linux), monotonic wall time, and child exit status. Raw logs, environment, SHA and summary are adjacent.

Final comparative study still needs controlled repeated processes, balanced schedules, physical storage and RAM-limit conditions, query plans, complete scratch/RSS measurement and grouped workloads. Do not extrapolate the pilot to other workloads or claim the existing rank-access approach is novel alone.

## Observed results

All four processes exited 0; all 288 page reads verified. See [summary.csv](summary.csv) for both sizes, all offsets and modes.

| Mode | Rows | Prepare ms | Added/final bytes (different storage semantics) |
|---|---:|---:|---:|
| polar | 100000 | 547.958 | 800000 |
| polar | 1000000 | 3927.203 | 8000000 |
| sqlite | 100000 | 61.255 | 1159168 |
| sqlite_score_index | 100000 | 52.230 | not measured |
| sqlite | 1000000 | 426.101 | 12029952 |
| sqlite_score_index | 1000000 | 331.650 | not measured |

### Median page latency, 50 rows (repetitions 1–5, ms)

| Mode | Rows | First position | Middle | Final |
|---|---:|---:|---:|---:|
| polar_prepared | 100000 | 0.106800 | 0.081800 | 0.086000 |
| sqlite_offset_no_index | 100000 | 5.337100 | 68.751900 | 73.432800 |
| sqlite_materialized_rank | 100000 | 0.076600 | 0.067800 | 0.069000 |
| sqlite_offset_indexed | 100000 | 0.133700 | 0.523600 | 1.154700 |
| polar_prepared | 1000000 | 0.055400 | 0.056200 | 0.056000 |
| sqlite_offset_no_index | 1000000 | 37.111500 | 3056.836300 | 4355.937000 |
| sqlite_materialized_rank | 1000000 | 0.040800 | 0.040100 | 0.038200 |
| sqlite_offset_indexed | 1000000 | 0.035900 | 4.165000 | 7.666800 |

The indexed materialized SQLite baseline must be retained in the final study. Its fast rank access is a known alternative to Polar offset files; this pilot does not establish that Polar is faster or that rank addressing alone is novel.
