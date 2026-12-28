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
            _ => null,
        };
        if (chat == null || this.FindLogicalAncestorOfType<NavigationView>()?.DataContext is not MainWindowViewModel window)
            return;
        window.ActivateChat(chat);
        if (window.Chat == chat && chat.SecurityScreen == null)
            base.OnClick(e);
    }
}
