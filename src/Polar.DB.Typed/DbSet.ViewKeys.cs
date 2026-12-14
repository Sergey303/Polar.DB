using Polar.DB.Typed.Runtime;

namespace Polar.DB.Typed;

public sealed partial class DbSet<T>
{
    internal IEnumerable<(TJoin Join,TKey Value)> ReadViewPairs<TJoin,TKey>(
        OffsetSelection selection,string join,string value)
    {
        var a = _scheme.GetField(join);
        var b = _scheme.GetField(value);
        var left = selection.CoveringKeys(join);
        var right = selection.CoveringKeys(value);
        if (left != null && right != null)
            return left.Zip(right,(x,y)=>((TJoin)x.Key,(TKey)y.Key));
        return selection.Offsets().Select(offset =>
        {
            var row = _owner.Active.GetByOffset(offset);
            return (a.ReadClrValue<TJoin>(row),b.ReadClrValue<TKey>(row));
        });
    }

    internal IEnumerable<(long Offset,IComparable Key)> ReadViewIdentity(OffsetSelection selection)
    {
        var covered = selection.CoveringKeys(_scheme.KeyName);
        if (covered != null) return covered;
        var field = _scheme.GetField(_scheme.KeyName);
        return selection.Offsets().Select(offset =>
        {
            var row = _owner.Active.GetByOffset(offset);
            return (offset,(IComparable)field.FromStorageValue(field.ReadStorageValue(row))!);
        });
    }
}
