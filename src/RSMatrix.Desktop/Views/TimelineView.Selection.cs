using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.Controls;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class TimelineView
{
    private readonly TextSelection _selection;

    private void OnDocumentAttached(object? sender, VisualTreeAttachmentEventArgs e)
        => _selection.Documents.Add((MessageDocumentView)sender!);

    private void OnDocumentDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        var document = (MessageDocumentView)sender!;
        _selection.Documents.Remove(document);
        document.SelectText(default);
    }

    private sealed class TextSelection
    {
        private readonly TimelineView _view;
        private TimelineTextPosition? _anchor;
        private TimelineTextPosition? _active;
        private IPointer? _pointer;
        private Point _pointerPosition;
        private TimeSpan? _lastFrame;
        private bool _frameRequested;

        public HashSet<MessageDocumentView> Documents { get; } = [];

        public TextSelection(TimelineView view)
        {
            _view = view;
            view.Focusable = true;
            view.IsTabStop = false;
            view.AddHandler(PointerPressedEvent, Pressed, RoutingStrategies.Tunnel);
            view.AddHandler(PointerMovedEvent, Moved, RoutingStrategies.Tunnel);
            view.AddHandler(PointerReleasedEvent, Released, RoutingStrategies.Tunnel);
            view.AddHandler(PointerReleasedEvent, NativeReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            view.AddHandler(SelectableTextBlock.CopyingToClipboardEvent, NativeCopy);
            view.KeyDown += KeyDown;
            view.PointerCaptureLost += (_, _) => _pointer = null;
            view.DetachedFromVisualTree += (_, _) => Clear();
            view.LayoutUpdated += (_, _) => UpdateHighlights();
        }

        private TimelineTextRange? Range => _view._conversation is { } conversation && _anchor != null && _active != null
            ? new TimelineTextRange(conversation.Timeline.Items, conversation.ThreadRoot, _anchor, _active) : null;

        private bool Includes(MessageViewModel message) => Range?.SelectionFor(message) is { } selection && selection != default;

        public void Clear()
        {
            if (_anchor == null)
                return;
            if (_pointer?.Captured == _view)
                _pointer.Capture(null);
            _pointer = null;
            _anchor = _active = null;
            foreach (var document in Documents)
                document.SelectText(default);
        }

        private void Pressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.Pointer.Type != PointerType.Mouse)
                return;
            var text = (e.Source as Visual)?.FindAncestorOfType<SelectableTextBlock>(true);
            var properties = e.GetCurrentPoint(_view).Properties;
            if (properties.IsRightButtonPressed && text?.DataContext is MessageViewModel message && Includes(message))
            {
                e.Handled = true;
                return;
            }
            if (!properties.IsLeftButtonPressed)
                return;
            if (text == null)
            {
                if ((e.Source as Visual)?.FindAncestorOfType<Button>(true) == null)
                    Clear();
                return;
            }
            if (PositionIn(text, Hit(text, e.GetPosition(text))) is not { } position)
                return;
            _pointerPosition = e.GetPosition(_view.Scroller);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && Range is { IsValid: true })
            {
                _pointer = e.Pointer;
                SelectTo(position);
                e.Handled = true;
                return;
            }
            Clear();
            _pointer = e.Pointer;
            _anchor = _active = position;
        }

        private void Moved(object? sender, PointerEventArgs e)
        {
            if (_pointer != e.Pointer)
                return;
            if (!e.GetCurrentPoint(_view).Properties.IsLeftButtonPressed)
            {
                _pointer = null;
                return;
            }
            _pointerPosition = e.GetPosition(_view.Scroller);
            var next = NearestText();
            if (next == null)
                return;
            // Leave clicks, double-clicks and dragging inside one block to Avalonia.
            var sameBlock = next.Message == _anchor?.Message && next.Position.Block == _anchor.Position.Block;
            if (_pointer.Captured != _view && sameBlock && EdgeSpeed == 0)
                return;
            SelectTo(next);
            e.Handled = true;
            if (EdgeSpeed != 0)
                RequestFrame();
        }

        private void SelectTo(TimelineTextPosition position)
        {
            if (_pointer!.Captured != _view)
            {
                _pointer.Capture(_view);
                _view.Focus();
            }
            _active = position;
            UpdateHighlights();
        }

        private void Released(object? sender, PointerReleasedEventArgs e)
        {
            if (e.InitialPressMouseButton == MouseButton.Right &&
                (e.Source as Visual)?.FindAncestorOfType<SelectableTextBlock>(true) is { DataContext: MessageViewModel message } text && Includes(message))
            {
                var menu = new MenuFlyout();
                menu.Items.Add(_view.CreateMenuItem("Copy", "CopyIcon", Copy));
                menu.ShowAt(text, true);
                e.Handled = true;
                return;
            }
            if (_pointer != e.Pointer || _pointer.Captured != _view || e.InitialPressMouseButton != MouseButton.Left)
                return;
            _pointer = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        private void NativeReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (e.InitialPressMouseButton != MouseButton.Left || e.Source is not SelectableTextBlock text || text.SelectionStart == text.SelectionEnd)
                return;
            // The focused block can disappear on the next scroll, taking keyboard copy with it.
            RememberNativeSelection(text);
            _view.Focus();
            UpdateHighlights();
        }

        private void RememberNativeSelection(SelectableTextBlock text)
        {
            if (PositionIn(text, text.SelectionStart) is not { } start)
                return;
            _anchor = start;
            _active = new(start.Message, new(start.Position.Block, text.SelectionEnd));
        }

        private TimelineTextPosition? PositionIn(SelectableTextBlock text, int offset)
        {
            var document = Documents.FirstOrDefault(d => d.TextBlocks.Contains(text));
            return document?.DataContext is MessageViewModel message
                ? new(message, new(document.TextBlocks.IndexOf(text), offset)) : null;
        }

        private void NativeCopy(object? sender, RoutedEventArgs e)
        {
            if (e.Source is not SelectableTextBlock { DataContext: MessageViewModel } text)
                return;
            e.Handled = true;
            RememberNativeSelection(text);
            Copy();
        }

        private void KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && _anchor != null)
                Clear();
            else if (_view.IsFocused && Application.Current?.PlatformSettings?.HotkeyConfiguration.Copy.Any(key => key.Matches(e)) == true)
                Copy();
            else
                return;
            e.Handled = true;
        }

        private void Copy()
        {
            if (Range?.Copy(IsRevealed) is { Length: > 0 } text)
                _view.CopyAsync(text);
        }

        private bool IsRevealed(TextInline inline)
            => Documents.Any(d => d.TextBlocks.Any(t => t is RichTextBlock rich && rich.IsRevealed(inline)));

        private static int Hit(SelectableTextBlock text, Point point)
            => text.TextLayout.HitTestPoint(point - new Point(text.Padding.Left, text.Padding.Top)).TextPosition;

        private TimelineTextPosition? NearestText()
        {
            SelectableTextBlock? nearest = null;
            var local = default(Point);
            var best = (double.PositiveInfinity, double.PositiveInfinity);
            foreach (var document in Documents)
            {
                if (!document.IsEffectivelyVisible || document.DataContext is not MessageViewModel)
                    continue;
                foreach (var text in document.TextBlocks)
                {
                    if (text.Bounds.Height == 0 || _view.Scroller.TranslatePoint(_pointerPosition, text) is not { } point)
                        continue;
                    var dx = point.X - Math.Clamp(point.X, 0, text.Bounds.Width);
                    var dy = point.Y - Math.Clamp(point.Y, 0, text.Bounds.Height);
                    // Choose the line first, then the nearest cell within a table row.
                    var distance = (Math.Abs(dy), Math.Abs(dx));
                    if (distance.CompareTo(best) >= 0)
                        continue;
                    best = distance;
                    nearest = text;
                    local = point;
                }
            }
            return nearest == null ? null : PositionIn(nearest, Hit(nearest, local));
        }

        private void UpdateHighlights()
        {
            if (_anchor == null || (_pointer == null && _anchor == _active))
                return;
            if (_pointer != null && _pointer.Captured != _view)
                return;
            var range = Range;
            if (range is not { IsValid: true })
                Clear();
            else
            {
                foreach (var document in Documents)
                    document.SelectText(document.DataContext is MessageViewModel message ? range.SelectionFor(message) : default);
            }
        }

        private double EdgeSpeed
        {
            get
            {
                const double edge = 32;
                var y = _pointerPosition.Y;
                var scroller = _view.Scroller;
                if (y < edge && scroller.Offset.Y > 0)
                    return -700 * Math.Min(1, (edge - y) / edge);
                var bottom = scroller.Viewport.Height - edge;
                if (y > bottom && scroller.Offset.Y < scroller.ScrollBarMaximum.Y)
                    return 700 * Math.Min(1, (y - bottom) / edge);
                return 0;
            }
        }

        private void RequestFrame()
        {
            if (_frameRequested || TopLevel.GetTopLevel(_view) is not { } window)
                return;
            _frameRequested = true;
            window.RequestAnimationFrame(Scroll);
        }

        private void Scroll(TimeSpan time)
        {
            _frameRequested = false;
            if (_pointer?.Captured != _view || EdgeSpeed == 0)
            {
                _lastFrame = null;
                return;
            }
            var seconds = _lastFrame is { } last ? Math.Min(0.05, (time - last).TotalSeconds) : 1.0 / 60;
            _lastFrame = time;
            var scroller = _view.Scroller;
            _view._wheelTarget = null;
            scroller.Offset = new Vector(scroller.Offset.X, scroller.Offset.Y + EdgeSpeed * seconds);
            RequestFrame();
        }

        public void OnScrolled()
        {
            if (_pointer?.Captured != _view || NearestText() is not { } next)
                return;
            SelectTo(next);
            if (EdgeSpeed != 0)
                RequestFrame();
        }
    }
}
