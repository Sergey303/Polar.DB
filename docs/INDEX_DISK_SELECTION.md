# Disk-backed prepared offset selections

Use the explicit, synchronous mode for large intermediate sets:

```csharp
using var prepared = db.Index("entity").Equal("person")
    .Intersect(db.Index("cassette").Equal("A"))
    .OrderByIndex("gallery")
    .PrepareDiskBacked(scratchDirectory, cancellationToken);
long total = prepared.Count();
var page = prepared.Page(100_000, 50);
```

The scratch directory must exist and be writable; null uses the OS temporary directory.
The returned selection owns its final temporary file and must be disposed. Consumed intermediate offset files are disposed immediately after their replacement
is fully written. Remaining files are disposed on preparation exit, including cancellation or exceptions.
A contiguous range already in the requested order needs no scratch offset file.
The result is revision-bound exactly like Prepare(), not a persistent cache/checkpoint.

## Algorithms and resources

- Fixed-width signed 64-bit offsets; final file payload is 8 bytes per matching row.
- A 512-offset read block supports direct deep page access.
- In/OR and set operands are deduplicated and sorted by physical offset using
  FixedRunSorter (4096-entry runs, merge fan-in 16).
- Intersect, Union and Except merge sorted offsets; same-snapshot intersections
  still use the range fast path.
- Named order sorts offset/rank postings externally and rejects uncovered rows.
  Sparse selections probe the rank of each candidate. Dense selections scan the
  named index sequentially, sort its offset/rank postings by offset, merge against
  selected offsets and externally restore rank order. The initial heuristic uses
  the scan for at least 12.5% coverage on disk indexes and 50% on memory indexes.
- A full scan with no complete named index writes offsets directly to scratch.
- Existing index storage configuration is independent: use disk-backed query indexes
  as well if the underlying static index should not reside in RAM.
- Scratch sorting uses fixed-width 8-byte offsets and 16-byte offset/rank
  postings, without run-name lists, fence keys or block directories. The
  sorter computes run names from pass and run numbers and reuses up to
  sixteen input buffers plus one sort/output buffer of 4096 records each.
  That is at most 544 KiB or 1088 KiB of array payload per sorter respectively.
  The final sequential run reader adds 1024 records while enumerating.
  Other memory (index snapshots, query composition, input keys, managed
  runtime and OS filesystem cache) is outside this per-sort bound.
- Intermediate offset files are released as operations consume them; peak
  scratch usage still exceeds the final payload during external sorting.
  No quota or crash scavenger yet.
- Diagnostics expose the final order strategy, early-release count and peak
  simultaneously owned offset-file payloads (not all sorter files or process RAM).
- Cancellation is cooperative in the spill scan, sort and merge; underlying lazy
  index initialization is not independently cancellable by this API.

SemiJoin/AntiJoin support checkpoint-compatible keys in disk preparation. An external sort orders both sides by key and places right witnesses before left rows for each equal key; a single streaming witness detects membership without a right-key hash set. Right duplicates do not multiply left rows. Related-order prepared views use the disk projection path described below; persistent result caches remain separate work.
The public API is additive and the persisted table/index formats are unchanged.


## Exploratory order benchmark

Run with the repository's .NET SDK:

```sh
POLAR_DISK_SELECTION_BENCH=1 dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --filter FullyQualifiedName~TypedDiskSelectionBenchmarkTests --logger 'console;verbosity=detailed'
```

Before the fixed-width sorter was introduced: 50,000 rows, deterministic permuted score, warm filesystem, one warmup and
three alternating measured pairs per density and storage mode. Both strategies
must return the same count and order checksum. Medians in milliseconds:

| Selected | RAM probes | RAM scan | Disk probes | Disk scan |
| ---: | ---: | ---: | ---: | ---: |
| 100 | 0.85 | 94.48 | 2.32 | 48.43 |
| 6,250 | 36.62 | 96.49 | 97.88 | 66.29 |
| 25,000 | 146.73 | 117.57 | 531.66 | 113.00 |
| 45,000 | 127.44 | 121.76 | 728.72 | 161.35 |

For 25,000 disk-index candidates, thread allocation fell from 415.16 MiB
to 31.08 MiB. This is cumulative managed allocation, not peak live heap
or process RSS. Results are machine/workload-specific; thresholds are heuristics.


## Fixed-width sorter scale check

```sh
POLAR_FIXED_SORT_BENCH=1 dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --filter FullyQualifiedName~TypedFixedSortBenchmarkTests --logger 'console;verbosity=detailed'
```

Synthetic permutation of physical offsets; verify every output, count and
checksum. Includes sort and sequential enumeration, one measured run per
size/implementation on the same host; not a full database workload.

| Rows | Old ms | Fixed ms | Old allocated MiB | Fixed allocated MiB |
| ---: | ---: | ---: | ---: | ---: |
| 100,000 | 183.25 | 57.25 | 23.45 | 0.58 |
| 1,000,000 | 1644.71 | 370.82 | 232.36 | 0.88 |
| 10,000,000 | not measured | 2009.36 | not measured | 3.94 |

At 10 million rows: 2442 initial runs, three merge passes, maximum
4096 sort/output rows and 16 merge readers. Allocation counts are cumulative,
not peak process memory. Files are temporary and native-endian; no persisted
database or checkpoint format changes.

## Million-row prepared selection

```sh
POLAR_DISK_SELECTION_SCALE=1 POLAR_FIXED_DB_ROOT=/tmp POLAR_FIXED_SCRATCH_ROOT=/workspace dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --filter FullyQualifiedName~TypedDiskSelectionScaleTests --logger 'console;verbosity=detailed'
```

One million actual rows, two disk-backed named indexes, range difference and
dense named ordering. Database and checkpoints on tmpfs; query scratch on the
mounted host filesystem. One run: setup 6086.90 ms, preparation 10541.28 ms,
500000 results, final offset payload 4000000 bytes, peak owned offset payload
12000000 bytes (excludes sorter runs). Three 50-row pages at offsets 0, 250000
and 499950 matched an independent analytical reference in 2.71, 0.56 and
0.50 ms respectively. Query-thread allocation 188.92 MiB; sampled process RSS
(10 ms polling) 298.49 MiB before preparation and 307.11 MiB maximum.
This is not a bound on process RSS or total scratch usage. An earlier run with
both database and scratch on the mounted host filesystem was stopped during
initial index creation; it did not measure query preparation.

December 21 scale rerun on exact source d428202: [protocol, environment and raw results](../benchmarks/evidence/20261221-disk-selection-groups-d428202/README.md).

## Scalar view ordering and page size

`selection.View().OrderBy(x => x.Score, true).OrderBy(x => x.Id).PrepareDiskBacked(scratchDirectory)` externally sorts scalar fields even without a matching named ordering index. It writes an 8-byte offset per result, uses bounded external runs, preserves missing-last semantics and logical identity tie-breaking, and invalidates on a dependency revision change. Related ordering is supported through `OrderByRelated(...).PrepareDiskBacked(...)`; [related lookup and grouping design](INDEX_DISK_GROUPS.md#related-projections).

The application minimum page granularity is five items (e.g. 5, 10, 25, 50, 100 for mobile/desktop); the library supports any nonnegative limit and offset, so no artificial alignment restriction is imposed. The final page can be shorter. Regression tests compare these sizes against RAM ordering and group catalogs, including deep/out-of-range pages.

Release regression after adding scalar ordering and mobile-size group paging: 484/484 tests passed on SDK 10.0.400.

Comparative pilot: [SQLite paging pilot](../benchmarks/evidence/20261221-disk-page-sqlite-ee0e80c/README.md) (source ee0e80c).
