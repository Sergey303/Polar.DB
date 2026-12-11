using System.Linq.Expressions;

namespace Polar.DB.Typed;

/// <summary>Defines the ordered fields of a derived query index.</summary>
public sealed class IndexDefinition<T>
{
    internal readonly List<IndexField> Fields = new();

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

internal sealed record IndexField(string Name, Type Type, bool Descending);
