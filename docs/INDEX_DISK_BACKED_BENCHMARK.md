# Exploratory typed disk-index comparison (2026-12-15)

Run on the same development host, .NET 10 Debug, using the opt-in TypedDiskIndexBenchmarkTests. The baseline is 52c8d61, followed by the in-memory fence-key optimization. Fixed 200,000 rows; variable-length cassette, predicate, normalized text and Id compound key. Same checkpoint per mode, one warm-up per mode, three alternating pairs before and after 50 replacements and 50 deletions. OS cache not dropped. Each run opens a fresh DbSet and lazy index, measures 100 random covering pages of 40 rows, 100 equal-prefix covering pages of 40 rows, and a full covering scan in 512-row pages. Compare row counts and ID checksums across modes. Exact range/order equivalence covered by separate tests.

Reproduce:
```sh
POLAR_DISK_BENCH=1 dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj \
  --filter FullyQualifiedName~TypedDiskIndexBenchmarkTests --logger 'console;verbosity=detailed'
```

## Before fence optimization (unchanged data, median of three runs)

| Metric | Memory | Disk |
|---|---:|---:|
| Lazy index load, ms | 653.74 | 473.53 |
| 100 random key pages, ms | 0.97 | 34.42 |
| 100 prefix key pages, ms | 1.85 | 548.37 |
| Full key scan, ms | 32.77 | 442.32 |
| Approximate retained managed heap delta, MiB | 49.61 | 0.80 |

Disk bounds previously binary-searched the full posting ranks, decoding many blocks. Retain the first entry of each block along with the byte offset. Binary search fence entries, then search at most one block per bound. The file layout remains unchanged; directory and fences are constructed during verification or save.

## After optimization (medians)

| Metric | Memory | Disk |
|---|---:|---:|
| Table open, ms | 115.99 | 122.08 |
| Lazy index load, ms | 572.97 | 444.95 |
| 100 random key pages, ms | 0.82 | 30.16 |
| 100 prefix key pages, ms | 2.04 | 80.88 |
| Full key scan, ms | 30.59 | 404.57 |
| Approximate retained managed heap delta, MiB | 49.61 | 1.18 |

After replay of 100 physical tail changes (50 replacements and 50 deletions):

| Metric | Memory | Disk |
|---|---:|---:|
| Lazy index load, ms | 550.56 | 445.97 |
| 100 random key pages, ms | 1.07 | 31.17 |
| 100 prefix key pages, ms | 1.80 | 73.71 |
| Full key scan, ms | 25.15 | 393.57 |

The prefix workload dropped from 548.37 to 80.88 ms (6.78x across successive runs); block decodes across workloads fell from 3960 to 1989 without tail changes, from 4492 to 2035 with changes. The disk representation still has substantially greater per-query overhead; do not enable it globally on latency-sensitive stores. Disk mode retains at most 512 decoded block entries plus 1563 fence entries for this fixture, not 200000 entries. GC.GetTotalMemory delta is a noisy same-process managed-heap estimate, not RSS, peak allocation or exact per-index bytes; one pre-optimization tail run even had a negative delta. No cold-device or real-archive speed claim. These are exploratory medians, not confidence intervals.

Use the new per-index opt-in `UseDiskBackedQueryIndex(name)` to keep heavily accessed indexes in memory while bounding key retention for large, less frequently used indexes. Test equal prefixes spanning multiple blocks, descending order, empty and final-block ranges, dynamic replacement and mixed index residency. Regression 443/443 (includes opt-in benchmark method which returns immediately unless enabled; actual benchmark separately passed).
