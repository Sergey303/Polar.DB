# D1/D2 increment: explicit typed deletion

Extends [replacement](INDEX_DYNAMIC_REPLACE.md) and the [dynamic contract](INDEX_DYNAMIC_CONTRACT.md). Single-table operation only.

## Public API and layout compatibility

```csharp
using var table = new DbSet<Person>(root, o => o
    .UseKey(p => p.Id)
    .EnableDeletion()
    .UseIndex("name", p => p.Name));
bool removed = table.Delete(id);
```

EnableDeletion explicitly opts into a new physical record layout. It adds a trailing boolean service field, $polar_deleted_v1, to the schema and serialized row. It is not part of the user record, key selection, or returned objects. A normal row has false; a tombstone is a copy of the last live row with true. No key or user field value is reserved. A table must be opened with the same option on every open. Existing layouts are unchanged by default; enabling deletion on an existing legacy table is rejected before opening the sequence. Old readers reject the extra persisted schema field. Do not remove or falsify schema metadata. Automatic migration of existing data is not implemented; export/import into a new explicitly configured table is possible, but not an atomic migration tool. Preserve schema and all storage files together.

Delete returns true only when an existing live primary key was deleted, false for an absent key. Missing deletes do not advance the logical revision. A successful delete invalidates prepared queries that depend on the table. Replace of a deleted key fails; Append can reinsert it. Count is logical live count, not physical history length. Default legacy tables reject Delete, but still support replacement.

## Index behavior and recovery

The authoritative USequence is configured with the explicit tombstone predicate. The primary index resolves the last version and treats tombstones as empty. The typed query index removes the previous live posting (static rank or dynamic dictionary entry) and does not add a marker posting. Legacy external indexes remove dynamic entries for the key and skip tombstones. Full scans, covering projections, range counts, pages, joins and external lookups exclude deleted records.
Checkpoint v2 retains physical count and live count independently. Reopening uses the current primary snapshot's stale offsets and replays only current live tail rows. An empty live index can have a nonempty physical history; reinsertion after such a checkpoint is supported. The query-definition fingerprint includes the hidden layout field in deletion-enabled tables. No legacy data format rewrite. Ordinary sparse deletes do not copy or rebuild the static secondary index. Reopen validation remains linear in bytes and checkpoint entries.
Tombstones retain previous payload bytes and historical versions; deletion is logical, not secure erasure. This increment itself introduces no batch protocol. The later [coordinated batch implementation](INDEX_COORDINATED_BATCH.md) adds bounded redo-based multi-table writes in managed roots. Layout migration and physical compaction remain separate.

## Tests

TypedDeletionTests exercises primary/external/typed paths, prepared invalidation, no-op delete, reinsert, all-deleted checkpoints, repeated opens, and mismatched layouts with data bytes unchanged. TypedDeletionDifferentialTests compares 400 mixed mutations across eight reopen/checkpoint rounds against a reference live map, including GUID keys, range pages and semi/anti-joins. It also checks 100 sparse deletions on 100k static rows, deep page equality, no static rebuild and less than 512 KB allocated for the post-mutation page.
