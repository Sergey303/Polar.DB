using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class IndexView<T>
{
    // A group key (if present) is the leading sort field; identities always break ties.
    private sealed class DiskProjection
    {
        private readonly DbSet<T> _table;
        private readonly ViewKeySource[] _sources;
        private readonly RelatedReduction[] _reductions;
        private readonly bool[] _directions;
        private readonly bool _grouped;
        private readonly string[] _names;
        private readonly IComparable[] _defaults;
        internal Type[] Types { get; }
        internal bool HasRelated => _sources.Any(s => s.OpenRelated != null);

        internal DiskProjection(DbSet<T> table, ViewSort[] sorts, ViewKeySource? group, bool descending)
        {
            _table = table; _grouped = group != null;
            _sources = (group == null ? sorts.Select(s => s.Source) : new[] { group }.Concat(sorts.Select(s => s.Source))).ToArray();
            _reductions = (group == null ? sorts.Select(s => s.Reduction) : new[] { RelatedReduction.Min }.Concat(sorts.Select(s => s.Reduction))).ToArray();
            _directions = (group == null ? sorts.Select(s => s.Descending) : new[] { descending }.Concat(sorts.Select(s => s.Descending))).Append(false).ToArray();
            _names = _sources.Select(s => s.ScalarField ?? s.RelatedField!).Append(table.ViewIdentityField).ToArray();
            Type[] fieldTypes = _sources.Select(s => s.RelatedValueType ?? table.ViewFieldType(s.ScalarField!))
                .Append(table.ViewFieldType(table.ViewIdentityField)).ToArray();
            if (fieldTypes.Any(t => !QueryCheckpointCodec.SupportsKeyType(t)))
                throw new NotSupportedException("Disk view requires supported checkpoint key types.");
            Types = fieldTypes.SelectMany(t => new[] { typeof(bool), t }).ToArray();
            _defaults = fieldTypes.Select(t => (IComparable)(t == typeof(string) ? "" : Activator.CreateInstance(t)!)).ToArray();
        }

        internal int Compare(IndexEntry a, IndexEntry b)
        {
            for (int i = 0; i < _directions.Length; i++)
            {
                int pos = i * 2;
                int c = ((bool)a.Key[pos]).CompareTo((bool)b.Key[pos]);
                if (c != 0) return c;
                if ((bool)a.Key[pos]) continue;
                c = Math.Sign(ViewKeyComparer.Compare(a.Key[pos + 1], b.Key[pos + 1]));
                if (c != 0) return _directions[i] ? -c : c;
            }
            return a.Offset.CompareTo(b.Offset);
        }

        private void Set(IComparable[] keys, int i, IComparable? value)
        { keys[i * 2] = value == null; keys[i * 2 + 1] = value ?? _defaults[i]; }

        internal void Emit(OffsetSelection selection, string prefix, ViewBudget budget,
            CancellationToken cancellation, Action<IndexEntry> emit)
        {
            if (selection.Count == 0) return;
            var lookups = new DiskRelatedLookup?[_sources.Length];
            try
            {
                for (int i = 0; i < _sources.Length; i++)
                    lookups[i] = _sources[i].OpenRelated?.Invoke(prefix, budget, cancellation);
                foreach (var entry in _table.ReadDiskViewKeys(selection, _names))
                {
                    budget.Visit(_names.Length + 1);
                    var keys = new IComparable[Types.Length];
                    bool multi = _grouped && lookups[0] != null;
                    for (int i = multi ? 1 : 0; i < _sources.Length; i++)
                        Set(keys, i, lookups[i] == null ? entry.Key[i] : lookups[i]!.Reduce(entry.Key[i], _reductions[i] == RelatedReduction.Max));
                    Set(keys, _sources.Length, entry.Key[^1]);
                    if (!multi) emit(new(keys, entry.Offset));
                    else foreach (var value in lookups[0]!.Values(entry.Key[0]))
                    {
                        budget.Visit();
                        var member = (IComparable[])keys.Clone();
                        Set(member, 0, value);
                        emit(new(member, entry.Offset));
                    }
                }
            }
            finally { foreach (var lookup in lookups) lookup?.Dispose(); }
        }
    }
}
