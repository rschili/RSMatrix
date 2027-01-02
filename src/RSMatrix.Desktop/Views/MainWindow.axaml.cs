using System.ComponentModel;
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
    private readonly Dictionary<ConversationPaneViewModel, RoomWindow> _roomWindows = [];
    private const double WorkspaceMinWidth = 720;
    private const double RoomListMinWidth = 240;
    private double? _previousWidth;
    private double? _roomListWindowWidth;
    private bool _isRoomListWindow;
    private bool _wasMaximized;
    private bool _isClosing;
    private bool _isSessionClosed;
    private IInputElement? _focusedBeforeDeactivate;

    public MainWindow()
    {
        InitializeComponent();
        TrackActivity(this);
        DialogHosts.ContainerPrepared += (_, _) =>
        {
            if (_roomWindows.Values.Any(window => window.IsActive))
                RestoreAndActivate(this);
        };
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
        if (DataContext is not MainWindowViewModel workspace)
            return;
        workspace.RoomNavigation.ActivatePane = ActivatePane;
        workspace.RoomNavigation.ShowWindow = ShowRoomWindow;
        if (workspace.RoomListWidth is { } width)
            Workspace.ColumnDefinitions[0].Width = new GridLength(width);
        workspace.PropertyChanged += OnWorkspaceChanged;
        UpdateRoomListWindow(workspace);
    }

    private void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is MainWindowViewModel workspace && e.PropertyName is nameof(workspace.SeparateChatWindows)
            or nameof(workspace.IsWorkspaceVisible) or nameof(workspace.IsWorkspaceEnabled))
            UpdateRoomListWindow(workspace);
    }

    private void UpdateRoomListWindow(MainWindowViewModel workspace)
    {
        var sidebar = Workspace.ColumnDefinitions[0];
        Grid.SetColumnSpan(Navigation, workspace.SeparateChatWindows ? 2 : 1);
        // A saved splitter width must not clip the menu when the window gets narrower.
        sidebar.SharedSizeGroup = workspace.SeparateChatWindows ? null : "Navigation";
        sidebar.MaxWidth = workspace.SeparateChatWindows ? RoomListMinWidth : 500;
        if (workspace.SeparateChatWindows && workspace.IsWorkspaceVisible && workspace.IsWorkspaceEnabled)
        {
            if (_isRoomListWindow)
                return;
            _isRoomListWindow = true;
            if (_previousWidth == null)
            {
                _wasMaximized = WindowState == WindowState.Maximized;
                if (_wasMaximized)
                    WindowState = WindowState.Normal;
                _previousWidth = Width;
            }
            MinWidth = RoomListMinWidth;
            Width = _roomListWindowWidth ?? Math.Max(MinWidth, sidebar.Width.Value);
            return;
        }

        if (_isRoomListWindow)
        {
            _isRoomListWindow = false;
            _roomListWindowWidth = Width;
            MinWidth = WorkspaceMinWidth;
            Width = Math.Max(MinWidth, _roomListWindowWidth.Value);
        }
        if (!workspace.SeparateChatWindows && _previousWidth is { } previous)
        {
            _previousWidth = null;
            Width = previous;
            if (_wasMaximized)
                WindowState = WindowState.Maximized;
        }
    }

    private void OnNavigationResized(object? sender, VectorEventArgs e)
    {
        if (DataContext is MainWindowViewModel window)
            window.RoomListWidth = Math.Round(Workspace.ColumnDefinitions[0].ActualWidth);
    }

    private void ActivatePane(ConversationPaneViewModel pane)
    {
        if (!IsActive && !_roomWindows.Values.Any(window => window.IsActive))
            return;
        if (_roomWindows.TryGetValue(pane, out var detached))
            RestoreAndActivate(detached);
        else if (!IsActive)
            RestoreAndActivate(this);
    }

    internal void OpenInNewWindow(RoomViewModel room)
    {
        if (DataContext is MainWindowViewModel workspace && workspace.OpenInNewWindow(room) != null)
        {
            // The window manager can decline a request to transfer focus.
            Dispatcher.UIThread.Post(() => UpdateWindowActive(IsActive), DispatcherPriority.Background);
        }
    }

    private void ShowRoomWindow(ConversationPaneViewModel pane, bool activate)
    {
        try
        {
            var window = new RoomWindow(this, pane) { ShowActivated = activate };
            window.Closed += (_, _) => _roomWindows.Remove(pane);
            _roomWindows.Add(pane, window);
            window.Show();
        }
        catch
        {
            _roomWindows.Remove(pane);
            if (pane.Chat.NavigationState.SeparateChatWindows)
                pane.Show(null);
            else
                pane.MoveToMainWindow();
            throw;
        }
    }

    internal void MoveBack(ConversationPaneViewModel pane)
    {
        if (pane.Dialogs.IsOpen && _roomWindows.TryGetValue(pane, out var window))
        {
            RestoreAndActivate(window);
            return;
        }
        pane.MoveToMainWindow();
        RestoreAndActivate(this);
    }

    private static void RestoreAndActivate(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }

    internal void TrackActivity(Window window)
    {
        window.AddHandler(PointerMovedEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(PointerPressedEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(PointerWheelChangedEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(KeyDownEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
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

        e.Cancel = true;
        if (_isClosing)
            return;
        _isClosing = true;
        if (_roomWindows.Count > 0 && e.CloseReason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined)
        {
            RestoreAndActivate(this);
            if (!await viewModel.Dialogs.ConfirmQuitAsync())
            {
                _isClosing = false;
                return;
            }
        }

        // Stop the sync cleanly before the window goes away.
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
