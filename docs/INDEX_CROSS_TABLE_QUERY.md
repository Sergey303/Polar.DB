# P1: typed key projection and cross-table selection

Implemented increment of [indexed query contract](INDEX_QUERY_CONTRACT.md), compatible with [sparse append indexes](INDEX_DYNAMIC_APPEND.md).

## API and semantics

```csharp
var right = properties.Index("property").Equal("date", 1985);
var gallery = relations.Index("gallery").Equal("organization-id");
var visible = right.SemiJoin(p => p.ResourceId, allowed.Query(), a => a.ResourceId);
var selected = gallery.SemiJoin(r => r.TargetId, visible, p => p.ResourceId);
var excluded = gallery.AntiJoin(r => r.TargetId, visible, p => p.ResourceId);
var keys = visible.ProjectKeys(p => p.ResourceId);
var prepared = selected.Prepare();
var page = prepared.Page(100, 40);
```

Names in the example are application-defined indexes. ProjectKeys returns distinct non-null CLR keys, with no ordering guarantee. Field selectors are direct schema members of the same comparable CLR key type; string equality is ordinal, other supported types use native equality. SemiJoin is existential, AntiJoin is its complement within the left selection; duplicate right keys do not multiply rows. Multiple conjuncts on one right selection bind one witness; separate semi-joins can match different witnesses. Same-table set operators still reject selections rooted in different tables; use explicit key joins instead.

## Execution

Contiguous selected ranges with a covered field extract key values directly from immutable static/dynamic index entries. Unfiltered projection chooses a covering index when available. Otherwise read selected storage records and decode only the requested field, without constructing typed objects. ProjectKeysWithDiagnostics reports IndexKeyReads and RawRowReads for key extraction, not all lazy build or query-plan I/O. These are managed reads, not disk measurements.
Joins hash distinct right keys. For sparse right key sets and a matching leading left index, probe equal ranges then intersect with the left selection; initial heuristic is 64:1 relative to left table size. Otherwise use hash membership over selected left keys. AntiJoin uses a membership scan of its left selection. Prepared ordering uses existing sparse rank/ordered scan mechanisms and materializes only requested typed rows on page access. Highly frequent right keys can produce large posting lists; cost estimation and richer Explain diagnostics remain future improvements.

## Consistency boundary

Every immutable query plan propagates its full set of participating DbSet instances, including nested joins, same-table set operations, ordering and appended conditions. Each instance has a unique process-wide gate order shared across generic types. Query evaluation acquires all gates in ascending order, deduplicates self-joins and materializes the result before releasing them. A prepared selection captures all participating revisions and checks them again inside the same gates for Count/Page. Any participating append invalidates it; unrelated table mutations do not. A disposed dependency fails rather than returning stale results.
This provides a consistent in-process read cut over those open table instances. It is not a transaction across writes, MVCC, a database-generation manager, or support for concurrent disposal or multiple independently opened writers on the same physical table. Applications must manage generation identity/leases and use immutable published generations for atomic multi-table changes until the committed batch protocol is implemented. No arbitrary caller predicate runs under these gates; as in existing typed hydration, record constructors must not reenter the engine. No new persistent file format.

## Verification

Full Polar.DB.Tests: 392 passed (five new tests). Covered key projection vs raw record extraction, duplicate keys, ordinal string keys and GUIDs, empty semi/anti joins, distinction between same and separate witnesses, nested three-table dependency propagation, self-join, unrelated/relevant appends, disposed dependency, opposing concurrent join directions and writer. Fixed-seed reference checks after ten append revisions and reopen. 100,000-row sparse join to two distinct right keys: warm allocation below 512 KB, correct count, order, invalidation and reuse without rebuilding static index.
Remaining work: [persistent typed index checkpoints](INDEX_QUERY_CHECKPOINT.md) are now available for append-only tables; remaining persistence work includes shared generation manifests and committed batches, [dynamic Replace with stale suppression](INDEX_DYNAMIC_REPLACE.md) is now available; [explicit opt-in Delete](INDEX_DYNAMIC_DELETE.md) is available for new tables, committed batch/recovery, cancellation and explicit memory budgets, complete optimizer diagnostics, [prepared grouping and aggregates](INDEX_PREPARED_VIEWS.md) now have an initial implementation; Factograph integration. P1 is a working initial implementation, not completion of every acceptance criterion.
