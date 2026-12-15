using System.Linq.Expressions;

namespace Polar.DB.Typed;

/// <summary>Defines the ordered fields of a derived query index.</summary>
public sealed class IndexDefinition<T>
{
    internal readonly List<IndexField> Fields = new();
    internal Func<object, bool>? Predicate { get; private set; }
    internal string? PredicateVersion { get; private set; }

    /// <summary>Include only rows satisfying a deterministic, versioned predicate.</summary>
    public IndexDefinition<T> Where(string version, Func<T, bool> predicate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(predicate);
        if (Predicate != null) throw new InvalidOperationException("Only one inclusion predicate is supported.");
        Predicate = row => predicate((T)row);
        PredicateVersion = version;
        return this;
    }

    /// <summary>Start an index with a named, deterministic, versioned computed key.</summary>
    public IndexDefinition<T> ByComputed<TKey>(string name, string version, Func<T, TKey> compute,
        bool descending = false) where TKey : IComparable<TKey>, IComparable
    {
        if (Fields.Count != 0) throw new InvalidOperationException("Use ThenByComputed after By.");
        return ThenByComputed(name, version, compute, descending);
    }

    public IndexDefinition<T> ThenByComputed<TKey>(string name, string version, Func<T, TKey> compute,
        bool descending = false) where TKey : IComparable<TKey>, IComparable
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(compute);
        if (Fields.Any(f => f.Name == name)) throw new ArgumentException("Duplicate index field.");
        if (!Runtime.QueryCheckpointCodec.SupportsKeyType(typeof(TKey)))
            throw new ArgumentException("Unsupported computed index key type.");
        Fields.Add(new(name, typeof(TKey), descending, row => compute((T)row), version));
        return this;
    }


    internal static string FieldName<TKey>(Expression<Func<T, TKey>> field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (field.Body is not MemberExpression member || member.Expression != field.Parameters[0])
            throw new ArgumentException("Use a direct table field, such as x => x.Name.", nameof(field));
        return member.Member.Name;
    }

    public IndexDefinition<T> By<TKey>(Expression<Func<T, TKey>> field, bool descending = false)
        where TKey : IComparable<TKey>
    {
        if (Fields.Count != 0) throw new InvalidOperationException("Use ThenBy after By.");
        return ThenBy(field, descending);
    }

    public IndexDefinition<T> ThenBy<TKey>(Expression<Func<T, TKey>> field, bool descending = false)
        where TKey : IComparable<TKey>
    {
        string name = FieldName(field);
        if (Fields.Any(f => f.Name == name)) throw new ArgumentException("Duplicate index field.");
        Fields.Add(new IndexField(name, typeof(TKey), descending));
        return this;
    }
}

internal sealed record IndexField(string Name, Type Type, bool Descending,
    Func<object, IComparable?>? Compute = null, string? Version = null);
internal sealed record IndexPredicate(Func<object, bool> Test, string Version);
