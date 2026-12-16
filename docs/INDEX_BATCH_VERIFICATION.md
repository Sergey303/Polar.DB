# Shared source-prefix verification in query-index batches

Use `DbSet<T>.PrepareQueryIndexes(names, cancellationToken)` or
`CheckpointQueryIndexes(names, cancellationToken)` to process named indexes together.
Both return QueryIndexBatchDiagnostics (index count, source bytes read, prefix read count,
reused digest count). Names are validated and deduplicated before any work. An already
prepared index need not open its checkpoint again.

Each index still checks its own full checkpoint payload SHA-256, definition, source
prefix SHA-256, counts, and the existing directory/rank-map verification and recovery.
A gate-held, table-local batch shares the actual SHA-256 of source data bytes after the
8-byte mutable sequence header. For equal prefix lengths, reuse the computed digest.
For increasing lengths, continue IncrementalHash and take GetCurrentHash snapshots;
for an unseen shorter prefix, restart hashing from byte 8. Previously computed
lengths remain available in the batch. No digest is retained across calls, mutation,
table disposal, or reopening. No trust in timestamps, file size alone, or persisted
verification metadata. The existing single-writer contract prohibits external
modification of an open table.

The on-disk format is unchanged; this is ordinary SHA-256, not a block/Merkle format.
Per-index checkpoint publication remains independent; the batch is not an atomic
multi-file transaction. Cancellation is checked between indexes. The sequence data
is flushed before checkpoint save as before. A failed prefix read resets the streaming
state. Independent checkpoint corruption still causes normal rebuild. The normal
lazy single-index API remains unchanged.

## Exploratory benchmark

100,000 rows, 21,800,000-byte source payload, six disk-backed indexes (variable-length
string and scalar compound keys), existing warmed verified sidecars, .NET 10 Debug,
development host. Three pairs with alternating order, fresh table per run; time
excludes table open, includes preparation of all six indexes.

| Path | Samples (ms) | Median (ms) | Source bytes hashed |
|---|---|---:|---:|
| Separate | 158.97, 150.54, 151.01 | 151.01 | 130800000 |
| Batch | 78.89, 79.20, 72.27 | 78.89 | 21800000 |

The batch reads the source payload once instead of six times, 83.3% fewer bytes
for source hashing; median preparation speedup 1.91x. Checkpoint files themselves
are still independently hashed. These are warm-cache exploratory measurements, not
physical disk I/O counts or a real-archive latency guarantee.

Reproduce with `POLAR_HASH_BATCH_BENCH=1 dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj --filter FullyQualifiedName~TypedQueryBatchTests --logger 'console;verbosity=detailed'`.
Tests check equal prefixes, different checkpoint tails in ascending and mixed order,
append and checkpoint after a batch, rejection of damaged individual checkpoints,
unknown names, cancellation, exact counts and a deep page.

Next: a verified block/Merkle format would require a separate durability and corruption
model. This change does not skip full byte hashing of a source prefix on first use in
each batch or eliminate checksum reads of individual indexes.

Full regression: 459/459 tests passed.
