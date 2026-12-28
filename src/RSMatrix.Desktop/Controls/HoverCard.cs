using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace RSMatrix.Desktop.Controls;

/// <summary>
/// A card that opens like a tooltip while the pointer rests on a control, and stays open while the pointer is inside it,
/// so its buttons can be used. Clicking the control opens it right away and keeps it open until a click elsewhere, unless
/// <see cref="OpensOnClickProperty"/> is off.
/// Controls set the attached <see cref="ContentProperty"/>; the one HoverCard in their window shows it, after
/// <see cref="SelectContent"/> turned it into the card's data context. The control has the class "hoverCardOpen" while
/// its card is open. Clicking a button in the card closes it.
/// </summary>
public sealed class HoverCard : Popup
{
    public static readonly AttachedProperty<object?> ContentProperty =
        AvaloniaProperty.RegisterAttached<HoverCard, Control, object?>("Content");

    /// <summary>Where the card opens next to the control.</summary>
    public static readonly AttachedProperty<PlacementMode> PlacementModeProperty =
        AvaloniaProperty.RegisterAttached<HoverCard, Control, PlacementMode>("PlacementMode", PlacementMode.BottomEdgeAlignedLeft);

    /// <summary>Off for controls whose click does something else, like selecting a room.</summary>
    public static readonly AttachedProperty<bool> OpensOnClickProperty =
        AvaloniaProperty.RegisterAttached<HoverCard, Control, bool>("OpensOnClick", true);

    private static readonly TimeSpan OpenDelay = TimeSpan.FromMilliseconds(500);
    // Time to move the pointer from the control into the card.
    private static readonly TimeSpan CloseDelay = TimeSpan.FromMilliseconds(250);
    private static readonly ConditionalWeakTable<TopLevel, HoverCard> CardsByTopLevel = new();

    private IDisposable? _timer;
    private Control? _target;
    // Opened by a click: stays open when the pointer leaves.
    private bool _isPinned;
    private TopLevel? _topLevel;

    static HoverCard()
    {
        ContentProperty.Changed.AddClassHandler<Control>(OnContentChanged);
    }

    public HoverCard()
    {
        IsLightDismissEnabled = false;
        ShouldUseOverlayLayer = true;
    }

    public static object? GetContent(Control control) => control.GetValue(ContentProperty);

    public static void SetContent(Control control, object? value) => control.SetValue(ContentProperty, value);

    public static PlacementMode GetPlacementMode(Control control) => control.GetValue(PlacementModeProperty);

    public static void SetPlacementMode(Control control, PlacementMode value) => control.SetValue(PlacementModeProperty, value);

    public static bool GetOpensOnClick(Control control) => control.GetValue(OpensOnClickProperty);

    public static void SetOpensOnClick(Control control, bool value) => control.SetValue(OpensOnClickProperty, value);

    /// <summary>Turns a control's content into the card's data context. Null keeps the card closed.</summary>
    public Func<object, object?>? SelectContent { get; set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel != null)
            CardsByTopLevel.AddOrUpdate(_topLevel, this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CloseCard();
        if (_topLevel != null && CardsByTopLevel.TryGetValue(_topLevel, out var card) && card == this)
            CardsByTopLevel.Remove(_topLevel);
        _topLevel = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChildProperty)
        {
            if (change.OldValue is Control oldChild)
            {
                oldChild.PointerEntered -= OnCardEntered;
                oldChild.PointerExited -= OnCardExited;
                oldChild.RemoveHandler(Button.ClickEvent, OnCardButtonClick);
            }
            if (change.NewValue is Control newChild)
            {
                newChild.PointerEntered += OnCardEntered;
                newChild.PointerExited += OnCardExited;
                newChild.AddHandler(Button.ClickEvent, OnCardButtonClick);
            }
        }
    }

    private static void OnContentChanged(Control control, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.OldValue == null)
        {
            control.PointerEntered += OnControlEntered;
            control.PointerExited += OnControlExited;
            control.AddHandler(PointerPressedEvent, OnControlPressed, RoutingStrategies.Bubble, handledEventsToo: true);
            control.Tapped += OnControlTapped;
            // A quick second click is a double tap; it closes the card like a second tap.
            control.DoubleTapped += OnControlTapped;
        }
        else if (e.NewValue == null)
        {
            control.PointerEntered -= OnControlEntered;
            control.PointerExited -= OnControlExited;
            control.RemoveHandler(PointerPressedEvent, OnControlPressed);
            control.Tapped -= OnControlTapped;
            control.DoubleTapped -= OnControlTapped;
        }
    }

    private static HoverCard? FindCard(Control control)
        => TopLevel.GetTopLevel(control) is { } topLevel && CardsByTopLevel.TryGetValue(topLevel, out var card) ? card : null;

    private static void OnControlEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Control control && FindCard(control) is { } card)
            card.OnControlEntered(control);
    }

    private static void OnControlExited(object? sender, PointerEventArgs e)
    {
        if (sender is Control control && FindCard(control) is { } card && card._target == control && !card._isPinned)
            card.StartTimer(card.CloseCard, CloseDelay);
    }

    private static void OnControlPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control control && !GetOpensOnClick(control) && FindCard(control) is { } card && card._target == control)
            card.CloseCard();
    }

    private static void OnControlTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control control || !GetOpensOnClick(control) || FindCard(control) is not { } card)
            return;
        if (card.IsOpen && card._target == control && card._isPinned)
        {
            card.CloseCard();
            return;
        }
        card._target = control;
        card.ShowCard();
        card._isPinned = card.IsOpen;
    }

    private void OnControlEntered(Control control)
    {
        if (_isPinned)
            return;
        if (IsOpen && _target == control)
        {
            StopTimer();
            return;
        }
        // Moving from one control to the next while a card is open switches right away, like tooltips do.
        _target = control;
        if (IsOpen)
            ShowCard();
        else
            StartTimer(ShowCard, OpenDelay);
    }

    private void ShowCard()
    {
        StopTimer();
        if (_target is not { } target || GetContent(target) is not { } content ||
            (SelectContent is { } select ? select(content) : content) is not { } dataContext || !target.IsAttachedToVisualTree())
        {
            CloseCard();
            return;
        }
        if (Child != null)
        {
            // The navigation can show rooms from a different account than the open conversation.
            MediaImageView.SetLoader(Child, MediaImageView.GetLoader(target));
            Child.DataContext = dataContext;
        }
        (PlacementTarget as Control)?.Classes.Set("hoverCardOpen", false);
        target.Classes.Set("hoverCardOpen", true);
        PlacementTarget = target;
        Placement = GetPlacementMode(target);
        if (!IsOpen)
        {
            IsOpen = true;
            ListenForClosing(true);
        }
    }

    /// <summary>Closes the card and cancels any pending open timer.</summary>
    public void CloseCard()
    {
        StopTimer();
        _target = null;
        _isPinned = false;
        if (!IsOpen)
            return;
        (PlacementTarget as Control)?.Classes.Set("hoverCardOpen", false);
        ListenForClosing(false);
        IsOpen = false;
    }

    private void OnCardEntered(object? sender, PointerEventArgs e) => StopTimer();

    private void OnCardExited(object? sender, PointerEventArgs e)
    {
        if (IsOpen && !_isPinned)
            StartTimer(CloseCard, CloseDelay);
    }

    // The copy button shows a check mark, so the card stays for it.
    private void OnCardButtonClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not CopyButton)
            Dispatcher.UIThread.Post(CloseCard);
    }

    private void ListenForClosing(bool listen)
    {
        if (_topLevel is not { } topLevel)
            return;
        if (listen)
        {
            topLevel.AddHandler(PointerPressedEvent, OnPointerPressedAnywhere, RoutingStrategies.Tunnel, handledEventsToo: true);
            topLevel.AddHandler(PointerWheelChangedEvent, OnWheelAnywhere, RoutingStrategies.Tunnel, handledEventsToo: true);
            topLevel.AddHandler(KeyDownEvent, OnKeyDownAnywhere, RoutingStrategies.Tunnel, handledEventsToo: true);
            if (topLevel is WindowBase window)
                window.Deactivated += OnWindowDeactivated;
        }
        else
        {
            topLevel.RemoveHandler(PointerPressedEvent, OnPointerPressedAnywhere);
            topLevel.RemoveHandler(PointerWheelChangedEvent, OnWheelAnywhere);
            topLevel.RemoveHandler(KeyDownEvent, OnKeyDownAnywhere);
            if (topLevel is WindowBase window)
                window.Deactivated -= OnWindowDeactivated;
        }
    }

    private bool IsInCard(object? source) => source == Child || (source is Visual visual && Child?.IsVisualAncestorOf(visual) == true);

    // A click on the control itself is left to its tap, which pins the card or closes a pinned one.
    private void OnPointerPressedAnywhere(object? sender, PointerPressedEventArgs e)
    {
        var isOnTarget = e.Source is Visual visual && PlacementTarget is Control target && GetOpensOnClick(target)
            && (visual == target || target.IsVisualAncestorOf(visual));
        if (!IsInCard(e.Source) && !(isOnTarget && e.GetCurrentPoint(null).Properties.IsLeftButtonPressed))
            CloseCard();
    }

    private void OnWheelAnywhere(object? sender, PointerWheelEventArgs e)
    {
        if (!IsInCard(e.Source))
            CloseCard();
    }

    private void OnKeyDownAnywhere(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        CloseCard();
        e.Handled = true;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => CloseCard();

    private void StartTimer(Action action, TimeSpan delay)
    {
        StopTimer();
        _timer = DispatcherTimer.RunOnce(action, delay);
    }

    private void StopTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
