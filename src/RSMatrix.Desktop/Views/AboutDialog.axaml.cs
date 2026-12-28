using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Esc closes. Links open in the browser.</summary>
public partial class AboutDialog : UserControl
{
    private static readonly string NoticesPath = Path.Combine(AppContext.BaseDirectory,
        OperatingSystem.IsMacOS() ? "../Resources/Notices.txt" : "Notices.txt");

    public AboutDialog()
    {
        InitializeComponent();
        ShowLicenses.IsVisible = File.Exists(NoticesPath);
    }

    private void OnShowLicenses(object? sender, RoutedEventArgs e)
    {
        try
        {
            LicenseText.ItemsSource = File.ReadAllText(NoticesPath).ReplaceLineEndings("\n")
                .Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LicenseText.ItemsSource = new[] { ex.Message };
        }
        Licenses.IsVisible = true;
        LicenseText.Focus();
    }

    private void OnBack(object? sender, RoutedEventArgs e)
    {
        Licenses.IsVisible = false;
        Focus();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || DataContext is not AboutViewModel about)
            return;
        about.CloseCommand.Execute(null);
        e.Handled = true;
    }

    private void OnLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
            _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(new Uri(url));
    }
}
