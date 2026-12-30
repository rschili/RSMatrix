using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class MainWindow : Window
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(3);
    private readonly ContentControl[] _overlayHosts;
    private bool _isSessionClosed;
    private IInputElement? _focusedBeforeDeactivate;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(PointerMovedEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        DialogHosts.ContainerClearing += (_, _) => Dispatcher.UIThread.Post(() => RestoreFocus(null));
        _overlayHosts = Root.Children.OfType<ContentControl>().Reverse().ToArray();
        foreach (var host in _overlayHosts)
            host.PropertyChanged += OnOverlayChanged;
        Opened += (_, _) => UpdateWindowActive(IsActive);
        Activated += OnActivated;
        Deactivated += OnDeactivated;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is MainWindowViewModel { RoomListWidth: { } width })
            Workspace.ColumnDefinitions[0].Width = new GridLength(width);
    }

    private void OnNavigationResized(object? sender, VectorEventArgs e)
    {
        if (DataContext is MainWindowViewModel window)
            window.RoomListWidth = Math.Round(Workspace.ColumnDefinitions[0].ActualWidth);
    }

    private void OnActivity(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel window)
            window.ReportActivity();
    }

    private void OnOverlayChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != ContentControl.ContentProperty || e.NewValue != null)
            return;
        Dispatcher.UIThread.Post(() => RestoreFocus(null));
    }

    internal bool HasOverlay => FindTopOverlay() != null;

    private void UpdateWindowActive(bool isActive)
    {
        if (DataContext is MainWindowViewModel viewModel)
            viewModel.IsWindowActive = isActive;
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        UpdateWindowActive(false);
        var focused = FocusManager?.GetFocusedElement();
        // A popup owned by this window can take focus while the app is still active.
        if (focused is Visual visual && TopLevel.GetTopLevel(visual) is WindowBase { IsActive: true })
            return;
        _focusedBeforeDeactivate = focused;
        FocusManager?.Focus(null);
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        UpdateWindowActive(true);
        var previousFocus = _focusedBeforeDeactivate;
        _focusedBeforeDeactivate = null;
        RestoreFocus(previousFocus);
    }

    private void RestoreFocus(IInputElement? previousFocus)
    {
        // A click into the window may have focused a control before Activated arrived.
        if (!IsActive || FocusManager?.GetFocusedElement() != null)
            return;

        if (FindTopOverlay() is { } overlay)
        {
            if (CanRestoreFocus(previousFocus, overlay))
                previousFocus!.Focus();
            else
                overlay.Focus();
            return;
        }

        if (previousFocus is Visual visual && TopLevel.GetTopLevel(visual) != this && CanRestoreFocus(previousFocus))
        {
            previousFocus.Focus();
            return;
        }

        if (ChatHost.Presenter?.Child is ChatView chatView)
            chatView.FocusOnWindowActivated(previousFocus);
        else if (CanRestoreFocus(previousFocus))
            previousFocus!.Focus();
    }

    /// <summary>The topmost screen or dialog covering the chat, if any.</summary>
    private Control? FindTopOverlay()
    {
        if (DialogHosts.ItemCount > 0)
            return DialogHosts.ContainerFromIndex(DialogHosts.ItemCount - 1)?.FindDescendantOfType<UserControl>();
        var child = _overlayHosts.FirstOrDefault(host => host.Content != null)?.Presenter?.Child;
        return child == null || child.Focusable ? child : child.FindDescendantOfType<LoginView>() ?? child;
    }

    internal static bool CanRestoreFocus(IInputElement? element, Visual? within = null)
        => element is Control control
            && control.IsAttachedToVisualTree()
            && control.IsEffectivelyVisible
            && control.IsEffectivelyEnabled
            && (within == null || ReferenceEquals(control, within) || within.IsVisualAncestorOf(control));

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_isSessionClosed || e.Cancel || DataContext is not MainWindowViewModel viewModel)
            return;

        // Stop the sync cleanly before the window goes away.
        e.Cancel = true;
        try
        {
            await viewModel.CloseAsync().WaitAsync(ShutdownTimeout);
        }
        catch (TimeoutException)
        {
        }
        _isSessionClosed = true;
        Close();
    }
}
