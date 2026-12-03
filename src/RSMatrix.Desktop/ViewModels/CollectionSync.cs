using System.Collections.ObjectModel;

namespace RSMatrix.Desktop.ViewModels;

internal static class CollectionSync
{
    /// <summary>
    /// Makes the collection equal to the desired items with moves, inserts and removals, so items that stay keep
    /// their containers.
    /// </summary>
    /// <param name="pinned">
    /// An item that never moves itself; the others move around it. A list box loses its selection when the selected
    /// item moves.
    /// </param>
    public static void Apply<T>(ObservableCollection<T> target, IReadOnlyList<T> desired, T? pinned = null) where T : class
    {
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i]))
                continue;
            var existing = IndexOf(target, desired[i], i + 1);
            if (existing < 0)
                target.Insert(i, desired[i]);
            else if (!ReferenceEquals(desired[i], pinned))
                target.Move(existing, i);
            else
            {
                // Move the items in front of the pinned one behind it, until it is in place.
                for (; existing > i; existing--)
                    target.Move(i, existing);
            }
        }
        while (target.Count > desired.Count)
            target.RemoveAt(target.Count - 1);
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
