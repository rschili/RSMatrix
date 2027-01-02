using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class NavigationRow : UserControl
{
    private bool _shiftClick;

    public NavigationRow()
    {
        InitializeComponent();
        // Button.Click doesn't carry the pointer modifiers.
        AddHandler(PointerReleasedEvent, (_, e) => _shiftClick = e.KeyModifiers.HasFlag(KeyModifiers.Shift), RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, _) => _shiftClick = false, RoutingStrategies.Tunnel);
    }

    private void OnOpenEntry(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SidebarEntry { Item: ConversationViewModel conversation } entry ||
            TopLevel.GetTopLevel(this) is not MainWindow { DataContext: MainWindowViewModel window } main)
            return;
        if (sender is Button && _shiftClick && conversation is RoomViewModel room)
        {
            main.OpenInNewWindow(room);
            return;
        }
        window.OpenEntry(entry);
    }

    private void OnOpenInNewWindow(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SidebarEntry { Item: RoomViewModel room } && TopLevel.GetTopLevel(this) is MainWindow main)
            main.OpenInNewWindow(room);
    }

    private void OnMoveBack(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SidebarEntry { Item: RoomViewModel { DetachedPane: { } pane } } && TopLevel.GetTopLevel(this) is MainWindow main)
            main.MoveBack(pane);
    }

    private void OnGroupMenuOpening(object? sender, CancelEventArgs e)
    {
        if (DataContext is SidebarEntry { Item: RoomGroupViewModel { IsPending: true } })
            e.Cancel = true;
    }
}
