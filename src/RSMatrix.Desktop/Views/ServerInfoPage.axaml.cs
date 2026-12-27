using Avalonia.Controls;
using Avalonia.Interactivity;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class ServerInfoPage : UserControl
{
    public ServerInfoPage()
    {
        InitializeComponent();
    }

    private void OnSupportPageClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ServerInfoViewModel { SupportPage: { } uri })
            _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(uri);
    }
}
