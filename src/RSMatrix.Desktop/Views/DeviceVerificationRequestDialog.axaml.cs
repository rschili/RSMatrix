using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Esc ignores the request, or cancels the comparison once it started.</summary>
public partial class DeviceVerificationRequestDialog : UserControl
{
    public DeviceVerificationRequestDialog()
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
        if (e.Key != Key.Escape || DataContext is not DeviceVerificationRequestViewModel dialog)
            return;
        dialog.DismissCommand.Execute(null);
        e.Handled = true;
    }
}
