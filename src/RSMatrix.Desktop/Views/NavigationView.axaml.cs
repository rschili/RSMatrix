using Avalonia;
using Avalonia.Controls;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class NavigationView : UserControl
{
    public static readonly DirectProperty<NavigationView, bool> ShowSenderProperty =
        AvaloniaProperty.RegisterDirect<NavigationView, bool>(nameof(ShowSender), view => view.ShowSender);

    public bool ShowSender
    {
        get;
        private set => SetAndRaise(ShowSenderProperty, ref field, value);
    }

    public NavigationView()
    {
        InitializeComponent();
        // Position the menu in window coordinates, independent of screen scaling and window manager placement.
        ((MenuFlyout)AppMenuButton.Flyout!).Popup.ShouldUseOverlayLayer = true;
        LayoutUpdated += OnLayoutUpdated;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (DataContext is not MainWindowViewModel { Chat: { } chat } window || window.Accounts.Count < 2
            || window.Accounts.FirstOrDefault(entry => entry.Chat == chat) is not { } account)
        {
            ShowSender = false;
            return;
        }
        var header = Rows.ContainerFromItem(account);
        ShowSender = !account.IsExpanded || !chat.HasSelectedRow || header == null ||
            header.TranslatePoint(default, Rows) is not { } point || point.Y < 0 || point.Y + header.Bounds.Height > Rows.Bounds.Height;
    }
}
