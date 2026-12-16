# Sparse replacement/deletion replay

Disk-backed typed query indexes now have a second optional derived sidecar, `<index>.qidx.ranks`, alongside the existing `.blocks` directory. The authoritative v1/v2 checkpoint and table format are unchanged. Memory mode ignores both sidecars.

## Representation and recovery

During full structural validation, record each posting's physical source offset and static ordinal rank in parallel long/int arrays. Sort by offset and check uniqueness (replacing the previous hash set in disk mode). Only after validating the checkpoint's complete order, bounds, unique offsets and payload length, atomically write a fixed-width map of sorted (Int64 offset, Int32 rank) pairs. Header contains magic, version, exact checkpoint payload SHA-256 and posting count; footer is the SHA-256 of the map payload. The file size is 76 + 12 * postings bytes. Missing or damaged map does not affect an append-only compatible directory open.

On reopen, the original checkpoint and source-prefix SHA-256 checks remain mandatory. If a matching block directory exists, collect obsolete primary snapshot offsets below the checkpoint tail. When there are none, keep the previous directory fast path without reading the rank map. Otherwise accept at most min(4096, max(64, postingCount / 256)) stale offset probes. Validate map length, header, checksum and binding to the checkpoint, then binary-search the fixed-width entries on disk. Missing offsets are expected for partial indexes and historical versions no longer included in a checkpoint. Each located rank must be valid and unique; verify the actual posting in its corresponding block has an obsolete source offset. Read a touched block only up to its final requested rank, not the whole checkpoint. Replay only current rows in the physical tail using the existing computed keys and partial predicate, and retain the original live-count checks.

No old key delegates are called for rank lookup. Missing, truncated, incompatible, checksum-invalid or inconsistent map, absent block directory, or excessive stale-offset count falls back to full validation and reconstructs both derived files. Optional writes are best effort; readonly stores remain usable. A stale sidecar from another checkpoint is rejected by payload digest. The metadata is trusted local derived data, not authentication against a writer who can alter files and recompute hashes. No automatic map creation on Checkpoint save; first compatible load after a new checkpoint can build it. Both sidecars can be removed safely.

## Costs and diagnostics

Persistent storage overhead is 12 bytes/posting plus 76 bytes, independent of key width. First full validation temporarily needs 12 bytes/posting for parallel arrays and O(N log N) offset sorting; the arrays are not retained on successful open. Sparse replay reads/hashes the entire fixed-width map, plus original checkpoint and data prefix, so it is not sublinear I/O or a cold-start guarantee. It avoids decoding/sorting all checkpoint key objects and retains only the sparse directory, removal ranks and usual dynamic tail. Threshold is a conservative heuristic, not a measured optimum. Heavy mutation workloads continue on the complete path. `PersistentRankMapLoads` counts successfully accepted loads that used the offset map; `CheckpointVerifiedRows` counts full posting validation only, excluding sparse hit checks and query block decodes.

## Reproducible exploratory measurement

`POLAR_RANK_BENCH=1 dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj --filter FullyQualifiedName~TypedOffsetRankTests --logger 'console;verbosity=detailed'`

300,000 source rows, 240,000 included partial-index postings, 100 changes to old rows (75 replacements, 25 deletions), and an append followed by replacement in the tail. Three sequential pairs on the same data: delete only the derived map for the full validation and regeneration path, then reopen using the regenerated map. Warm OS filesystem, development host, .NET 10 Debug. Timed lazy index load/replay, excluding table open, exact reference counts and several pages checked in both paths. Normal smaller fixture additionally compares all records.

| Path | Samples (ms) | Median (ms) |
|---|---|---:|
| Full decode + directory/map regeneration | 261.98, 242.96, 254.38 | 254.38 |
| Sparse map replay | 22.35, 19.26, 20.90 | 20.90 |

12.17x median ratio in this run, not a guaranteed production speedup or isolated comparison against the previous implementation (the baseline includes regenerating the map). Map size 2,880,076 bytes. Tests include partial membership transitions, repeated tail replacement, historical offsets after checkpoint, corrupt/foreign/truncated sidecar, missing sidecar, high-change fallback and authoritative checkpoint corruption. No Factograph production archive touched.

Full regression: 457/457 tests passed.
