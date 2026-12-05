using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Esc closes; Enter in search or server boxes runs the search.</summary>
public partial class RoomDirectoryDialog : UserControl
{
    public RoomDirectoryDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => QueryBox.Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is not RoomDirectoryViewModel directory)
            return;
        if (e.Key == Key.Escape)
        {
            directory.CloseCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && (QueryBox.IsFocused || ServerBox.IsFocused))
        {
            directory.SearchCommand.Execute(null);
            e.Handled = true;
        }
    }
}
