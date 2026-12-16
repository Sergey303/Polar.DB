# Persistent sparse checkpoint directory

Disk-backed query indexes can reuse a small derived sidecar named `<index>.qidx.blocks`. The existing v1/v2 checkpoint and source-table formats do not change. Memory mode ignores the sidecar. No new public configuration is required beyond the existing disk-backed index option.

## Validation and lifecycle

Every checkpoint open still hashes the entire checkpoint payload, checks its stored SHA-256, validates definition, row counts and source tail, and verifies the source data prefix hash. Without a valid directory the loader decodes every posting, checks strict order, offset bounds and uniqueness, and collects stale ranks. Only after this complete structural validation does it write a directory. The optional sidecar is published through a unique temporary file and atomic replacement. Read-only paths and optional I/O failures do not prevent normal checkpoint loading.

The versioned directory stores the exact checkpoint payload digest, posting count, block size, byte offsets and first posting of each block. Its own SHA-256 and layout, block count, monotonic offsets and fence order are checked. A matching valid sidecar permits reuse of the previous structural validation for the identical hashed payload, avoiding a fresh full posting decode and uniqueness hash set. This is derived metadata in a trusted local store, not authentication against a malicious writer who can rewrite files and recompute checksums. Do not treat an untrusted externally supplied sidecar as independently authenticated. Missing, corrupt, incompatible and old-generation sidecars fall back to a complete validated scan. Checkpoint writes remain unchanged; a new payload gets its directory on the first successful disk-mode load, not during checkpoint save. No source data modification or new query cache.

A directory shortcut is used only if no stale primary offsets precede the checkpoint tail. Append-only tail replay is unchanged. Replacements/deletions that can affect existing postings use the full validated scan to reconstruct removed ranks; this conservative path can also be used when historical stale offsets are no longer present in the checkpoint. The sidecar does not contain a complete offset-to-rank map. Interrupted temporary files are ignored. Empty indexes have a valid zero-block directory.

Cold open still reads and hashes the full checkpoint and source prefix, so it is not logarithmic or independent of disk bandwidth. The shortcut reduces decoded postings, transient allocations and structural-validation work, not those hash reads. The resident directory holds one fence and one file position per 128 postings. A published generation may receive this derived sidecar when opened in disk mode; a read-only generation can still be opened using the full path.

## Diagnostics

`PersistentDirectoryLoads` counts successfully accepted checkpoint loads that reused the sidecar; `CheckpointVerifiedRows` counts full posting decodes during successfully accepted checkpoint loads. Neither counter includes per-query block decodes or external builds. A fast-path zero does not mean the file was not checksummed.

## Exploratory comparison

`TypedBlockDirectoryTests.LegacyDirectoryIsPersistedAndReusedWithAppendTail` builds a memory-mode checkpoint and opens it in disk mode four times. With `POLAR_DIRECTORY_BENCH=1`: 300,000 source rows, 240,000 partial-index postings, 1875 blocks. Same file and correct deep page/range results on all opens. One initial full validation, three subsequent directory loads, warmed OS filesystem (no cache drops), .NET 10 Debug on the development host.

| Open | Full posting decodes | Index load (ms) |
|---|---:|---:|
| First (including sidecar creation) | 240000 | 441.39 |
| Subsequent 1 | 0 | 15.32 |
| Subsequent 2 | 0 | 15.49 |
| Subsequent 3 | 0 | 11.95 |

Median repeat load 15.32 ms, approximately 28.8x versus initial validation + creation in this sequential exploratory run. The directory still decodes 1875 fences. These are lazy index load timings, excluding table open; not a cold-device or production latency guarantee. The first measurement includes the optional sidecar write and JIT effects.

Tests cover legacy format, append-only tail, empty checkpoints, stale/missing/truncated/checksum-damaged directory, changed checkpoint, replacements/deletions and corruption of the authoritative checkpoint with a directory present. Reproduce:

```sh
POLAR_DIRECTORY_BENCH=1 dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj \
  --filter FullyQualifiedName~TypedBlockDirectoryTests --logger 'console;verbosity=detailed'
```

Full regression: 452/452 tests passed.
