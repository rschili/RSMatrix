using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Enter continues, Esc cancels.</summary>
public partial class AddEmailDialog : UserControl
{
    public AddEmailDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => EmailBox.Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is not AddEmailViewModel vm)
            return;
        if (e.Key == Key.Escape)
            vm.CancelCommand.Execute(null);
        else if (e.Key == Key.Enter && vm.IsEnteringEmail && vm.SendCommand.CanExecute(null))
            vm.SendCommand.Execute(null);
        else if (e.Key == Key.Enter && vm.IsWaitingForConfirmation && vm.CompleteCommand.CanExecute(null))
            vm.CompleteCommand.Execute(null);
        else
            return;
        e.Handled = true;
    }
}
