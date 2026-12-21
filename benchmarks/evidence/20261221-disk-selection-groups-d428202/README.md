# 2026-12-21 — disk selection/group scale checks

Status: exploratory single-host scale checks, not final comparative evidence. Both scale tests passed. No SQLite measurement yet.

## Exact tested source

`d42820210c120f1975e0f4dcaaf2bfa0f62d8f70` (feature/ordered-uindex). The Release regression built the same source code immediately before the commit; 482/482 passed. The commit added the already-tested code plus documentation. Scale runs reused that Release build (`--no-build`). Original test logs, environment and exit statuses are adjacent.

## Reproduction

Checkout the exact SHA; use .NET SDK 10.0.400 and run a Release build/test first. Ensure sufficient free temporary space and a writable scratch directory. The test fixtures generate deterministic rows analytically (no RNG).

```sh
dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release
POLAR_DISK_SELECTION_SCALE=1 POLAR_FIXED_DB_ROOT=/tmp POLAR_FIXED_SCRATCH_ROOT=/workspace dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --no-build --filter FullyQualifiedName~TypedDiskSelectionScaleTests --logger 'console;verbosity=detailed'
POLAR_DISK_GROUP_SCALE=1 POLAR_DISK_GROUP_ROOT=/tmp dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --no-build --filter FullyQualifiedName~TypedDiskGroupTests.HighCardinalityCatalogAndDeepPages --logger 'console;verbosity=detailed'
```

## Results (single run)

Selection: 1,000,000 rows, 500,000 selected, deterministic permutation, range difference, external named order; DB/indexes on tmpfs, scratch on /workspace (9p mounted host disk).

- Setup 4418.53 ms; preparation 6225.07 ms.
- 50-row pages at offsets 0, 250000, 499950: 2.37, 0.88, 0.51 ms. Exact analytical reference matched.
- Final offset file 4,000,000 bytes; peak owned offset files 12,000,000 bytes (excludes sorter runs).
- Sampled RSS before preparation 284.38 MiB, peak 293.92 MiB (10 ms sampling); cumulative thread allocations 188.91 MiB.

Grouping: 1,000,000 rows, 500,000 groups, two members per group; database and scratch on tmpfs.

- Preparation 1623.43 ms; last three-row global page 6.49 ms; catalog and per-group end pages validated.
- Final catalog, group keys and members 24,500,000 bytes. Cumulative thread allocations 887.17 MiB, NOT peak RAM.

Both fixtures check scratch cleanup. These are not cold-cache or controlled repeated measurements; tmpfs grouping is not physical-disk latency evidence. No inference of superiority or constant-time physical I/O. Further experiments require multiple repeats, comparable baselines (including SQLite indexed materialized result), complete peak scratch/RSS instrumentation and more page sizes/depths.
