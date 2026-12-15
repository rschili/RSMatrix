using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Manage rooms dialog: joined tree, invites &amp; sent requests, and room discovery. Esc closes.</summary>
public partial class ManageRoomsDialog : UserControl
{
    public ManageRoomsDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is not ManageRoomsViewModel dialog)
            return;
        if (e.Key == Key.Escape)
        {
            dialog.CloseCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && AddressBox.IsFocused && dialog.PreviewAddressCommand.CanExecute(null))
        {
            dialog.PreviewAddressCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && (QueryBox.IsFocused || ServerBox.IsFocused))
        {
            dialog.SearchPublicRoomsCommand.Execute(null);
            e.Handled = true;
        }
    }
}
