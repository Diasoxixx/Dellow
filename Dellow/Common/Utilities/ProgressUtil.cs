namespace Dellow.Common.Utilities;

public static class ProgressUtil
{
    /// <summary> Reports how many of the items were handled, scaled to the given part of the whole progress. </summary>
    public static IEnumerable<T> WithProgress<T>(this IReadOnlyCollection<T> items, Action<float>? progress,
        float from = 0f, float to = 1f)
    {
        var done = 0;
        foreach (var item in items)
        {
            yield return item;
            progress?.Invoke(from + (to - from) * ++done / items.Count);
        }
    }
}
