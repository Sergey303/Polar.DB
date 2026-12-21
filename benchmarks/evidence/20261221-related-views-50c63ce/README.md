# 2026-12-21 — related ordered views and groups scale check

Exact tested source: `50c63cedb9e72ec46213c6339dee18f2354ccb7e`. SDK 10.0.400; Release source build and regression 487/487 before the commit (the opt-in scale fixture is included but not executed by the normal regression). Separate scale test passed with the same build. Logs and environment are adjacent.

## Reproduction

```sh
git checkout 50c63cedb9e72ec46213c6339dee18f2354ccb7e
dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release
POLAR_RELATED_SCALE=1 POLAR_RELATED_SCRATCH=/tmp dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --no-build --filter FullyQualifiedName~TypedDiskRelatedScaleTests --logger 'console;verbosity=detailed'
```

Deterministic 100,000 left rows and 240,000 right rows: for each target not divisible by 5, three related rows (two unique values, one repeated); other targets are missing. Both base tables, indexes and scratch are on tmpfs. Setup includes index construction/checkpoints; preparation timings exclude setup. Order uses MAX; grouping uses all distinct values. Analytical expected counts and first/deep/member pages are verified, as is scratch cleanup.

| Metric | Related order | Related group |
|---|---:|---:|
| Distinct left rows | 100000 | 100000 |
| Memberships | 100000 | 180000 |
| Groups | N/A | 160001 |
| Preparation ms | 6216.317 | 5190.945 |
| Deep 5-item page ms | 2.210 | 1.442 |
| Final scratch bytes | 800000 | 6080025 |
| Cumulative thread allocated MiB | 241.15 | 310.62 |

Setup 2242.123 ms. Temporary lookup and external-sort files are excluded from final scratch bytes. Allocations are cumulative, not peak RSS. One exploratory run; no controlled cache states, no comparative SQLite result, no physical disk latency inference. The source includes bounded work/cancellation and disk lookup with sorted distinct pairs. Complexity and remaining limits are described in [group design](../../../docs/INDEX_DISK_GROUPS.md#related-projections).
