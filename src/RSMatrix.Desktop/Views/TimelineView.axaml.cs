using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Controls.Templates;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>
/// Keeps the timeline at the newest message while the reader is there, keeps the visible messages in place
/// when older ones are added above, and loads older messages when scrolling near the top, newer ones near the bottom
/// when the loaded ones end before the newest. A conversation the reader left scrolled up opens at the same place
/// again; one with <see cref="ConversationViewModel.OpenAt"/> opens there.
/// </summary>
public partial class TimelineView : UserControl
{
    public static readonly StyledProperty<MessageLayout> MessageLayoutProperty =
        AvaloniaProperty.Register<TimelineView, MessageLayout>(nameof(MessageLayout));

    private const double BottomTolerance = 40;
    private const int HistoryPreloadThreshold = 10;
    // How far below the top a conversation opened at a message shows it, leaving room for the "New" line and some context.
    private const double OpenAtViewportShare = 0.25;
    private const double OpenAtMinTop = 80;
    // Avalonia's own distance per wheel notch.
    private const double WheelStep = 50;
    // How quickly a wheel scroll catches up with its target, in seconds.
    private const double WheelEaseTime = 0.05;

    private ConversationViewModel? _conversation;
    private bool _isAtBottom = true;
    private bool _isRestorePending;
    private ScrollPosition? _anchor;
    // Where a wheel scroll is heading, and the offset it set last, to notice when something else moves the view.
    private double? _wheelTarget;
    private double _wheelOffset;
    private TimeSpan? _lastWheelFrame;
    // Where the reader left each conversation that wasn't at the newest message.
    private readonly ConditionalWeakTable<ConversationViewModel, ScrollPosition> _leftPositions = [];

    // A jump centers the message once its height is known. Otherwise keep its previous distance from the top.
    private sealed record ScrollPosition(MessageViewModel Item, double? Top);

    public TimelineView()
    {
        InitializeComponent();
        Scroller.ScrollChanged += OnScrollChanged;
        Scroller.AddHandler(PointerWheelChangedEvent, OnPointerWheelChanged, RoutingStrategies.Tunnel);
        ApplyMessageLayout();
    }

    public MessageLayout MessageLayout
    {
        get => GetValue(MessageLayoutProperty);
        set => SetValue(MessageLayoutProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MessageLayoutProperty)
            ApplyMessageLayout();
    }

    // The comfortable template is the type-based one among the item templates. The classic one takes precedence when set.
    // XAML can set the layout before InitializeComponent created the items control.
    private void ApplyMessageLayout()
    {
        if (Items != null)
            Items.ItemTemplate = MessageLayout == MessageLayout.Classic ? (IDataTemplate)Resources["ClassicMessageTemplate"]! : null;
    }

    private double _nameColumnStart;

    private void OnDividerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control edge || !e.GetCurrentPoint(edge).Properties.IsLeftButtonPressed ||
            TopLevel.GetTopLevel(this)?.DataContext is not MainWindowViewModel window)
            return;
        _nameColumnStart = e.GetPosition(this).X - window.ClassicNameWidth;
        e.Pointer.Capture(edge);
        e.Handled = true;
    }

    private void OnDividerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Captured == sender && TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel window)
            window.ClassicNameWidth = Math.Round(e.GetPosition(this).X - _nameColumnStart);
    }

    private void OnDividerReleased(object? sender, PointerCaptureLostEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel window)
            window.SaveClassicNameWidth();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_conversation != null)
        {
            _conversation.Timeline.Items.CollectionChanged -= OnItemsChanged;
            _conversation.PropertyChanged -= OnConversationPropertyChanged;
            _leftPositions.Remove(_conversation);
            if (!_isAtBottom && _anchor is { } left)
                _leftPositions.Add(_conversation, left);
        }
        _conversation = DataContext as ConversationViewModel;
        _wheelTarget = null;
        if (_conversation == null)
            return;
        _conversation.Timeline.Items.CollectionChanged += OnItemsChanged;
        _conversation.PropertyChanged += OnConversationPropertyChanged;
        if (_conversation.ScrollTarget is { } target)
        {
            _conversation.ScrollTarget = null;
            OpenAtMessage(target, center: true);
            return;
        }
        if (_leftPositions.TryGetValue(_conversation, out var position) && _conversation.Timeline.Items.Contains(position.Item))
        {
            _conversation.OpenAt = null;
            _isAtBottom = false;
            _conversation.IsAtNewest = false;
            _anchor = position;
            RestoreAfterLayout();
            return;
        }
        if (_conversation.OpenAt is { } openAt)
        {
            OpenAtMessage(openAt);
            return;
        }
        if (_conversation.HasNewerMessages)
        {
            _isAtBottom = false;
            _conversation.IsAtNewest = false;
            _anchor = null;
            ScrollToEndAfterLayout();
            return;
        }
        _isAtBottom = true;
        _conversation.IsAtNewest = true;
        _anchor = null;
        ScrollToEndAfterLayout();
    }

    // The conversation may find where to open only after the view shows it. Once the reader scrolled, it stays where they are.
    private void OnConversationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConversationViewModel.ScrollTarget) && _conversation?.ScrollTarget is { } target)
        {
            _conversation.ScrollTarget = null;
            OpenAtMessage(target, center: true);
            return;
        }
        // The loaded messages reached the newest one while the reader is at the end.
        if (e.PropertyName == nameof(ConversationViewModel.HasNewerMessages) && _conversation is { HasNewerMessages: false } && !_isRestorePending
            && Scroller.Offset.Y >= Scroller.Extent.Height - Scroller.Viewport.Height - BottomTolerance)
        {
            _isAtBottom = true;
            _conversation.IsAtNewest = true;
            return;
        }
        if (e.PropertyName != nameof(ConversationViewModel.OpenAt) || _conversation?.OpenAt is not { } openAt)
            return;
        if (_isAtBottom)
            OpenAtMessage(openAt);
        else
            _conversation.OpenAt = null;
    }

    private void OpenAtMessage(MessageViewModel message, bool center = false)
    {
        _conversation!.OpenAt = null;
        _wheelTarget = null;
        _isAtBottom = false;
        _conversation.IsAtNewest = false;
        if (message == _conversation.ThreadRoot)
        {
            _anchor = null;
            _isRestorePending = true;
            Dispatcher.UIThread.Post(ScrollToTop, DispatcherPriority.Loaded);
            return;
        }
        _anchor = new ScrollPosition(message, center ? null : Math.Max(Scroller.Viewport.Height * OpenAtViewportShare, OpenAtMinTop));
        RestoreAfterLayout();
    }

    private void ScrollToTop()
    {
        _isRestorePending = false;
        Scroller.Offset = new Vector(Scroller.Offset.X, 0);
        if (Scroller.Offset.Y >= Scroller.Extent.Height - Scroller.Viewport.Height - BottomTolerance && _conversation?.HasNewerMessages != true)
        {
            _isAtBottom = true;
            _conversation?.IsAtNewest = true;
        }
        _anchor = FindFirstVisibleMessage();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var count = _conversation?.Timeline.Items.Count ?? 0;
        var isAppend = e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex >= count - e.NewItems!.Count;
        if (isAppend)
        {
            // Sending a message jumps to it, like in other chat apps.
            if (_isAtBottom || e.NewItems!.OfType<MessageViewModel>().Any(m => m.IsPending))
            {
                _isAtBottom = true;
                if (!_isRestorePending)
                    ScrollToEndAfterLayout();
                return;
            }
            // Newer history can make room to center a jump near the end of the context.
            if (_anchor is not { Top: null } || _conversation?.HasNewerMessages != true)
                return;
        }
        _wheelTarget = null;
        RestoreAfterLayout();
    }

    private void RestoreAfterLayout()
    {
        if (_isRestorePending)
            return;
        _isRestorePending = true;
        // Lay out the new rows and restore the anchor before the first frame with those rows.
        Dispatcher.UIThread.Post(BringAnchorIntoView, DispatcherPriority.Normal);
    }

    private void BringAnchorIntoView()
    {
        UpdateLayout();
        var anchor = _anchor;
        var index = anchor == null ? -1 : Items.Items.IndexOf(anchor.Item);
        if (_isAtBottom || anchor == null || index < 0)
        {
            _isRestorePending = false;
            if (_isAtBottom)
                Scroller.ScrollToEnd();
            return;
        }
        var positioned = TryPositionAnchor(index, anchor);
        if (!positioned)
        {
            // With mixed row heights the panel can stay at the end after ScrollIntoView.
            // Retry from the known origin instead of estimating backwards from the last row.
            Items.ScrollIntoView(0);
            UpdateLayout();
            positioned = TryPositionAnchor(index, anchor);
        }
        _isRestorePending = false;
        if (positioned)
            UpdateScrollPosition(scrolled: false);
        else
            LoadMoreNearEdges();
    }

    private bool TryPositionAnchor(int index, ScrollPosition anchor)
    {
        if (Items.ContainerFromIndex(index) == null)
        {
            Items.ScrollIntoView(index);
            UpdateLayout();
        }
        if (Items.ContainerFromIndex(index) is not { } container)
            return false;
        var top = anchor.Top ?? Math.Max(0, (Scroller.Viewport.Height - container.Bounds.Height) / 2);
        // At the estimated end the virtualizer starts from the last row, losing the target.
        // Keep an overlap until layout measures the rows below it.
        if (anchor.Top == null && Items.ItemsPanelRoot is VirtualizingStackPanel panel && panel.LastRealizedIndex < Items.Items.Count - 1
            && container.TranslatePoint(default, Scroller) is { } current)
        {
            var remaining = Scroller.Extent.Height - Scroller.Viewport.Height - Scroller.Offset.Y - Items.Padding.Bottom;
            if (remaining > 1 && current.Y - top >= remaining)
            {
                Scroller.Offset = new Vector(Scroller.Offset.X, Scroller.Offset.Y + remaining - 1);
                UpdateLayout();
            }
        }
        if (!ScrollAnchor.Restore(Items, Scroller, (anchor.Item, top)))
            return false;
        UpdateLayout();
        if (Items.ContainerFromIndex(index) is not { } row || row.TranslatePoint(default, Scroller) is not { } position)
            return false;
        var viewport = Scroller.Viewport.Height;
        if (anchor.Top == null)
            return position.Y >= -1 && position.Y + Math.Min(row.Bounds.Height, viewport) <= viewport + 1;
        return position.Y < viewport && position.Y + row.Bounds.Height > 0;
    }

    private void OnJumpToNewestClick(object? sender, RoutedEventArgs e)
    {
        _wheelTarget = null;
        _anchor = null;
        _isAtBottom = true;
        _conversation?.ShowNewest();
        Scroller.ScrollToEnd();
    }

    private void ScrollToEndAfterLayout() => Dispatcher.UIThread.Post(() => Scroller.ScrollToEnd(), DispatcherPriority.Loaded);

    // Virtualization can change the offset as reactions appear, so ScrollChanged alone can look like a user scroll.
    private void OnMessageFooterSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_isAtBottom && !_isRestorePending && e.NewSize.Height > e.PreviousSize.Height &&
            sender is Control { DataContext: MessageViewModel message } && message == _conversation?.Timeline.LastMessage)
            ScrollToEndAfterLayout();
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_isRestorePending)
            return;

        var offset = Scroller.Offset.Y;
        var extent = Scroller.Extent.Height;
        var viewport = Scroller.Viewport.Height;

        // Size changes without scrolling, like a growing composer or rewrapped text, keep the reader at the bottom.
        if (_isAtBottom && e.OffsetDelta.Y == 0 && offset < extent - viewport - 1)
        {
            ScrollToEndAfterLayout();
            return;
        }

        // A preview or reaction can change the realized rows without moving the scrollbar.
        if (!_isAtBottom && e.OffsetDelta.Y == 0 && _anchor is { Top: null })
        {
            RestoreAfterLayout();
            return;
        }
        UpdateScrollPosition(scrolled: true);
    }

    private void UpdateScrollPosition(bool scrolled)
    {
        // Loaded messages that end before the newest one never hold the reader at the bottom.
        var isAtEnd = Scroller.Offset.Y >= Scroller.Extent.Height - Scroller.Viewport.Height - BottomTolerance;
        _isAtBottom = isAtEnd && _conversation?.HasNewerMessages != true;
        _conversation?.IsAtNewest = _isAtBottom;
        // Keep the selected message centered as context arrives until the reader scrolls.
        if (scrolled || _anchor is not { Top: null })
            _anchor = FindFirstVisibleMessage();
        if (!_isAtBottom && FindLastSeenMessage() is { } lastSeen)
            _conversation?.ReportSeen(lastSeen);

        LoadMoreNearEdges();
    }

    // Also called after restoring a position, since a short timeline doesn't scroll at all.
    private void LoadMoreNearEdges()
    {
        if (_conversation is not { } conversation)
            return;
        if (conversation.HasMoreHistory && conversation.LoadOlderMessagesCommand.CanExecute(null) && IsNearHistoryEdge(older: true))
            conversation.LoadOlderMessagesCommand.Execute(null);
        if (conversation.HasNewerMessages && conversation.LoadNewerMessagesCommand.CanExecute(null) && IsNearHistoryEdge(older: false))
            conversation.LoadNewerMessagesCommand.Execute(null);
    }

    private bool IsNearHistoryEdge(bool older)
    {
        var distance = older ? Scroller.Offset.Y : Scroller.Extent.Height - Scroller.Viewport.Height - Scroller.Offset.Y;
        // Let the reader start scrolling before preloading around a jump, unless we're already at the edge.
        if (_anchor is { Top: null })
            return distance <= 1;
        if (distance < 2 * Scroller.Viewport.Height)
            return true;

        // With mixed row heights the estimated distance can still be several screens at either edge.
        if (Items.ItemsPanelRoot is not VirtualizingStackPanel { FirstRealizedIndex: >= 0 } panel)
            return false;
        var messages = 0;
        var start = older ? 0 : panel.LastRealizedIndex + 1;
        var end = older ? panel.FirstRealizedIndex : Items.Items.Count;
        for (var i = start; i < end; i++)
        {
            if (Items.Items[i] is MessageViewModel && ++messages > HistoryPreloadThreshold)
                return false;
        }
        return true;
    }

    // Mouse wheels jump by a whole step, so we glide there instead. Touchpads send fractional steps, which are smooth already.
    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var delta = e.Delta.Y;
        if (delta == 0 || delta != Math.Round(delta) || e.KeyModifiers.HasFlag(KeyModifiers.Shift) ||
            TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        e.Handled = true;

        var isAnimating = _wheelTarget != null && Math.Abs(Scroller.Offset.Y - _wheelOffset) < 0.5;
        var maxOffset = Math.Max(0, Scroller.Extent.Height - Scroller.Viewport.Height);
        _wheelTarget = Math.Clamp((isAnimating ? _wheelTarget!.Value : Scroller.Offset.Y) - delta * WheelStep, 0, maxOffset);
        if (isAnimating)
            return;
        _wheelOffset = Scroller.Offset.Y;
        _lastWheelFrame = null;
        topLevel.RequestAnimationFrame(OnWheelFrame);
    }

    private void OnWheelFrame(TimeSpan time)
    {
        // Stops when the target was dropped or something else moved the view, like loading history or a new message.
        if (_wheelTarget is not { } target || Math.Abs(Scroller.Offset.Y - _wheelOffset) >= 0.5)
        {
            _wheelTarget = null;
            return;
        }
        var elapsed = _lastWheelFrame is { } last ? (time - last).TotalSeconds : 1.0 / 60;
        _lastWheelFrame = time;

        target = Math.Clamp(target, 0, Math.Max(0, Scroller.Extent.Height - Scroller.Viewport.Height));
        var offset = _wheelOffset + (target - _wheelOffset) * (1 - Math.Exp(-elapsed / WheelEaseTime));
        if (Math.Abs(target - offset) < 0.5)
        {
            offset = target;
            _wheelTarget = null;
        }
        Scroller.Offset = new Vector(Scroller.Offset.X, offset);
        _wheelOffset = Scroller.Offset.Y;
        if (_wheelTarget != null)
            TopLevel.GetTopLevel(this)?.RequestAnimationFrame(OnWheelFrame);
    }

    private void OnToggleRevealClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MessageViewModel message })
            return;
        // Pin the clicked message on screen so layout or virtualization changes don't shift the view.
        if (!_isAtBottom && Items.ContainerFromItem(message) is { } container &&
            container.TranslatePoint(default, Scroller) is { } position)
        {
            _wheelTarget = null;
            _anchor = new ScrollPosition(message, position.Y);
            RestoreAfterLayout();
        }
        message.ToggleRevealCommand.Execute(null);
    }

    private void OnAddReactionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MessageViewModel message } button)
            return;
        var picker = new ReactionPicker { DataContext = DataContext };
        var flyout = new Flyout { Content = picker, Placement = PlacementMode.BottomEdgeAlignedRight };
        picker.Picked += key =>
        {
            flyout.Hide();
            message.ToggleReactionCommand.Execute(key);
        };
        ShowPinned(flyout, button);
    }

    private void OnMessageMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MessageViewModel message } button)
            return;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        var hasTopActions = false;
        if (DataContext is ConversationViewModel conversation)
        {
            if (conversation.CanPin(message))
            {
                var isPinned = conversation.Room.IsPinned(message.EventId);
                menu.Items.Add(CreateMenuItem(isPinned ? "Unpin" : "Pin", "PinIcon",
                    () => _ = isPinned ? conversation.Room.UnpinMessageAsync(message.EventId) : conversation.Room.PinMessageAsync(message.EventId)));
                hasTopActions = true;
            }
            if (conversation.CanDelete(message))
            {
                if (message.CanEdit)
                    menu.Items.Add(CreateMenuItem("Edit", "EditIcon", () => conversation.StartEditCommand.Execute(message)));
                menu.Items.Add(CreateMenuItem("Delete…", "DeleteIcon", () => conversation.DeleteCommand.Execute(message)));
                hasTopActions = true;
            }
        }
        if (hasTopActions)
            menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem("Copy text", "CopyIcon", () => CopyAsync(message.Body)));
        menu.Items.Add(CreateMenuItem("Copy message ID", "IdIcon", () => CopyAsync(message.EventId)));
        menu.Items.Add(new Separator());
        var viewSource = CreateMenuItem("View source…", "CodeIcon", () =>
        {
            if (DataContext is ConversationViewModel conversation)
                _ = conversation.Chat.ShowSourceAsync(conversation.Room, message);
        });
        viewSource.IsEnabled = message.IsSent;
        menu.Items.Add(viewSource);
        ShowPinned(menu, button);
    }

    private MenuItem CreateMenuItem(string header, string iconKey, Action onClick)
    {
        var icon = new Avalonia.Controls.Shapes.Path { Data = (Geometry)this.FindResource(iconKey)! };
        icon.Classes.Add("icon");
        var item = new MenuItem { Header = header, Icon = icon };
        item.Click += (_, _) => onClick();
        return item;
    }

    private async void CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }

    // Keeps the hover actions of the message visible while the flyout is open.
    private static void ShowPinned(FlyoutBase flyout, Control target)
    {
        var message = target.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("message"));
        message?.Classes.Set("pinned", true);
        flyout.Closed += (_, _) => message?.Classes.Set("pinned", false);
        flyout.ShowAt(target);
    }

    // Day separators make poor anchors, because loading history can remove them.
    /// <summary>The lowest message whose end is on screen.</summary>
    private MessageViewModel? FindLastSeenMessage()
    {
        (MessageViewModel Item, double Bottom)? last = null;
        foreach (var container in Items.GetRealizedContainers())
        {
            if (container.DataContext is not MessageViewModel message ||
                container.TranslatePoint(default, Scroller) is not { } position)
                continue;
            var bottom = position.Y + container.Bounds.Height;
            if (bottom > 0 && bottom <= Scroller.Viewport.Height && (last == null || bottom > last.Value.Bottom))
                last = (message, bottom);
        }
        return last?.Item;
    }

    private ScrollPosition? FindFirstVisibleMessage()
        => ScrollAnchor.FirstVisible<MessageViewModel>(Items, Scroller) is { } first ? new ScrollPosition(first.Item, first.Top) : null;
}
