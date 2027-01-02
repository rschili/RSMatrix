using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class RoomWindow : Window
{
    private readonly MainWindow? _main;

    public RoomWindow() => InitializeComponent();

    internal RoomWindow(MainWindow main, ConversationPaneViewModel pane) : this()
    {
        _main = main;
        Conversation.DataContext = pane;
        DataContext = main.DataContext;
        main.TrackActivity(this);
        pane.PropertyChanged += OnPaneChanged;
        Activated += (_, _) =>
        {
            pane.IsWindowActive = true;
            RestoreFocus();
        };
        Deactivated += (_, _) => pane.IsWindowActive = false;
        DialogHosts.ContainerClearing += (_, _) => Dispatcher.UIThread.Post(RestoreFocus);
        Closed += (_, _) =>
        {
            pane.PropertyChanged -= OnPaneChanged;
            pane.IsWindowActive = false;
            pane.CloseDetachedWindow();
            Conversation.DataContext = null;
        };
    }

    internal void MoveBack()
    {
        if (Conversation.DataContext is ConversationPaneViewModel pane)
            _main?.MoveBack(pane);
    }

    private void RestoreFocus()
    {
        if (!IsActive || FocusManager?.GetFocusedElement() != null)
            return;
        if (DialogHosts.ItemCount > 0)
            DialogHosts.ContainerFromIndex(DialogHosts.ItemCount - 1)?.FindDescendantOfType<UserControl>()?.Focus();
        else
            Conversation.FocusOnWindowActivated(null);
    }

    private void OnPaneChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Finish rebinding the timeline before closing its window.
        if (e.PropertyName == nameof(ConversationPaneViewModel.SelectedConversation) && sender is ConversationPaneViewModel { SelectedConversation: null })
            Dispatcher.UIThread.Post(Close);
    }
}
