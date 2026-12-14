using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;

namespace Polar.DB.Typed;

public interface IDbSet<T> : IDisposable
{
    int Count { get; }

    void Append(T value);

    void AddRange(IEnumerable<T> values);

    bool Delete(IComparable key) => throw new NotSupportedException("This table does not support deletion.");

    void Replace(T value) => throw new NotSupportedException("This table does not support replacement.");

    T GetByKey(IComparable key);

    bool TryGetByKey(
        IComparable key,
        [MaybeNullWhen(false)] out T value);

    bool ContainsKey(IComparable key);

    // Default methods preserve compatibility with other IDbSet implementations.
    IndexSelection<T> Query() => throw new NotSupportedException("This table does not support query indexes.");
    TableIndex<T> Index(string name) => throw new NotSupportedException("This table does not support query indexes.");

    IReadOnlyList<T> All();

    IReadOnlyList<T> Find<TKey>(
        Expression<Func<T, TKey>> field,
        TKey value)
        where TKey : IComparable<TKey>;
}
