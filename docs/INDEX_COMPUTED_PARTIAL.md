# Computed and partial typed indexes

Extends the existing QueryIndex, not a new storage engine. A partial index contains at most one posting per live row satisfying its inclusion predicate; each posting contains ordinary and/or computed scalar keys and the source offset. No new source fields, migration or auxiliary value table.

## API

```csharp
using var table = new DbSet<Fact>(root, o => o.UseKey(x => x.Id)
    .UseCompoundIndex("numeric", i => i
        .Where("numeric-admission-v1", x => x.Kind == "number" &&
            long.TryParse(x.Raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        .By(x => x.Kind)
        .ThenByComputed("normalized", "invariant-int64-v1",
            x => long.Parse(x.Raw, CultureInfo.InvariantCulture))
        .ThenBy(x => x.Id)));
var index = table.Index("numeric");
var selection = index.BetweenPrefix(["number"], 200L, 1000L);
var keys = selection.ProjectIndexKeys<long>("numeric", "normalized");
index.Checkpoint();
```

ByComputed starts an index; ThenByComputed appends a key. Both require a named alias and explicit nonempty version. Supported computed key types are Int32, Int64, Boolean, Guid and String, the existing persistent key domains. No null computed keys, arbitrary object serialization or multiple postings per row. Where is optional (one predicate per index); false excludes the row before computing keys. Computed aliases are local to the index, must not shadow a physical schema field, and are distinct from other keys in that index. The caller must capture immutable configuration and supply pure deterministic, non-reentrant functions of stored row contents; do not depend on current time, mutable external state, user/session scope or locale. Change the supplied version when semantics, captured configuration, ontology fingerprint, Unicode/culture rules or implementation change. Delegates are not serialized or automatically hashed. Hydration uses the model's stored-field constructor; computed functions run during validation/build/mutation and may run during sparse rank probes. Stored keys avoid recomputation on contiguous key projection.

BetweenPrefix combines an equality prefix (possibly empty) with a range on the following key. Null bounds are open; independent inclusivity and ascending/descending field definitions are supported. Inverted bounded range throws as in existing Between. Exact type checking is retained.

## Scope, covering and composition

TableIndex.All denotes exactly the index members, even for partial indexes. DbSet.Query() remains the full live table. Partial indexes are never automatically selected as the universe, as a leading field index for an implicit query/join, or as a covering source for full-table projection. Select them explicitly by name. Ordering an unconstrained full-table query by a partial index is rejected; ordering any selection containing excluded rows is also rejected on ordered execution (no silent loss). An explicit union that adds nonmembers must choose a different complete order. Sparse intersection probes use optional rank lookup and skip nonmembers.

ProjectIndexKeys / ProjectIndexKeysWithDiagnostics on IndexSelection require an explicit index name and key alias/type. The index must cover the entire selection or the operation fails. A contiguous range projects directly from stored keys without reading source rows or invoking normalization. For a composed offset selection, scan matching persisted keys (may scan the full index) without source hydration in the extraction phase. Diagnostics count extraction reads, not earlier selection evaluation or lazy build. Existing ProjectKeys, Aggregate and typed join/sort field selectors still refer to real model fields, not computed aliases. Use named index selection followed by projection of physical join keys, semi/anti-join, etc. General computed-key aggregate/join/grouping expressions are not added here.

## Mutations and persistence

All configured extended definitions are evaluated during validation before ordinary or coordinated writes, including not-yet-built indexes. A null/invalid computed key or throwing predicate fails validation before a new source version is appended. Determinism is a contractual requirement: the callback can be invoked again when applying the write. A transition false->true adds the new posting; true->false removes the old posting; true->true replaces it; false->false adds no posting. Deletion removes the prior live posting only when included. Existing sparse rank corrections, revision checks, primary history and coordinated redo recovery are reused.

Checkpoint v2 already separates physical source row count from index posting count. Partial checkpoints use that existing format; full indexes retain the equality check with live count, partial indexes check an upper bound. Valid checkpoint replay removes stale offsets and evaluates only current tail rows for membership and keys. Empty partial checkpoints are valid with a nonempty table. Integrity and source-prefix checks remain as before; partial completeness relies on the trusted build, checkpoint checksum and caller-supplied definition versions (no full predicate rescan on open). The extended fingerprint includes predicate version, computed-key versions, key types, names, directions and source schema. Unchanged ordinary index definitions preserve their prior fingerprints. A version change rejects the old checkpoint and rebuilds on first use. Explicit Checkpoint persists that new state. No automatic compaction or directory/power-loss guarantee beyond existing mechanisms.

## Verification

TypedComputedIndexTests and TypedComputedIndexMutationTests: exact numeric ordering, open and descending compound ranges, covering key reads, all four membership transitions, deletion, tail replay and empty partial checkpoints, independent predicate and key version invalidation, partial-only full-table universe, invalid key prevalidation, sparse intersection and 100 replacements among 100,000 rows without static rebuild, and coordinated batch interruption/recovery. All 429 Polar.DB tests passed. No changes to Polar.Factograph in this increment; the next consumer can define ontology-versioned calendar/text/enum projections without duplicating source rows.

## Aligned covering key pages

`selection.PageIndexKeys(indexName, offset, limit, keyNames)` returns the exact count and aligned tuples from one contiguous named index range, preserving duplicates and requested column order. It does not decode source rows or evaluate computed functions during extraction. A noncontiguous selection or unknown key is rejected, not silently scanned. Lazy index opening can still require checkpoint verification or rebuild.
