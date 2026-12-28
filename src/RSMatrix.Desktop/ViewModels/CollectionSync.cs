using System.Collections.ObjectModel;

namespace RSMatrix.Desktop.ViewModels;

internal static class CollectionSync
{
    /// <summary>
    /// Makes the collection equal to the desired items with moves, inserts and removals, so items that stay keep
    /// their containers.
    /// </summary>
    public static void Apply<T>(ObservableCollection<T> target, IReadOnlyList<T> desired) where T : class
    {
        // Remove a folded branch without moving every row in the following accounts.
        var keep = new HashSet<T>(desired, ReferenceEqualityComparer.Instance);
        for (var i = target.Count - 1; i >= 0; i--)
            if (!keep.Contains(target[i]))
                target.RemoveAt(i);

        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i]))
                continue;
            var existing = IndexOf(target, desired[i], i + 1);
            if (existing < 0)
                target.Insert(i, desired[i]);
            else
                target.Move(existing, i);
        }
    }

    private static int IndexOf<T>(ObservableCollection<T> items, T item, int start) where T : class
    {
        for (var i = start; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], item))
                return i;
        }
        return -1;
    }
}
