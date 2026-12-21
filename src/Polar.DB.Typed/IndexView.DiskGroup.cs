using System.Linq.Expressions;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class IndexView<T>
{
    /// <summary>Prepare scalar groups with external sorting and an on-disk group catalog.</summary>
    public DiskPreparedGroups<T,TKey> GroupByDiskBacked<TKey>(Expression<Func<T,TKey>> field,
        bool descending = false, string? scratchDirectory = null, int maxRows = 1_000_000,
        long maxWork = 20_000_000, CancellationToken cancellation = default)
        where TKey : IComparable<TKey>, IComparable =>
        GroupDisk<TKey>(ViewKeySource.Scalar(_table, field), descending, scratchDirectory, maxRows, maxWork, cancellation);

    /// <summary>Prepare distinct related group memberships; rows without a value enter the missing group.</summary>
    public DiskPreparedGroups<T,TKey> GroupByRelatedDiskBacked<TRight,TJoin,TKey>(
        Expression<Func<T,TJoin>> leftField, IndexSelection<TRight> right,
        Expression<Func<TRight,TJoin>> rightField, Expression<Func<TRight,TKey>> valueField,
        bool descending = false, string? scratchDirectory = null, int maxRows = 1_000_000,
        long maxWork = 20_000_000, CancellationToken cancellation = default)
        where TJoin : IComparable<TJoin>, IComparable where TKey : IComparable<TKey>, IComparable =>
        GroupDisk<TKey>(ViewKeySource.Related(_table, leftField, right, rightField, valueField),
            descending, scratchDirectory, maxRows, maxWork, cancellation);

    private DiskPreparedGroups<T,TKey> GroupDisk<TKey>(ViewKeySource group, bool descending, string? scratchDirectory,
        int maxRows, long maxWork, CancellationToken cancellation) where TKey : IComparable<TKey>, IComparable
    {
        var budget = NewBudget(maxRows, maxWork, cancellation);
        var projection = new DiskProjection(_table, _sorts, group, descending);
        var dependencies = _dependencies.Combine(group.Dependencies);
        string directory = scratchDirectory ?? Path.GetTempPath();
        return dependencies.Execute(() =>
        {
            using var spill = new OffsetSpillScope(directory, cancellation);
            var selection = _evaluate();
            budget.CheckRows(selection.Count);
            string prefix = Path.Combine(directory, "polar-group");
            var store = new DiskGroupStore<TKey>(prefix, descending);
            try
            {
                var builder = new ExternalIndexBuilder(prefix, projection.Types, projection.Compare, cancellation);
                store.Build(consume => builder.BuildTo(emit =>
                    projection.Emit(selection, prefix, budget, cancellation, emit), consume), cancellation);
                if (store.Count < selection.Count || group.OpenRelated == null && store.Count != selection.Count)
                    throw new InvalidDataException("Group membership count changed.");
                return new DiskPreparedGroups<T,TKey>(_table, dependencies, dependencies.Capture(), store, selection.Count);
            }
            catch { store.Dispose(); throw; }
        });
    }
}
