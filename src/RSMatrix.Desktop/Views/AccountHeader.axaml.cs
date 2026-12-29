using Avalonia.Controls;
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

    private void OnActivateChat(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AccountEntry { Chat: { } chat } && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel window)
            window.ActivateChat(chat);
    }
}
