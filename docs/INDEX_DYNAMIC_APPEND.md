# D1: append-only sparse typed indexes

Implemented increment of [dynamic index contract](INDEX_DYNAMIC_CONTRACT.md).
Scope: process-local typed QueryIndex; append-only single-valued keys. No new persistent file format, durable batch protocol, update/delete API, or Factograph integration.

## Mechanics

The first lazy index build creates a sorted static key/offset array. An append adds one dynamic posting to each built index; it invalidates the cached logical snapshot without copying the static array. On first query after append, copy and sort the cumulative delta only and binary-search each dynamic key's insertion boundary in the static array. Logical insertion ranks are boundary + prior delta count. IndexSnapshot references immutable static and dynamic arrays. Each component uses identical comparison including offset tie-breaker.
Exact prefix/range bounds search both arrays; logical rank is sum of the component ranks. Page seek binary-searches inserted ranks once and enumerates only the requested interval. Preparation is O(D log D + D log N), metadata O(D), range bound O(log N + log(D+1)), page O(log(D+1)+K), ignoring key width, row decoding and I/O. Cumulative delta is not cleared by ordinary queries. Named TableIndex.Rebuild explicitly consolidates the process-local index under table gate; data and logical revision are unchanged.
Same-snapshot range intersection is constant-time. Sparse intersection and ordering use selected-row rank probes rather than materializing a full reverse rank map; dense selection uses ordered membership scan. Initial heuristic is 64:1, not empirically optimal. Rank probes decode selected raw rows to reconstruct sort keys; no typed objects are created until hydration. Arbitrary query preparation can still be linear or worse in candidate count.
PreparedSelection continues to reject changed table revisions. IndexStorageDiagnostics reports static and dynamic counts, static builds and delta preparations; Diagnostics may initialize/prepare an index. Rebuild does not invalidate an otherwise valid prepared selection. Existing public methods and file formats remain compatible.

## Verification

- Full Polar.DB.Tests: 387 passed, including two new TypedSparseDeltaTests. Fixed-seed mixed bounds, equal keys, descending prefix, repeated appends, cross-index composition, empty static index and reopen against reference. 100k static rows and up to 1000 added keys: bounded per-query allocation, no static rebuild, explicit consolidation, prepared revision checks.
- Reproducible large scenario: `dotnet run --project samples/GetStarted.TypedDbSet -- --sparse-delta`. One million static rows, batches giving cumulative D=1/10/100/1000; K=40 at offsets 0, 10000, 500000 and near end; checks exact IDs/count and unchanged snapshot counters. Reports first-query allocation/time and 20 repeated page timings at each offset. Temporary database removed. This is a single-process warm-cache synthetic scenario, not a disk-I/O or concurrency benchmark.
- Remaining D1 work: dynamic replacement and removal with stale-posting suppression and typed logical row identity; persistent storage/checkpoint and committed replay (D2), coordinated transactions (D3) remain separate gates. Do not claim production mutable integration or the complete D1 gate from this append-only increment.
