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

## Dynamic acceptance gates (required before mutable production use)
See [INDEX_DYNAMIC_CONTRACT.md](INDEX_DYNAMIC_CONTRACT.md). These gates complement P1–P4; immutable integration is a safe initial milestone, not the final mutation architecture.
- D0: differential tests against a reference live-key map after randomized insert/replace/delete/reinsert; repeated same-key changes, changed/non-applicable keys, unchanged secondary keys, multi-valued duplicates, stale covering postings, ties and exact counts. Test every algebra operator on mixed static/delta input.
- D1: replace full-array delta merge with sparse ordered delta and rank correction. Instrument a 1m-row static index with 1/10/100/1000 changed keys (including deletes and updates where supported), offsets 0/10k/500k/near-end, K=40. For sparse indexed queries verify no O(N) materialization or skipped-row scan; compare result to full rebuild. Report actual delta occurrences, first post-write preparation and warm cost separately. Legacy fallback must be observable.
- D2: durable checkpoint and committed-tail replay; injected failures before/after append, journal commit, flush, manifest publication, checkpoint and compaction. Reopen repeatedly; no lost acknowledged commit, no uncommitted visibility, no duplicate postings, no resurrection. Verify writes during compaction survive; corrupted derived state rebuilds or fails safely.
- D3: coordinated cross-table batches and concurrent readers. Fault injection at each publication boundary; every read is entirely before or after the batch, never mixed. Prepared query tokens fail on changed dependency revision. Test write conflict/duplicate keys, cancellation and recovery.
- D4: Factograph incremental edits compared with authoritative full rebuild under multiple access scopes. Quantify affected-row fan-out; ordinary literal edit must not rewrite unrelated association rows. Retain safe fallback until all gates pass.

## Stop criterion
P1–P4 are separate reviewable commits, no deployment. A gate is complete only with its correctness tests and diagnostics, not just compiling a new fluent API. If correctness, recovery or access isolation is uncertain, retain the reference path and stop promotion. Research on automatic index selection follows the measured baseline; not a prerequisite.
