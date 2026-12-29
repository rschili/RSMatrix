using System.ComponentModel;
using Avalonia.Controls;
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

    private void OnGroupMenuOpening(object? sender, CancelEventArgs e)
    {
        if (DataContext is SidebarEntry { Item: RoomGroupViewModel { IsPending: true } })
            e.Cancel = true;
    }

    private void OnPendingRoomClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button)
            button.ContextMenu?.Open(button);
    }
}
