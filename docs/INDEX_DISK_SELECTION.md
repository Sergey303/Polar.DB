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
The returned selection owns its final temporary file and must be disposed. Intermediate
files are disposed when preparation ends, including on cancellation or exceptions.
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
- A full scan with no complete named index writes offsets directly to scratch.
- Existing index storage configuration is independent: use disk-backed query indexes
  as well if the underlying static index should not reside in RAM.
- This removes full-size offset arrays/hash sets from supported set operations,
  not all size-dependent allocation: the existing sorter retains run names and
  sparse posting fences/directory entries, and In captures input keys.
- Intermediate scratch files survive until the preparation scope exits; peak
  scratch usage can exceed the final payload. No quota or crash scavenger yet.
- Cancellation is cooperative in the spill scan, sort and merge; underlying lazy
  index initialization is not independently cancellable by this API.

SemiJoin/AntiJoin are explicitly rejected in this mode; join key dictionaries,
grouping, related-order prepared views and persistent result caches are separate work.
The public API is additive and the persisted table/index formats are unchanged.
