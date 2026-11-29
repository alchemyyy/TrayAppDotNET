namespace TrayAppDotNETCommon.Utils;

/// <summary>
/// Allocation-free stable ordering for short UI lists on hot paths.
/// </summary>
public static class StableSort
{
    /// <summary>
    /// Sorts <paramref name="items"/> in place by ascending key, keeping equal keys in their original order
    /// (the ordering <c>Enumerable.OrderBy</c> produces). Insertion sort: intended for lists of a few dozen items.
    /// </summary>
    public static void ByAscending<T>(List<T> items, Func<T, double> key)
    {
        for (int i = 1; i < items.Count; i++)
        {
            T item = items[i];
            double itemKey = key(item);
            int j = i - 1;
            while (j >= 0 && key(items[j]).CompareTo(itemKey) > 0)
            {
                items[j + 1] = items[j];
                j--;
            }

            items[j + 1] = item;
        }
    }
}
