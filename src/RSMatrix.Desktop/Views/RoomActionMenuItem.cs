using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Room dialogs live in the active ChatView. Switch only when the action is chosen.</summary>
public sealed class RoomActionMenuItem : MenuItem
{
    protected override Type StyleKeyOverride => typeof(MenuItem);

    protected override void OnClick(RoutedEventArgs e)
    {
        var chat = DataContext switch
        {
            ChatViewModel account => account,
            RoomGroupViewModel group => group.Chat,
            RoomViewModel room => room.Chat,
            PendingRoomViewModel pending => pending.Chat,
            _ => null,
        };
        if (chat is not { SecurityScreen: null } || this.FindLogicalAncestorOfType<NavigationView>()?.DataContext is not MainWindowViewModel window
            || !window.Accounts.Any(account => account.Chat == chat))
            return;
        // Open the dialog before activation so the previous conversation stays unread.
        base.OnClick(e);
        window.ActivateChat(chat);
    }
}
