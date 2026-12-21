# Disk-backed scalar and related groups

```csharp
using var groups = selection.View().OrderBy(x => x.Date, descending: true)
    .GroupByDiskBacked(x => x.Category, scratchDirectory: scratch);
long rows = groups.DistinctCount;
long count = groups.GroupCount;
var catalog = groups.Groups(100_000, 50);
var items = groups.Page(GroupKey<string>.Present("Photo"), 0, 50);
var global = groups.Page(100_000, 50);
```

The explicit synchronous mode supports a direct scalar grouping field and up to
eight scalar view sort fields, using the same ordinal comparison, per-field
direction, missing-last rule and primary logical key tie-break as the RAM view.
Supported key types (including identity) are int, long, bool, Guid and string.
Related ordering and related grouping use a separate, temporary disk lookup; see [related projections](#related-projections). Selection joins use the disk preparation path for supported key types. There is no automatic mode switch. Scalar groups have exactly
one occurrence per selected row, so DistinctCount equals OccurrenceCount.
GroupCount is the number of groups, not the number of rows.

Under the dependency gates, evaluate selection membership in the existing disk
spill scope, then stream covering keys when all fields are available from one
contiguous index range; otherwise decode each selected raw row once. Sort by
group key, view keys, logical identity and offset. The existing external merge
writes directly to a consumer, with no full posting array or final posting fence
directory. Group boundaries and counts are emitted as the sorted stream changes
key. The prepared result owns three temporary files: 24 bytes per directory
entry (start, count and key position), one serialized typed key plus a presence
byte per group, and 8 bytes per occurrence. No all-groups dictionary is retained.
The directory is addressed by ordinal; binary search by key or global occurrence
rank locates pages. Only the requested page is allocated and hydrated. Counts
are constant-time; catalog pages are O(K), member/global pages O(log G + K)
ignoring key decode and table reads. ScratchBytes counts final file lengths,
not intermediate runs or total peak scratch.

Dispose the result; it is revision-bound, not a persistent cache. Failure,
cancellation and disposal close the files. Process crash recovery and scratch
quotas remain separate. Sort batches hold at most 4096 postings and merge at
most 16 runs; variable keys, underlying indexes, selection input keys, CLR and
filesystem buffers still contribute memory. The default limits match RAM view
parameters (1 million rows, 20 million work units), but work counts one unit per
projected key plus one per emitted membership. Selection evaluation/lazy index
initialization precede the row check. No strict byte limit or peak RSS guarantee.

Tests: scalar RAM/disk parity, mixed keys and directions, covering and raw
projections, composed selections, mutation invalidation, empty and out-of-range
pages, budgets, cancellation, related order and deterministic cleanup.
The high-cardinality fixture has two rows per group and validates catalog and
member pages at the end. Opt in to a million rows (500,000 groups):

```sh
POLAR_DISK_GROUP_SCALE=1 POLAR_DISK_GROUP_ROOT=/workspace dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --filter FullyQualifiedName~TypedDiskGroupTests.HighCardinalityCatalogAndDeepPages --logger 'console;verbosity=detailed'
```

Million-row results on /workspace (one run each, not controlled medians):
500,000 groups, 24,500,000 final bytes (8,000,000 offsets, 12,000,000
directory, 4,500,000 serialized long keys). Initial implementation took
225.41 s to prepare; after computing encoded key positions rather than
querying the file position once per group, preparation took 5.65 s.
The final three-row page took 16.43 ms. Thread allocation was 877.64 MiB
cumulative, not peak live memory. Runs overlapped briefly and timings
are host/filesystem-specific. Both scale checks passed; full Release
regression after the final change: 482/482.

## Related projections

```csharp
var view = links.View().OrderByRelated(l => l.Target, values, v => v.Target, v => v.Year, RelatedReduction.Min);
using var ordered = view.PrepareDiskBacked(scratch);
using var groups = view.GroupByRelatedDiskBacked(l => l.Target, values, v => v.Target, v => v.Year, scratchDirectory: scratch);
```

For each related source, externally sort right `(join,value)` pairs and remove duplicate pairs streamingly. A 32-byte directory entry per distinct join key stores key position and first, last, and end positions of the encoded distinct values. The directory and values are on disk; binary search resolves a join key. MIN/MAX accesses a single endpoint; grouping streams each distinct value or emits one missing membership. Only one last-key range is cached. Independent related source occurrences build separate lookups; no cross-source reuse yet.

The same external view sorter orders by group, sort keys, and logical identity. Mixed scalar/related sort keys and directions retain RAM semantics. Missing is last even descending; duplicate right values never multiply occurrences, but multiple distinct values produce multiple memberships. DistinctCount is the left selection count, OccurrenceCount is the number of memberships. All dependency revisions invalidate results. Temporary lookup files are closed before returning the prepared result.

Work/row limits and cancellation cover projection and emission, but lazy index setup and individual disk seeks do not independently enforce a time limit. The final group payload excludes temporary lookup and sort files; no strict byte quota or measured peak live memory. Random lookups on remote/mounted disks may be expensive.

Scale fixture: `POLAR_RELATED_SCALE=1 dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj -c Release --filter FullyQualifiedName~TypedDiskRelatedScaleTests --logger 'console;verbosity=detailed'`. 100,000 left rows, 240,000 right rows including duplicates, 160,001 groups, 180,000 memberships; verifies deep and first pages, distinct/occurrence counts, cleanup. Optional `POLAR_RELATED_SCRATCH` chooses scratch location.

Related scale check (exact source 50c63ce): [reproduction and raw results](../benchmarks/evidence/20261221-related-views-50c63ce/README.md).
