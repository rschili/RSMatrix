using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Esc cancels. Deactivating takes a click, since it can't be undone.</summary>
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
        if (e.Key != Key.Escape || DataContext is not DeactivateAccountViewModel vm)
            return;
        vm.CancelCommand.Execute(null);
        e.Handled = true;
    }
}
