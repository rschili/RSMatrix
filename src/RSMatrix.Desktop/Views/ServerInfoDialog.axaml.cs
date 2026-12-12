using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Esc closes.</summary>
public partial class ServerInfoDialog : UserControl
{
    public ServerInfoDialog()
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
        if (e.Key != Key.Escape || DataContext is not ServerInfoViewModel info)
            return;
        info.CloseCommand.Execute(null);
        e.Handled = true;
    }

    private void OnSupportPageClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ServerInfoViewModel { SupportPage: { } uri })
            _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(uri);
    }
}
