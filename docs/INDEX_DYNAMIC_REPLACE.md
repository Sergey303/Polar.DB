# D1/D2 increment: replacement of typed rows

Implemented target increment of [dynamic index contract](INDEX_DYNAMIC_CONTRACT.md).
Scope: single-table logical replacement; no deletion marker, multi-table batch journal, or crash-atomic transactions.

## Public contract

`DbSet<T>.Replace(T value)` requires an existing primary key. Missing key throws KeyNotFoundException; Append/AddRange still reject duplicate keys. No implicit upsert or primary key rename. Validation precedes mutation and revision advance. A replacement appends a new physical version and suppresses its previous version; Count, All, primary lookups, external-key lookups and typed query selections represent live rows. Prepared queries involving the table fail after a successful mutation. Previous version bytes remain; this is not secure deletion or compaction. Older typed implementations assumed physical count was live count, so do not open a table with replacement history using an old append-only client.

## Sparse removal

Resolve the old live locator through the primary index before appending. For every built typed index, remove an obsolete dynamic posting by its offset in the dynamic dictionary, or locate an obsolete static posting by binary search of its full old key and offset. Store the latter rank in a sparse set. The shared low-level RankCorrectionIndex now merges the sorted insertion boundaries with unique sorted removed ranks. Range bounds subtract the number of removed ranks before the bound and add the delta bound. A page visits only its live segments. Covering projections and composition use the same corrected snapshot.
Repeated edits of a dynamic row replace its posting rather than accumulating obsolete entries. For D additions/removals, preparation remains proportional to sparse changes (O(D log N + D log D)), and page cost is O(log(D+1)+K), excluding decoding/I/O. IndexStorageDiagnostics.RemovedStaticRows exposes the suppressed positions. StaticRows is the original physical array size, not the live static count.
Existing comparator uses offset as the final tie-breaker. To guarantee stable logical identity order across replacement, include the primary key explicitly as the last compound field; changing default legacy tie behavior requires a versioned ordering migration.

## Persistence

Checkpoint format v2 records both physical source count and live entry count; v1 append-only sidecars remain readable. Reopen validates prefix/digest/definition as before. Primary index is rebuilt by existing table startup, supplying its stale physical offsets; static checkpoint entries are matched against this set and only current tail rows enter delta. ReplayedRows counts physical tail rows visited, including obsolete versions. Live-count agreement is mandatory before accepting the checkpoint. A newly initialized index after a replacement in the same open session conservatively builds from the current source rather than trusting a checkpoint plus an incomplete stale snapshot.
Explicit checkpoint consolidates current live entries, preserving historical data in the source. Reopen still reads the source prefix and sidecar; no O(D)-only startup promise. Existing data/schema format unchanged. Checkpoint failure does not imply rollback of source operations.

## Failure boundaries and remaining work

Existing append recovery rebuilds primary/secondary indexes after an attempted append fails; the original operation may already have changed physical data. No committed batch protocol, power-loss guarantee, concurrent independent writer support or atomic FOG integration is asserted.
Deletion needs an explicit, schema-versioned tombstone representation; no reserved key, empty string or numeric sentinel will be introduced implicitly. A future delete/reinsert path must integrate primary live counts, external indexes, sparse removal, persistent replay and old-reader compatibility before release.

## Verification

TypedReplaceTests covers repeated replacement, unchanged indexed key with new payload, external-key and primary lookup, stable counts and stale prepared tokens, missing key and duplicate append, v2 checkpoint/tail replay across reopen and reconsolidation, and 100k-row reference comparison after 100 random replacements with first post-mutation page allocation below 512 KB. Existing append and persistence tests remain unchanged.
