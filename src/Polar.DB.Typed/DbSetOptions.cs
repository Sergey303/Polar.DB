using System.Linq.Expressions;
using Polar.DB.Typed.Schema;

namespace Polar.DB.Typed;

public sealed class DbSetOptions<T>
{
    internal Dictionary<string, IndexPredicate> QueryPredicates { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, IndexField[]> QueryIndexes { get; } = new(StringComparer.Ordinal);

    private readonly HashSet<string> _externalKeyNames = new(StringComparer.Ordinal);

    internal bool DiskBackedQueryIndexes { get; private set; }
    internal HashSet<string> DiskBackedQueryIndexNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Keep checkpoint keys on disk, with bounded decoded block caching.</summary>
    public DbSetOptions<T> UseDiskBackedQueryIndexes()
    {
        DiskBackedQueryIndexes = true;
        return this;
    }

    /// <summary>Keep a particular named query index on disk after checkpoint.</summary>
    public DbSetOptions<T> UseDiskBackedQueryIndex(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        DiskBackedQueryIndexNames.Add(name);
        return this;
    }

    internal bool TombstonesEnabled { get; private set; }

    /// <summary>Opt into the explicit deletion-marker layout for a new table.</summary>
    public DbSetOptions<T> EnableDeletion()
    {
        TombstonesEnabled = true;
        return this;
    }

    internal string? StorageNameValue { get; private set; }
    internal LambdaExpression? KeySelectorValue { get; private set; }
    internal IReadOnlyCollection<string> ExternalKeyNames => _externalKeyNames;

    public DbSetOptions<T> Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Storage name is required.", nameof(name));

        StorageNameValue = name;
        return this;
    }

    public DbSetOptions<T> UseKey<TKey>(Expression<Func<T, TKey>> field)
        where TKey : IComparable<TKey>
    {
        if (field == null) throw new ArgumentNullException(nameof(field));
        KeySelectorValue = field;
        return this;
    }

    public DbSetOptions<T> UseExternalKey<TKey>(Expression<Func<T, TKey>> field)
        where TKey : IComparable<TKey>
    {
        if (field == null) throw new ArgumentNullException(nameof(field));
        _externalKeyNames.Add(ExpressionField.Name(field));
        return this;
    }
    public DbSetOptions<T> UseIndex<TKey>(string name, Expression<Func<T, TKey>> field)
        where TKey : IComparable<TKey> =>
        UseCompoundIndex(name, i => i.By(field));

    public DbSetOptions<T> UseCompoundIndex(string name, Action<IndexDefinition<T>> configure)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Index name is required.");
        ArgumentNullException.ThrowIfNull(configure);
        var definition = new IndexDefinition<T>();
        configure(definition);
        if (definition.Fields.Count == 0) throw new ArgumentException("Index needs at least one field.");
        QueryIndexes.Add(name, definition.Fields.ToArray());
        if (definition.Predicate != null)
            QueryPredicates.Add(name, new(definition.Predicate, definition.PredicateVersion!));
        return this;
    }
}
