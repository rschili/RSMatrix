using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class MainWindow : Window
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(3);
    private bool _isSessionClosed;
    private IInputElement? _focusedBeforeDeactivate;

    public MainWindow()
    {
        InitializeComponent();
        Opened += (_, _) => UpdateWindowActive(IsActive);
        Activated += OnActivated;
        Deactivated += OnDeactivated;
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
        // A click into the window may have focused a control before Activated arrived.
        if (FocusManager?.GetFocusedElement() != null)
            return;

        if (FindTopOverlay() is { } overlay)
        {
            if (CanRestoreFocus(previousFocus, overlay))
                previousFocus!.Focus();
            else
                overlay.Focus();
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
        for (var i = Root.Children.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(Root.Children[i], ChatHost))
                continue;
            if (Root.Children[i] is ContentControl { Content: not null, Presenter.Child: { } overlay })
                return overlay;
        }
        return null;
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
