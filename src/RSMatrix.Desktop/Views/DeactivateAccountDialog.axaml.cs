using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Enter confirms, Esc cancels.</summary>
public partial class DeactivateAccountDialog : UserControl
{
    public DeactivateAccountDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => PasswordBox.Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is not DeactivateAccountViewModel vm)
            return;
        if (e.Key == Key.Escape)
            vm.CancelCommand.Execute(null);
        else if (e.Key == Key.Enter && vm.DeactivateCommand.CanExecute(null))
            vm.DeactivateCommand.Execute(null);
        else
            return;
        e.Handled = true;
    }
}
