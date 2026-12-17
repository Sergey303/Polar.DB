using System.Linq.Expressions;
using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class IndexView<T>
{
    /// <summary>Prepare scalar groups with external sorting and an on-disk group catalog.
    /// Related ordering is not supported. Dispose the result after paging.</summary>
    public DiskPreparedGroups<T,TKey> GroupByDiskBacked<TKey>(Expression<Func<T,TKey>> field,
        bool descending = false, string? scratchDirectory = null, int maxRows = 1_000_000,
        long maxWork = 20_000_000, CancellationToken cancellation = default)
        where TKey : IComparable<TKey>, IComparable
    {
        var budget = NewBudget(maxRows, maxWork, cancellation);
        string name = IndexDefinition<T>.FieldName(field);
        _table.ValidateProjectionField<TKey>(name);
        if (_sorts.Any(s => s.Source.ScalarField == null))
            throw new NotSupportedException("Disk grouping does not support related ordering.");
        string[] names = new[] { name }.Concat(_sorts.Select(s => s.Source.ScalarField!))
            .Append(_table.ViewIdentityField).ToArray();
        Type[] fieldTypes = names.Select(_table.ViewFieldType).ToArray();
        if (fieldTypes.Any(t => !QueryCheckpointCodec.SupportsKeyType(t)))
            throw new NotSupportedException("Disk grouping requires supported checkpoint key types.");
        var types = fieldTypes.SelectMany(t => new[] { typeof(bool), t }).ToArray();
        var defaults = fieldTypes.Select(t => (IComparable)(t == typeof(string) ? "" : Activator.CreateInstance(t)!)).ToArray();
        bool[] directions = new[] { descending }.Concat(_sorts.Select(s => s.Descending)).Append(false).ToArray();
        int Compare(IndexEntry a, IndexEntry b)
        {
            for (int i = 0; i < directions.Length; i++)
            {
                int pos = i * 2;
                int c = ((bool)a.Key[pos]).CompareTo((bool)b.Key[pos]);
                if (c != 0) return c; // Missing is always last.
                if ((bool)a.Key[pos]) continue;
                c = Math.Sign(ViewKeyComparer.Compare(a.Key[pos + 1], b.Key[pos + 1]));
                if (c != 0) return directions[i] ? -c : c;
            }
            return a.Offset.CompareTo(b.Offset);
        }
        string directory = scratchDirectory ?? Path.GetTempPath();
        return _dependencies.Execute(() =>
        {
            using var spill = new OffsetSpillScope(directory, cancellation);
            var selection = _evaluate();
            budget.CheckRows(selection.Count);
            string prefix = Path.Combine(directory, "polar-group");
            var store = new DiskGroupStore<TKey>(prefix, descending);
            try
            {
                var builder = new ExternalIndexBuilder(prefix, types, Compare, cancellation);
                store.Build(consume => builder.BuildTo(emit =>
                {
                    foreach (var entry in _table.ReadDiskViewKeys(selection, names))
                    {
                        budget.Visit(names.Length + 1);
                        var keys = new IComparable[types.Length];
                        for (int i = 0; i < names.Length; i++)
                        {
                            keys[i * 2] = entry.Key[i] == null;
                            keys[i * 2 + 1] = entry.Key[i] ?? defaults[i];
                        }
                        emit(new(keys, entry.Offset));
                    }
                }, consume), cancellation);
                if (store.Count != selection.Count) throw new InvalidDataException("Scalar group membership count changed.");
                return new DiskPreparedGroups<T,TKey>(_table, _dependencies, _dependencies.Capture(), store);
            }
            catch { store.Dispose(); throw; }
        });
    }
}
