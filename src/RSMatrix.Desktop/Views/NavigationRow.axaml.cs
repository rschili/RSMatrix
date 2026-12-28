using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class NavigationRow : UserControl
{
    public NavigationRow() => InitializeComponent();

    private void OnOpenEntry(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SidebarEntry entry && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel window)
            window.OpenEntry(entry);
    }

    private void OnMoreThreadsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not SidebarEntry { Item: MoreThreadsViewModel more } entry ||
            TopLevel.GetTopLevel(this)?.DataContext is not MainWindowViewModel window)
            return;
        var menu = new MenuFlyout { Placement = PlacementMode.RightEdgeAlignedTop };
        foreach (var thread in more.Threads)
        {
            var item = new MenuItem { Header = thread.Title };
            item.Click += (_, _) => window.OpenEntry(entry, thread);
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }
}
