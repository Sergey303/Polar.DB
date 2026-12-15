# P2/D2 increment: persistent append-only typed index checkpoints

Status: initial optional derived index checkpoint and tail replay; not a durable transaction protocol. Updated implementation for version history and v2 sidecars: [replacement increment](INDEX_DYNAMIC_REPLACE.md). The rest of this document describes the original append-only v1 increment. See [dynamic contract](INDEX_DYNAMIC_CONTRACT.md).

## API

```csharp
var index = table.Index("gallery");
index.Checkpoint();  // explicit consolidation and atomic sidecar publication
// Later: reopen the table with the same schema and index definition.
var page = reopened.Index("gallery").Equal("organization").Page(10000, 40);
```

The existing lazy index remains unchanged when no checkpoint exists. Checkpoint() consolidates static and dynamic postings under the owning gate and writes a complete derived sidecar (.qidx, SHA-256 of index name as filename). No automatic checkpoint per append, no changes to existing data/schema/primary-index formats. Rebuild() still rebuilds RAM only; Checkpoint() is explicit disk publication. IndexStorageDiagnostics.CheckpointLoads and ReplayedRows distinguish successful checkpoint loading from StaticBuilds. A checkpoint or RAM rebuild does not change the logical table revision.

## Format and validation

Versioned binary header: magic, format version, index/schema/comparator fingerprint, static row count, logical source tail, SHA-256 of source payload through that tail (excluding mutable count header). Followed by sorted typed keys and offsets, then SHA-256 of the entire preceding sidecar. Supported keys: int, long, bool, Guid, string. Fingerprint encodes field order, CLR and storage types, index name and directions. Validate digest, definition, source prefix, count/tail bounds, unique valid-range offsets, strict key order and exact file length. Digests protect against accidental damage or mismatched source, not an adversarial writer with permission to forge files.
Write a unique temporary file, flush it to disk, then atomically replace the final filename. Ignore abandoned temporary files. The source sequence is flushed through its existing API before checkpointing. If writing fails before publication the prior sidecar remains usable. This does not assert power-loss durability of the directory entry or data transactions.

## Opening and recovery

On first use of a named index, load and validate its sidecar; replay only physical rows after its source tail into sparse dynamic postings. Require current rows, expected count and exact final tail; reject known stale primary snapshot rows (append-only assumption). Missing, incompatible, corrupted or foreign sidecar falls back to full index build from the authoritative sequence. Index load never repairs or modifies source rows. No automatic overwrite of a rejected sidecar until the caller checkpoints explicitly.
Reopen may perform O(N) byte I/O for source-prefix validation and sidecar loading, and O(N) memory for the static array and validation. Existing DbSet startup also rebuilds the primary map. The saving is avoiding deserialization and re-sorting of static rows by the secondary index, not O(D)-only total open time. Ordinary warm lookups still use sparse rank corrections. Persistent rank lookup directly from disk, shared checkpoint identity without full prefix hashing, and bounded-memory index validation are future work.

## Verification

TypedQueryCheckpointTests: six cases including repeated reopen/tail replay, explicit reconsolidation, typed mixed keys, wrong index direction, corrupt/truncated sidecar, copied sidecar from unrelated data, empty checkpoint and ignored interrupted temporary file. Existing sparse/index composition tests remain applicable. These are derived-cache integrity tests; do not claim crash-atomic durable writes, full failure injection, dynamic update/delete, coordinated batch journal, or multi-table atomic generation publication. Those remain P2/D2/D3 gates.

## Optional disk-backed mode

See [disk-backed query indexes](INDEX_DISK_BACKED.md) for bounded static key blocks, streaming checkpoint writing and unchanged v1/v2 format. Full verification is still performed on open.
