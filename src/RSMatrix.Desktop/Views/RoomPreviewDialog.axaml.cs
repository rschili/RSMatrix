using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Esc closes.</summary>
public partial class RoomPreviewDialog : UserControl
{
    public RoomPreviewDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() =>
        {
            if (ReasonBox.IsEffectivelyVisible)
                ReasonBox.Focus();
            else
                Focus();
        });
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is not RoomPreviewViewModel preview)
            return;
        if (e.Key == Key.Escape)
        {
            preview.CloseCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && ReasonBox.IsFocused && preview.CanKnock && preview.CanAct)
        {
            preview.KnockCommand.Execute(null);
            e.Handled = true;
        }
    }
}
