# Disk-backed typed query indexes

Opt in per table using `DbSetOptions<T>.UseDiskBackedQueryIndexes()`. The default remains the in-memory static key array. Both modes read and write the same v1/v2-compatible checkpoint layout; no table migration or new file format.

```csharp
using var db = new DbSet<Record>(path, o => o.UseKey(r => r.Id)
    .UseDiskBackedQueryIndexes()
    .UseCompoundIndex("date", i => i.By(r => r.Group).ThenBy(r => r.Date)));
var index = db.Index("date");
index.Checkpoint();
var page = index.Equal("archive").Page(10000, 40);
```

## Static representation and paging

The static part is now an immutable indexed list, backed either by an array or by the open checkpoint file. The verification scan records the byte position and first key of every 128-posting block. Variable-length keys require no new serialization. A random rank uses the directory to seek to its block and decode at most 128 postings. A per-backing LRU retains at most four decoded blocks (512 postings); this is a row-count limit, not a byte limit. Sequential access uses the same bounded blocks.

Binary search first examines the resident fence keys and then at most one decoded block per bound. This also handles duplicates spanning many blocks. Existing covering key pages, sparse rank corrections, intersections, dynamic additions and removals work on the same logical snapshot. Queries still use the table gate. There is no direct file-backed implementation for arbitrary materialized offset sets, join results or prepared group ranks.

## Persistence and compatibility

The original checksum, definition, data-prefix hash, physical/live-count, ordering and unique-offset validation remain mandatory. Opening performs a full sequential verification and decodes every key transiently; it does not retain the full key array. Duplicate-offset checking still needs a transient hash set of all posting offsets. The scan also collects obsolete ranks directly, avoiding a second full index scan during replay. Directory construction costs O(N) time and O(N/128) retained positions and fence entries. Primary indexes, dynamic rows, intermediate selections and transient validation allocations are separate memory costs. Cold open is therefore not logarithmic and is not guaranteed to be faster than the memory mode.

Checkpoint writing streams live postings in rank order into the existing temporary-file/checksum/atomic-replace protocol in disk mode, and constructs the directory as it writes. Initial build or explicit Rebuild still sorts keys in memory; Checkpoint then switches to the file backing. A missing or rejected checkpoint rebuilds from authoritative data, as before; the file-backed mode becomes active after a successful checkpoint. Existing v1/v2 readers remain compatible with newly written v2 files.

The backing holds a read-only handle to an immutable file version with delete sharing. Replacing the checkpoint does not invalidate prepared selections at the same logical table revision. A prepared selection can keep its old backing alive; the per-backing cache bound applies separately to each retained version. The table releases reachable backing handles at clear/dispose; unreferenced older backings can be collected normally. Mutations still invalidate prepared selections by revision. Do not modify published checkpoint files in place or open a second writer against the same table.

## Diagnostics

`TableIndex.Diagnostics()` adds FileBacked, ResidentStaticRows, DiskDirectoryEntries, DiskBlockReads and DiskDecodedRows. They describe the current static backing, not total process memory or physical device I/O. ResidentStaticRows excludes the one fence key per directory entry. Block reads count decoder cache misses (OS page cache may serve them); decoded rows do not include the initial verification scan. Checkpoint/rebuild starts a new backing and resets these backing-specific counters. Existing static/dynamic/replay diagnostics retain their semantics.

## Verification

TypedDiskIndexTests exercises an existing memory-mode checkpoint opened in disk mode, a 50,000-row computed/partial compound index, deep covering and record pages with at most 256 decoded postings after opening, no repeated computed-key evaluation on a covering page, range queries, old prepared snapshots across checkpoint and rebuild, replacement/deletion/partial membership transitions, reopen/tail replay, corruption fallback and switching back to memory mode. Coordinated batch recovery is exercised in both modes. The 50,000-posting example retains 391 directory positions and at most 512 decoded static postings per backing, versus 50,000 resident static postings in memory mode. This is a structural measurement, not a process RSS or latency benchmark.

No Factograph table opts into this mode yet. Measure real archive cold-open time, scan-heavy workload latency and memory before changing its default. Future work: persistent sparse directories, bounded verification scratch memory and external sorting for initial build, per-block byte limits, and direct disk-backed prepared membership/rank structures.

Full regression: 439/439 tests passed, including ordinary compound checkpoint/reopen/corruption cases in both modes.

A table can also opt in selectively using `UseDiskBackedQueryIndex(name)`. Other named indexes keep the default memory representation. See [paired exploratory measurements](INDEX_DISK_BACKED_BENCHMARK.md).
