# D3 increment: coordinated typed write batches

Implemented first coordinated redo protocol over typed USequence tables. See [dynamic index contract](INDEX_DYNAMIC_CONTRACT.md). Scope: exclusive managed root, bounded synchronous single-process writer, process-interruption recovery; not full ACID/MVCC or power-loss certification.

## API

```csharp
using var db = new CoordinatedDatabase(root);
var resources = db.OpenTable<Resource>(o => o.Name("resources").UseKey(x => x.Id).EnableDeletion());
var properties = db.OpenTable<Property>(o => o.Name("properties").UseKey(x => x.Id).EnableDeletion());
db.BeginBatch()
    .Replace(resources, updatedResource)
    .Delete(properties, obsoletePropertyId)
    .Append(properties, newProperty)
    .Commit();
long revision = db.CommittedRevision;
Guid identity = db.DatabaseId;
```

Use an empty root for initial creation, then reopen the same managed root through CoordinatedDatabase. An exclusive lease is held until disposal. Each table is opened once per owner. New clients reject ordinary DbSet opening at the managed root and reject direct writes to managed tables; use a batch even for one mutation. Existing ordinary table roots and APIs remain unchanged. Do not open managed storage with older binaries, raw USequence, an independent writer, path aliases or external file modifications. These are trusted local directories, not a security boundary. No automatic migration of old databases.

A batch is single-use, accepts at most one mutation per normalized key in a table, and is capped at 100,000 mutations, 1,024 tables and a 64 MiB serialized journal. Delete requires a live key and deletion-enabled schema (unlike standalone no-op delete). Invalid mutations fail before publication; preparation can flush already-existing data but cannot append the new batch. The batch builder and table lifetime are not concurrent-use APIs. Record getters/constructors must not reenter the engine. Checkpoints of derived indexes remain available.

## Protocol and consistency

1. Acquire the database writer gate and all participating table gates in their canonical process-wide order. Prepare and validate all rows, previous live versions, key constraints and serialized payloads.
2. Flush each source sequence header/data. Capture its physical count and tail, schema digest, SHA-256 of up to 64 KiB immediately before the append boundary, and exact bytes of the intended append.
3. Write a checksummed bounded binary journal containing the database UUID, next revision and all table entries. Flush the temporary file to disk and rename to pending-batch.v1. Publication is the logical commit decision (redo, not undo).
4. Apply each table's changes under all held gates, increment its in-process query revision once, update current primary/secondary postings and live counts, and flush source data durably through FileStream.Flush(true). Sparse rank preparation remains lazy.
5. Persist the checksummed database revision file with the new revision and remove the completed journal. Release gates. Readers of participating tables see the pre- or post-batch state, not partial application. A prepared selection involving any changed table is invalidated. An unchanged table's prepared selection remains valid. Independent sequential read calls are not a multi-request snapshot.

After publication, an exception poisons participating table gates and the database coordinator. Reads and writes on affected tables fail rather than showing partial state. The operation is committed in the journal but completion may be uncertain to the caller; dispose and reopen, do not blindly retry it. If the journal was never published, mutations are not applied. DatabaseId and CommittedRevision bind the durable database state; the revision is monotonic for explicit nonempty batches. Per-table query revisions remain process-local.

## Recovery

The constructor acquires the lease and finishes recovery before opening any table. It checks journal checksum, root UUID, revision (next or already published), schema hashes, source boundary and exact existing suffix bytes for every entry before modifying any. A matching partial suffix is extended by only the missing bytes and the physical count header is restored. Flush data, publish revision, then remove journal. Repeating after a crash at the completion boundary does not append duplicate versions. Existing sequence/primary/secondary checkpoint logic replays or rebuilds derived state on open. An invalid journal, mismatched source or obsolete/foreign revision blocks opening; never silently discard a committed journal. A temporary unpublished journal is ignored. Initialization interrupted before a complete root marker/revision may require manual inspection of the still-empty root.

The journal is a commit-intent file, not an indefinitely retained history. Only the affected append payloads and boundary metadata are written; there is no full database copy per batch. Recovery verifies the suffix and bounded boundary, not arbitrary historical byte corruption. Existing index reopen still has its documented linear verification cost. Directory-entry fsync and guarantees under power loss/filesystem/controller failure are not established by FileStream.Flush(true); no distributed transaction with FOG, cross-process read snapshots, compaction during commit, atomic migration, arbitrary concurrent external writers or full crash-fault certification is claimed. Production mutable Factograph integration remains gated by its own FOG/index reconciliation and workload testing.

## Verification

CoordinatedBatchTests and CoordinatedBatchRecoveryTests: validate all tables before journal, no-op failure preserves prepared query, rejection of direct/duplicate ownership, mixed insert/replace/delete, concurrent joined reader held until batch completion, injected failure after journal publication, after each table and after revision publication, recovery with partial physical record, repeated replay without duplication, checksum damage, unexpected tail, foreign/obsolete journal, ignored temporary journal. Faults are deterministic in-process injections plus simulated partial physical writes, not abrupt power interruption.
