# Dynamic index contract v1

Normative target amendment to [INDEX_QUERY_CONTRACT.md](INDEX_QUERY_CONTRACT.md).
Status: design, not a claim of implemented durability or transactions. Baseline: 56ba53b / 7f398b5.
Preserve USequence, UKeyIndex, UIndex and their existing file formats and API behavior.

## 1. Logical state and identity

Let G be a validated static checkpoint and r a committed logical revision at or after G.
For each index I, define I(r) = (I(G) minus Removed(r)) union Added(r).
An index occurrence consists of the normalized index key tuple, stable row identity and occurrence identity when necessary; the physical offset is a revision-scoped locator, not identity. The primary-key map resolves the latest live row or tombstone. Equal logical index keys on different rows are distinct occurrences.
Removed is a set of invalidated static occurrences, Added is the set of current post-checkpoint occurrences. Historical intermediate delta versions must not appear in the logical index. Repeated replacement of the same key supersedes the previous delta; deleting a newly added row removes its delta occurrences without adding a fictitious static removal.
A row may have zero, one or many occurrences per index. Deduplicate identical postings according to the declared index definition. Selection membership and Count remain distinct row identities; a posting count is not a row count for multivalued indexes.

## 2. Mutation semantics

For a logical row change from old to new, obtain the old visible version before publishing the new version. Let P_I(v) be the index postings of version v, empty for a tombstone or a row outside index coverage.
- Insert: absent -> live. Publish primary version and P_I(new).
- Replace: live -> live, same logical primary key. Suppress P_I(old), publish P_I(new); preserve logical identity even when all index keys change.
- Delete: live -> tombstone. Suppress old postings, publish no live postings.
- Reinsert: tombstone -> live. New revision, same logical key; old versions stay hidden.
- Change primary key: explicit delete+insert within one committed batch, not an implicit replacement.
- An unchanged secondary key still needs a current row locator or version-aware indirection; never return obsolete payload. Applicability changes and multi-value additions/removals are handled by P_I(old) vs P_I(new).
Validate key codecs, uniqueness constraints, applicability and all dependent posting changes before committing. Append-only DbSet.Add/AddRange keep their existing duplicate-key rejection. Future Replace/Delete/Upsert APIs are explicit additions, not changes to Add semantics.
Physical history can remain in USequence. Logical deletion does not mean secure erasure or physical reclamation.

## 3. Two-part physical implementation

Static: immutable sorted key+locator arrays or existing UIndex ordered offsets, bound to checkpoint G. Dynamic: primary latest-version map, ordered added-posting structure, removed-static posting/rank set, revision metadata. Maintain ordered search of additions without linear scans of all history; a small sorted delta prepared lazily is acceptable, a balanced tree or sorted runs are alternative strategies.
Current UIndex lazily sorts dynset and filters stale versions; RankCorrectionIndex constructs sparse deletions and insertion boundaries using current primary-key changes. Reuse or generalize it after equivalence tests. Existing ExternalKeyIndex scans dynamic entries for equality. Baseline 7f398b5 typed QueryIndex lazily merged the full array O(N+D) after append. The [D1 append-only implementation](INDEX_DYNAMIC_APPEND.md) now maintains separate static and delta arrays with sparse insertion ranks. The later [replacement increment](INDEX_DYNAMIC_REPLACE.md) adds sparse removal of superseded versions and replay. [Explicit opt-in deletion](INDEX_DYNAMIC_DELETE.md) now supports tombstones and reinsertion. Coordinated batches and legacy migration remain open.
Mandatory: no unconditional O(N) array copy/rebuild/scan on a small mutation or the first subsequent indexed lookup/page. A deliberate compaction or a query whose semantics require a full scan is different; Explain must identify it. For sparse changes, maintain delta-proportional metadata, not a new rank map of all N rows.
All access paths, including covering key projection, must apply latest-version/tombstone validity. Reading raw static postings without this test is not an allowed query result.

## 4. Search, order, count and pages

Equal/IN/prefix/range query both components in compatible key order, suppress stale static entries, deduplicate by logical identity. Bound search on static and dynamic sorted keys separately. Intersect/Union/Except/ProjectKeys/SemiJoin/AntiJoin operate on the current logical selection at one read revision, never raw physical arrays.
For a single-valued ordered index, define rank corrections: sorted unique removed static ranks; inserted current postings at binary-searched static boundaries under the complete comparator (including stable tie-breaker). Unchanged runs are segments. Prefix sums of live segment lengths map logical rank to static rank or dynamic posting. Range count/rank is computed from both bounds and corrections; missing values and ties retain declared order semantics.
For sparse D changed keys/occurrences, preparation targets O(D log N + D log D), O(D) auxiliary metadata, subject to key decoding and old-snapshot tie lookup; a legacy tie scan/fallback must be reported. Prepared rank access targets O(log(D+1)+K) for K returned occurrences. Static direct rank access O(K) after bounds. Do not claim exact row rank/count from posting ranks for multivalued indexes or arbitrary residual/ACL filters; dedup and prepare those selections first.
Rebuild corrections after relevant mutation or incrementally patch them with equivalent results. Cache by index definition, static checkpoint and logical revision. Warm repeated pages of the same prepared arbitrary selection use O(K) row references without re-sorting, joining or scanning skipped rows. A relevant change invalidates that prepared selection initially; incremental maintenance of arbitrary join/group results is optional later, not a condition for fresh base-index queries.
Grouping and aggregates use live rows and visible values only. A changed group key moves membership; repeated postings do not multiply counts. Do not promise constant-time arbitrary aggregates after writes.

## 5. Read and write consistency

Initial D3 implementation: [coordinated batches](INDEX_COORDINATED_BATCH.md). Managed roots support bounded redo-based commits; full power-loss certification and Factograph integration remain open.

A database read token identifies (generation, committed batch revision, table revision vector, index definition versions). All base tables, secondary indexes and cross-table operations participating in a query must be consistent with that committed cut. A checkpoint ID alone is insufficient when dynamic changes exist.
Initial mutable design: one coordinated writer, canonical lock order, bounded read operations under a gate or verified revision vector; no long-lived MVCC claim. A request reads one committed revision or retries/fails explicitly. Materialize page under the validated read scope; no lazy cursor escapes mutable streams.
Prepared token binds all dependencies, including query parameters and externally supplied visibility version. Initially invalidate on any participating table's mutation (conservative). No page from old ordering may hydrate current payload at another revision. Unrelated-table changes need not invalidate if dependency closure is complete. Across requests, stale token -> explicit refresh required. Future pinned snapshots require retained versions and proven isolation.
An atomic logical batch may affect several tables and indexes. Publish all version maps/postings/revisions together after validation and durability, or leave old logical state readable; partial visibility is forbidden. Existing USequence append and DbSet gate are single-table mechanisms, not a cross-table transaction. Until the new batch protocol is implemented and tested, retain immutable generation publishing for multi-table changes.

## 6. Journal, checkpoint and recovery

Initial append-only checkpoint implementation: [typed index checkpoints](INDEX_QUERY_CHECKPOINT.md). The [replacement increment](INDEX_DYNAMIC_REPLACE.md) extends checkpoints to version history. [Explicit opt-in deletion](INDEX_DYNAMIC_DELETE.md) extends the versioned replay. Coordinated committed batches remain future work.

The authoritative committed data history and batch commit metadata must suffice to reconstruct every derived index. A mutable implementation needs a durable batch journal/commit boundary (or equivalent atomic protocol) with batch ID, affected table identity, version/offset information, checksum/length and committed revision. Specify ordering and flush guarantees before exposing mutable multi-table API. Acknowledged durable commit must survive reopen; an incomplete batch must not become visible. Physical append records beyond commit boundary cannot be treated as committed merely because their bytes exist.
Existing USequence.Refresh loads persisted index checkpoint and replays sequence tail when valid, otherwise rebuilds. Reuse this approach but replay only committed changes for new coordinated batches. Recovery is idempotent; duplicate replay must not duplicate postings or resurrect deleted rows. Verify generation, schema/index fingerprints, checkpoint revision, file lengths/checksums, locator bounds and journal coverage. Invalid derived state -> rebuild from authoritative committed data or fail explicitly; do not serve silently inconsistent data.
Build/compact static indexes against a captured committed revision in staging storage. Validate and durably publish manifest atomically; mutations after the captured revision remain in delta or are replayed before publishing the new read cut. Do not drop their journal. Failed compaction retains last valid checkpoint and committed tail. Old files remain until readers no longer need them.
Index compaction consolidates postings; data compaction reclaims physical versions and remaps locators. Separate operations with distinct recovery tests. Truncate journal only when every dependent checkpoint and recovery/reader requirement permits it. No automatic destructive migration of legacy formats.

## 7. Policy and diagnostics

Small delta must remain cheap; large accumulated delta may trigger explicit maintenance. Choose thresholds based on changed keys, posting count, stale ratio, memory, query latency and replay length, not a fixed global percentage without measurement. Provide manual rebuild/compaction and observable reason, duration, work and failure.
Explain/diagnostics report static and dynamic candidate counts, distinct changed keys, removed/added occurrences, stale skips, rank-correction build/reuse, row/key decodes, bytes read/written, batch and checkpoint revision, fallback/full merge and invalidation reason. Distinguish first query after change, warm query, compaction and reopen.
Implement in phases: D0 reference/static+delta semantics; D1 typed delta lookup and rank integration; D2 durable checkpoint and committed replay; D3 coordinated multi-table batches and fault tests; D4 Factograph incremental integration. D1 may start with append-only typed API, but replacement/deletion must pass D2/D3 semantics before promoting mutable production use. See [acceptance gates](INDEX_QUERY_ACCEPTANCE.md).
