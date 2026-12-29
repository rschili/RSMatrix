using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class AddToSpaceDialog : UserControl
{
    public AddToSpaceDialog()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnDialogKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => Focus());
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        // An open picker handles Enter and Esc itself. A closed one would reopen on Enter.
        if (RoomPicker.IsDropDownOpen || DataContext is not AddToSpaceViewModel dialog)
            return;
        if (e.Key == Key.Escape)
        {
            dialog.CloseCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.Source is not Button && dialog.ConfirmAddToSpaceCommand.CanExecute(null))
        {
            dialog.ConfirmAddToSpaceCommand.Execute(null);
            e.Handled = true;
        }
    }
}
