using Avalonia.Controls;
using Avalonia.Input;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class AccountBar : UserControl
{
    public AccountBar() => InitializeComponent();

    // The menu opens dialogs in the owning chat.
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel window || sender is not Control control)
            return;
        var group = control.DataContext switch
        {
            RoomGroupViewModel item => item,
            ChatViewModel chat => chat.SelectedRoomGroup ?? chat.RoomGroups[0],
            _ => null,
        };
        if (group != null && group.Chat != window.Chat)
            window.SelectGroupCommand.Execute(group);
        e.Handled = window.Chat?.SecurityScreen != null;
    }
}
