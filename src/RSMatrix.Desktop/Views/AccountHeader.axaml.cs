using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class AccountHeader : UserControl
{
    public AccountHeader() => InitializeComponent();

    private void OnPresenceMenuOpening(object? sender, EventArgs e)
    {
        if (DataContext is AccountEntry { Chat: { } chat })
            chat.Presence.BeginStatusEdit();
    }

    private void OnStatusBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not AccountEntry { Chat: { } chat })
            return;
        e.Handled = true;
        chat.Presence.SaveStatusCommand.Execute(null);
        PresenceButton.Flyout?.Hide();
    }

    private void OnShowSecurity(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AccountEntry { Chat: { } chat } || TopLevel.GetTopLevel(this)?.DataContext is not MainWindowViewModel window)
            return;
        if (chat.SecurityScreen != null)
            window.ShowSecurity(chat);
        else if (chat.IncomingUserVerification != null && sender is Button button)
            FlyoutBase.ShowAttachedFlyout(button);
    }
}
