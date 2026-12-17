# Bounded external build of typed disk-backed indexes

Disk-backed typed query indexes now use external sorting for their initial build and explicit rebuild, including a rebuild after a missing or invalid checkpoint. The in-memory index mode retains its existing in-memory sort. Both table-wide and named disk-backed options select the same build strategy.

## Algorithm and limits

Scan live source rows using the existing key reader and partial predicate. Sort at most 4096 postings at a time using the same comparison as the in-memory index (including ordinal strings, field directions, and offset tie breaker). Write a temporary sorted run using the existing key codec. Merge runs through a priority queue, opening at most 16 input streams at once, with additional passes when necessary. The final merge constructs an immutable scratch-file backing with the existing sparse directory and fence keys. No full posting array is retained. The final backing is usable for bounds, pages, covering projection and sparse updates immediately.

The scratch backing is not a durable checkpoint. Explicit Checkpoint still streams the current live postings into the existing checksummed v2 format and atomically replaces the checkpoint. Old prepared snapshots can retain the old scratch backing until released or the table is disposed. File handles are tracked independently of weak references to decoded backings; replacement prunes handles of collected backings and table clear/dispose closes every remaining handle deterministically. Scratch files are created beside the index, uniquely named per build. Intermediate runs are removed on success or normal exception; the final scratch file is delete-on-close. A process or machine crash can leave orphan scratch files; they are not read as checkpoints and automatic orphan collection is not implemented. A disk-backed rebuild requires write access and sufficient temporary space on the table volume. Failures propagate rather than silently materializing the complete index.

The 4096 limit is a posting count, not a strict byte limit. Variable-length keys, source scans, directory/fence keys (one per 128 postings), dynamic corrections, and file buffers consume additional memory. Run filenames are computed from pass/run numbers instead of retained in a growing list. The merge holds at most 16 queued head postings plus the current output posting. The algorithm does not bound the primary/external key indexes or the checkpoint verification offset set. Temporary I/O and sorting can cost more time than RAM sorting. No persistent format change, no cache of prepared query results.

## Diagnostics and verification

ExternalBuildRuns, ExternalBuildMergePasses and ExternalBuildPeakRows report the most recent successful external build of that index instance. PeakRows counts the sort batch, not all process allocations. ResidentStaticRows reports decoded blocks, excluding fence keys. StaticBuilds and CheckpointLoads retain their earlier meanings.

TypedExternalIndexBuildTests checks exact full covering order against the in-memory implementation with variable-length normalized strings, descending keys, a partial predicate, multiple merge passes, checkpoint/rebuild snapshot lifetime, and reopening without recomputing keys. An injected key failure after one completed run verifies cleanup, no checkpoint publication and successful retry. The ordinary disk-index tests also exercise replacements, deletions, corruption fallback and recovery.

Exploratory opt-in run on the development host (.NET 10 Debug), 300,000 source rows, 257,142 included postings, same source and exact key order:

| Metric | RAM | External |
|---|---:|---:|
| Initial build time (single sequential run, ms) | 1366.15 | 2273.56 |
| Resident static postings immediately after build | 257142 | 0 decoded + 2009 fences |
| Initial sorted runs | — | 63 |
| Merge passes including final merge | — | 2 |
| Maximum sort batch rows | — | 4096 |

These are structural bounds and a single exploratory time comparison, not RSS measurements or a latency guarantee. The test runs on 80,000 source rows normally; use `POLAR_EXTERNAL_BUILD_BENCH=1 dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj --filter FullyQualifiedName~TypedExternalIndexBuildTests --logger 'console;verbosity=detailed'` for the larger fixture.

Full regression: 446/446 tests passed, including deterministic temporary-file cleanup after collected snapshots.


## Immutable run I/O optimization

The merge captures each run's byte length once when opening it, then compares
the logical position to that cached boundary. The posting decoder receives an
explicit end position, including when reading checkpoint payloads, sidecars and
cached index blocks. String lengths and posting ends are validated against that
boundary; cached blocks must end exactly at the next block boundary or the
end of the posting payload (before the checkpoint digest). The binary key
encoding, checkpoint version and sidecar formats remain unchanged.

Reproduce the mixed-key external merge benchmark:

```sh
POLAR_EXTERNAL_IO_BENCH=1 POLAR_EXTERNAL_IO_ROOT=/workspace dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --filter FullyQualifiedName~TypedExternalMergeIoTests --logger 'console;verbosity=detailed'
```

100,000 postings with string, int, long, bool and Guid keys; two runs per
version, 25 initial runs and two merge passes. Full result compared to RAM
reference including all fields. Times on the mounted host filesystem:

| Operation | Before round 1 | Before round 2 | After round 1 | After round 2 |
| --- | ---: | ---: | ---: | ---: |
| Build (ms) | 39306.83 | 41630.32 | 1042.05 | 699.87 |
| Scan and verify (ms) | 9612.58 | 11164.44 | 1080.27 | 352.19 |

The result is filesystem-specific, not a universal performance guarantee.
The decoder regression also asserts that decoding against a known payload
boundary does not query stream length and rejects overrun. The directory
and fence memory costs of the permanent index itself remain unchanged.

### End-to-end mounted-volume check

The opt-in million-row TypedDiskSelectionScaleTests fixture also completed
with both database and scratch rooted at /workspace. It builds two named
disk-backed indexes, checkpoints them, prepares a range difference and orders
500,000 matching rows by the second index. Setup (including insertion and
checkpointing) took 10.49 s; query preparation 7.13 s. The three independent
50-row page checks took 18.35, 16.60 and 17.58 ms. Sampled RSS increased from
277.44 to 289.50 MiB during preparation; final offset payload 4 MB. Earlier
all-mounted run was stopped during initial index building, so no paired
end-to-end speedup is claimed. Full Release regression: 479/479 passed;
mixed-key benchmark and million-row fixture also passed with opt-ins enabled.
