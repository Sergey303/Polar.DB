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
  ExternalIndexBuilder (4096-entry runs, merge fan-in 16).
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
- This removes full-size offset arrays/hash sets from supported set operations,
  not all size-dependent allocation: the existing sorter retains run names and
  sparse posting fences/directory entries, and In captures input keys.
- Intermediate offset files are released as operations consume them; peak
  scratch usage still exceeds the final payload during external sorting.
  No quota or crash scavenger yet.
- Diagnostics expose the final order strategy, early-release count and peak
  simultaneously owned offset-file payloads (not all sorter files or process RAM).
- Cancellation is cooperative in the spill scan, sort and merge; underlying lazy
  index initialization is not independently cancellable by this API.

SemiJoin/AntiJoin are explicitly rejected in this mode; join key dictionaries,
grouping, related-order prepared views and persistent result caches are separate work.
The public API is additive and the persisted table/index formats are unchanged.


## Exploratory order benchmark

Run with the repository's .NET SDK:

```sh
POLAR_DISK_SELECTION_BENCH=1 dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --filter FullyQualifiedName~TypedDiskSelectionBenchmarkTests --logger 'console;verbosity=detailed'
```

50,000 rows, deterministic permuted score, warm filesystem, one warmup and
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
