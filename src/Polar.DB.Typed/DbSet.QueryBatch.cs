using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

/// <summary>Source-prefix verification work performed within one table batch.</summary>
public sealed record QueryIndexBatchDiagnostics(int IndexCount, long SourceBytesRead,
    int SourcePrefixReads, int ReusedSourceDigests);

public sealed partial class DbSet<T>
{
    /// <summary>Prepare named indexes together, sharing verification of unchanged source prefixes.</summary>
    public QueryIndexBatchDiagnostics PrepareQueryIndexes(IEnumerable<string> names,
        CancellationToken cancellationToken = default) => QueryIndexBatch(names, false, cancellationToken);

    /// <summary>Checkpoint named indexes together. Each file is published independently.</summary>
    public QueryIndexBatchDiagnostics CheckpointQueryIndexes(IEnumerable<string> names,
        CancellationToken cancellationToken = default) => QueryIndexBatch(names, true, cancellationToken);

    private QueryIndexBatchDiagnostics QueryIndexBatch(IEnumerable<string> names, bool checkpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        string[] selected = names.Distinct(StringComparer.Ordinal).ToArray();
        foreach (string name in selected)
            if (name == null || !_queryDefinitions.ContainsKey(name))
                throw new ArgumentException($"Unknown query index '{name}'.", nameof(names));

        return ExecuteQuery(() =>
        {
            using var verification = new QueryPrefixVerification();
            foreach (string name in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = QueryIndexByName(name, verification);
                if (checkpoint) index.Checkpoint(_liveCount, verification);
            }
            return new QueryIndexBatchDiagnostics(selected.Length, verification.BytesRead,
                verification.PrefixReads, verification.ReusedDigests);
        });
    }
}
