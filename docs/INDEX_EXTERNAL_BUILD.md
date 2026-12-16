# Bounded external build of typed disk-backed indexes

Disk-backed typed query indexes now use external sorting for their initial build and explicit rebuild, including a rebuild after a missing or invalid checkpoint. The in-memory index mode retains its existing in-memory sort. Both table-wide and named disk-backed options select the same build strategy.

## Algorithm and limits

Scan live source rows using the existing key reader and partial predicate. Sort at most 4096 postings at a time using the same comparison as the in-memory index (including ordinal strings, field directions, and offset tie breaker). Write a temporary sorted run using the existing key codec. Merge runs through a priority queue, opening at most 16 input streams at once, with additional passes when necessary. The final merge constructs an immutable scratch-file backing with the existing sparse directory and fence keys. No full posting array is retained. The final backing is usable for bounds, pages, covering projection and sparse updates immediately.

The scratch backing is not a durable checkpoint. Explicit Checkpoint still streams the current live postings into the existing checksummed v2 format and atomically replaces the checkpoint. Old prepared snapshots can retain the old scratch backing until released or the table is disposed. File handles are tracked independently of weak references to decoded backings; replacement prunes handles of collected backings and table clear/dispose closes every remaining handle deterministically. Scratch files are created beside the index, uniquely named per build. Intermediate runs are removed on success or normal exception; the final scratch file is delete-on-close. A process or machine crash can leave orphan scratch files; they are not read as checkpoints and automatic orphan collection is not implemented. A disk-backed rebuild requires write access and sufficient temporary space on the table volume. Failures propagate rather than silently materializing the complete index.

The 4096 limit is a posting count, not a strict byte limit. Variable-length keys, source scans, run filenames, directory/fence keys (one per 128 postings), dynamic corrections, and file buffers consume additional memory. The merge holds at most 16 queued head postings plus the current output posting. The algorithm does not bound the primary/external key indexes or the checkpoint verification offset set. Temporary I/O and sorting can cost more time than RAM sorting. No persistent format change, no cache of prepared query results.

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
