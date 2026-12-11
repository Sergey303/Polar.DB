namespace Polar.DB;

internal static class PageRange
{
    internal static void Validate(long start, long count)
    {
        if (start < 0) throw new ArgumentOutOfRangeException(nameof(start));
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
    }

    internal static IEnumerable<T> Take<T>(IEnumerable<T> source, long start, long count)
    {
        if (count == 0) yield break;
        using var iterator = source.GetEnumerator();
        while (start > 0)
        {
            if (!iterator.MoveNext()) yield break;
            start--;
        }

        while (count > 0 && iterator.MoveNext())
        {
            yield return iterator.Current;
            count--;
        }
    }
}
