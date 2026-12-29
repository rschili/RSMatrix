using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class JoinRoomsDialog : UserControl
{
    public JoinRoomsDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => AddressBox.Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is not JoinRoomsViewModel dialog)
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
