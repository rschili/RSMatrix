using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Enter saves, Esc cancels.</summary>
public partial class ChangePasswordDialog : UserControl
{
    public ChangePasswordDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => CurrentPasswordBox.Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is not ChangePasswordViewModel vm)
            return;
        if (e.Key == Key.Escape)
            vm.CancelCommand.Execute(null);
        else if (e.Key == Key.Enter && vm.SaveCommand.CanExecute(null))
            vm.SaveCommand.Execute(null);
        else
            return;
        e.Handled = true;
    }
}
