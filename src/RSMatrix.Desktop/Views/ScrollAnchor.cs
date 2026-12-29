using Avalonia;
using Avalonia.Controls;

namespace RSMatrix.Desktop.Views;

internal static class ScrollAnchor
{
    public static (T Item, double Top)? FirstVisible<T>(ItemsControl items, ScrollViewer scroller) where T : class
    {
        (T Item, double Top)? first = null;
        foreach (var container in items.GetRealizedContainers())
        {
            if (container.DataContext is not T item || container.TranslatePoint(default, scroller) is not { } position
                || position.Y + container.Bounds.Height <= 0)
                continue;
            if (first == null || position.Y < first.Value.Top)
                first = (item, position.Y);
        }
        return first;
    }

    public static bool Restore<T>(ItemsControl items, ScrollViewer scroller, (T Item, double Top) anchor) where T : class
    {
        if (items.ContainerFromItem(anchor.Item) is not { } container || container.TranslatePoint(default, scroller) is not { } position)
            return false;
        scroller.Offset = new Vector(scroller.Offset.X, Math.Max(0, scroller.Offset.Y + position.Y - anchor.Top));
        return true;
    }
}
