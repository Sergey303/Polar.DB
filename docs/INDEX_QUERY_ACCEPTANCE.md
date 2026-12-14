# Indexed query contract: implementation gates

Normative semantics: [INDEX_QUERY_CONTRACT.md](INDEX_QUERY_CONTRACT.md). These are future implementation criteria, not measured results. Current baseline is 7f398b5; do not regress existing 385-test baseline, typed and low-level APIs.

## P0: semantics and reference
Build a deterministic in-memory reference evaluator using distinct logical identities and explicit key comparers. Property-based or fixed-seed differential tests cover empty sets, duplicates, missing values, self-joins, skew, disjoint scopes, compound prefix bounds, inclusive/exclusive ends, same-row vs independent witnesses, stable ties, descending missing-last, multiple groups and counts. Verify that stale or cross-generation selections fail before producing data.

## P1: cross-table composition
Add key projection and semi/anti-join against typed named indexes. Start with immutable generation sessions; add revision-vector checks for mutable tables. Test two tables with overlapping physical offsets but different logical keys, duplicate right keys, empty and large key sets, mismatched codecs, cancelled work and concurrent invalidation. Compare indexed result to reference before introducing any optimizer. Expose key reads and row reads separately.

## P2: persistent order and derived snapshots
Add versioned durable key/row-reference arrays and manifest validation. Test reopen, append/rebuild policy, schema and collation changes, missing/corrupt/truncated files, interrupted build before publish, previous generation reader isolation, recovery and stable ordering after compaction. First implementation may rebuild complete immutable generations rather than incremental cross-table updates. Preserve existing file formats.

## P3: grouping, ranks and counts
Add ordered prepared selections with multi-component comparers, explicit missing flags, stable tie key, scalar/explicit multi-valued grouping and distinct/occurrence counts. No row multiplication in joins. Page by rank, including deep offsets, without re-evaluating predicates. Implement Count, Min/Max and distinct count; numeric Sum only when semantics defined.

## P4: representative integration and measurement
Use actual Factograph workload (separate project) and synthetic fixed-seed datasets: N=10k, 100k, 1m rows; 1, 2, 10, 100 values per key where feasible. Skewed gallery with 12k+ reflections, other entities, unknown dates and restricted origins. Query workloads: equality/IN/range, semi-join of property selections, group counts, independent relation/object date order, repeated deep pages, mutations/reopen. Report cold/warm separately.
- Correctness: row IDs, field values, counts, groups and order exactly match reference in each visibility scope.
- For warm contiguous range, instrumentation confirms two bounds and K row decodes (or fewer at end); no linear scan of skipped rows. For warm arbitrary prepared order, no scan/sort/rejoin of complete selection; K selected row decodes.
- Measure p50/p95, total prepare cost, page latency at offsets 0/1k/10k/100k where applicable, index size, allocations, RSS, key reads, row decodes, physical bytes if available, build/reopen/recovery time. Fix hardware/SDK, seed, configuration and sample counts. Do not equate managed reads to disk I/O.
- Compare current in-memory query path, persisted indexed path and reference. Record cases where an index is slower. No unsupported universal latency target or logarithmic bound for arbitrary queries.
- Run full existing tests, new differential/persistence tests, reproducible benchmarks. Keep generated datasets/results out of Git.

## Stop criterion
P1–P4 are separate reviewable commits, no deployment. A gate is complete only with its correctness tests and diagnostics, not just compiling a new fluent API. If correctness, recovery or access isolation is uncertain, retain the reference path and stop promotion. Research on automatic index selection follows the measured baseline; not a prerequisite.
