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
        LayoutUpdated += OnLayoutUpdated;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (DataContext is not MainWindowViewModel { SelectedAccount: { } account } window || window.Accounts.Count < 2)
        {
            ShowSender = false;
            return;
        }
        var header = Rows.ContainerFromItem(account);
        ShowSender = !account.IsExpanded || account.Chat?.HasSelectedRow != true || header == null ||
            header.TranslatePoint(default, Rows) is not { } point || point.Y < 0 || point.Y + header.Bounds.Height > Rows.Bounds.Height;
    }
}
