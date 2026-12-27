using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Reactive;
using Avalonia.VisualTree;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Controls;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class ChatView : UserControl
{
    private ChatViewModel? _viewModel;

    public ChatView()
    {
        InitializeComponent();
        // Tunnel, so Enter sends before the text box turns it into a line break.
        Composer.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        StatusBox.KeyDown += OnStatusBoxKeyDown;
        SearchBox.AddHandler(KeyDownEvent, OnSearchBoxKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnSearchKeyDown);
        // Any input in the app counts as activity for the presence, also when a control handled it.
        AddHandler(PointerMovedEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(MediaImageView.ViewRequestedEvent, OnImageViewRequested);
        AddHandler(RichTextBlock.LinkClickedEvent, OnLinkClicked);
        PinnedPopupBorder.AddHandler(MediaImageView.ViewRequestedEvent, OnPinnedImageViewRequested);
        PinnedPopupBorder.AddHandler(RichTextBlock.LinkClickedEvent, OnPinnedLinkClicked);
        CardContent.AddHandler(MediaImageView.ViewRequestedEvent, OnCardImageViewRequested);
        CardContent.AddHandler(RichTextBlock.LinkClickedEvent, OnCardLinkClicked);
        Composer.AddHandler(TextBox.PastingFromClipboardEvent, OnComposerPasting);
        Composer.PropertyChanged += OnComposerPropertyChanged;
        Composer.LostFocus += (_, _) => _viewModel?.SelectedConversation?.CloseMentionSuggestions();
        ConversationArea.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        ConversationArea.AddHandler(DragDrop.DropEvent, OnDrop);
        Card.SelectContent = content => content switch
        {
            ChatUser user => _viewModel?.GetUserCard(user),
            ChatViewModel chat => chat.GetOwnCard(),
            RoomViewModel room => room,
            MessageViewModel message => _viewModel?.GetReplyCard(message),
            _ => null,
        };
        AddHandler(DoubleTappedEvent, OnUserDoubleTapped);
    }

    private void OnSidebarEntryPressed(object? sender, PointerPressedEventArgs e)
    {
        // Opening a subspace context menu should leave the conversation selected.
        if (sender is Grid { DataContext: SidebarEntry { Item: SubspaceHeaderViewModel } })
            e.Handled = true;
    }

    /// <summary>Double-clicking a member or a sender's name or avatar opens the direct chat with them.</summary>
    private void OnUserDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source || _viewModel is not { } chat)
            return;
        var user = source.GetSelfAndVisualAncestors().OfType<Control>().Select(HoverCard.GetContent).OfType<ChatUser>().FirstOrDefault();
        if (user == null || chat.GetUserCard(user) is not { CanMessage: true } card)
            return;
        card.MessageCommand.Execute(null);
        e.Handled = true;
    }

    private bool _isPastingText;

    /// <summary>Files and pictures on the clipboard open the upload dialog; text is pasted as usual.</summary>
    private async void OnComposerPasting(object? sender, RoutedEventArgs e)
    {
        if (_isPastingText || _viewModel is not { } chat || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        // Reading the clipboard takes a moment; the text is pasted afterwards if there's no file.
        e.Handled = true;
        IReadOnlyList<UploadSource>? uploads = null;
        try
        {
            uploads = await ReadUploadsAsync(clipboard);
        }
        catch (Exception ex)
        {
            chat.ReportIssue($"Couldn't read the clipboard: {ex.Message}");
            return;
        }
        if (uploads != null)
        {
            chat.OpenUploads(uploads);
            return;
        }
        _isPastingText = true;
        try
        {
            Composer.Paste();
        }
        finally
        {
            _isPastingText = false;
        }
    }

    private static readonly (string MimeType, string FileName)[] WaylandImageTypes =
    [
        ("image/png", "image.png"),
        ("image/jpeg", "image.jpg"),
    ];

    private static async Task<IReadOnlyList<UploadSource>?> ReadUploadsAsync(IClipboard clipboard)
    {
        if (await clipboard.TryGetFilesAsync() is { } items && items.OfType<IStorageFile>().ToList() is { Count: > 0 } files)
            return await Task.WhenAll(files.Select(ToUploadAsync));
        // Some apps put a picture next to copied text; the text is what the user meant then.
        if (!string.IsNullOrEmpty(await clipboard.TryGetTextAsync()))
            return null;
        return await ReadImageUploadAsync(clipboard) is { } image ? [image] : null;
    }

    private static async Task<UploadSource?> ReadImageUploadAsync(IClipboard clipboard)
    {
        try
        {
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap == null)
                return null;
            using var png = new MemoryStream();
            bitmap.Save(png, new PngBitmapEncoderOptions());
            var content = png.ToArray();
            return new UploadSource("image.png", content.Length, () => new MemoryStream(content, writable: false));
        }
        catch (ArgumentException) when (IsWaylandSession())
        {
            if (await TryReadWaylandClipboardImageAsync() is { } image)
                return image;
            throw;
        }
    }

    private static bool IsWaylandSession()
        => OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    /// <summary>
    /// Workaround for KWin's Wayland-to-X11 clipboard bridge under XWayland. Avalonia uses X11 on Linux, so payloads
    /// above 63 KB travel over X11's chunked INCR protocol. In KWin's <c>TransferWltoX</c>, a fast X11 reader can
    /// trigger <c>flushSourceData</c> on a half-filled 63 KB chunk, which sends the full 63 KB buffer padded with
    /// uninitialized heap bytes and makes <see cref="ClipboardExtensions.TryGetBitmapAsync"/> fail PNG decoding with
    /// <see cref="ArgumentException"/>. Reading directly from Wayland with <c>wl-paste</c> bypasses XWayland; drop
    /// this once the app runs on native Wayland or KWin fixes the bridge.
    /// </summary>
    private static async Task<UploadSource?> TryReadWaylandClipboardImageAsync()
    {
        foreach (var (mimeType, fileName) in WaylandImageTypes)
        {
            var content = await TryRunWlPasteAsync(mimeType);
            if (content is not { Length: > 0 })
                continue;
            try
            {
                using var _ = new Bitmap(new MemoryStream(content, writable: false));
            }
            catch (ArgumentException)
            {
                continue;
            }
            return new UploadSource(fileName, content.Length, () => new MemoryStream(content, writable: false));
        }
        return null;
    }

    private static async Task<byte[]?> TryRunWlPasteAsync(string mimeType)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("wl-paste")
            {
                ArgumentList = { "--no-newline", "--type", mimeType },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        try
        {
            if (!process.Start())
                return null;
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            return null;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var output = new MemoryStream();
            var readOutput = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            var readError = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(readOutput, readError);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? output.ToArray() : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }

    /// <summary>Reads from the file's path when it has one, which keeps large files out of memory.</summary>
    private static async Task<UploadSource> ToUploadAsync(IStorageFile file)
    {
        if (file.TryGetLocalPath() is { } path)
            return new UploadSource(file.Name, new FileInfo(path).Length, () => File.OpenRead(path));
        await using var stream = await file.OpenReadAsync();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var content = memory.ToArray();
        return new UploadSource(file.Name, content.Length, () => new MemoryStream(content, writable: false));
    }

    private async void OnAttachClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } chat || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Send files", AllowMultiple = true });
        await OpenUploadsAsync(chat, files);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
        => e.DragEffects = _viewModel?.SelectedConversation != null && e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy : DragDropEffects.None;

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (_viewModel is { } chat && e.DataTransfer.TryGetFiles() is { } items)
            await OpenUploadsAsync(chat, items.OfType<IStorageFile>().ToList());
    }

    /// <summary>Files that can't be read are reported; the others still open.</summary>
    private static async Task OpenUploadsAsync(ChatViewModel chat, IReadOnlyList<IStorageFile> files)
    {
        var uploads = new List<UploadSource>();
        foreach (var file in files)
        {
            try
            {
                uploads.Add(await ToUploadAsync(file));
            }
            catch (Exception ex)
            {
                chat.ReportIssue($"Couldn't read {file.Name}: {ex.Message}");
            }
        }
        chat.OpenUploads(uploads);
    }

    private void OnLinkClicked(object? sender, LinkClickedEventArgs e)
    {
        if (_viewModel?.OpenRoomLink(e.Link) == true)
            e.Handled = true;
    }

    private void OnPinnedLinkClicked(object? sender, LinkClickedEventArgs e)
    {
        if (_viewModel?.OpenRoomLink(e.Link) == true)
        {
            _viewModel.PinnedMessages.IsOpen = false;
            e.Handled = true;
        }
    }

    private void OnImageViewRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Source is MediaImageView { Media: { } media } && MediaImageView.GetLoader(this) is { } loader)
            Viewer.Open(media, loader);
    }

    private void OnPinnedImageViewRequested(object? sender, RoutedEventArgs e)
    {
        if (_viewModel != null)
            _viewModel.PinnedMessages.IsOpen = false;
        OnImageViewRequested(sender, e);
    }

    private void OnCardLinkClicked(object? sender, LinkClickedEventArgs e)
    {
        if (_viewModel?.OpenRoomLink(e.Link) == true)
        {
            Card.CloseCard();
            e.Handled = true;
        }
    }

    private void OnCardImageViewRequested(object? sender, RoutedEventArgs e)
    {
        Card.CloseCard();
        OnImageViewRequested(sender, e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            window.Activated += OnWindowActivated;
            window.Deactivated += OnWindowDeactivated;
            _viewModel?.IsWindowActive = window.IsActive;
        }
        _defaultRoomListWidthSubscription = this.GetResourceObservable("SidebarWidth").Subscribe(new AnonymousObserver<object?>(value =>
        {
            if (value is double width)
                _defaultRoomListWidth = width;
            ApplyRoomListWidth();
        }));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            window.Activated -= OnWindowActivated;
            window.Deactivated -= OnWindowDeactivated;
        }
        _defaultRoomListWidthSubscription?.Dispose();
        _defaultRoomListWidthSubscription = null;
    }

    private double _defaultRoomListWidth = 250;
    private IDisposable? _defaultRoomListWidthSubscription;

    private ColumnDefinition RoomListColumn => ChatLayout.ColumnDefinitions[1];

    private void ApplyRoomListWidth()
        => RoomListColumn.Width = new GridLength(_viewModel?.RoomListWidth ?? _defaultRoomListWidth);

    private void OnRoomListResized(object? sender, VectorEventArgs e)
    {
        if (_viewModel != null)
            _viewModel.RoomListWidth = Math.Round(RoomListColumn.ActualWidth);
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        _viewModel?.Presence.ReportActivity();
        _viewModel?.IsWindowActive = true;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => _viewModel?.IsWindowActive = false;

    private void OnActivity(object? sender, RoutedEventArgs e) => _viewModel?.Presence.ReportActivity();

    private void OnPresenceMenuOpening(object? sender, EventArgs e) => _viewModel?.Presence.BeginStatusEdit();

    private void OnStatusBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _viewModel is not { } chat)
            return;
        e.Handled = true;
        chat.Presence.SaveStatusCommand.Execute(null);
        PresenceButton.Flyout?.Hide();
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _viewModel is not { } chat)
            return;
        e.Handled = true;
        chat.Search.SearchCommand.Execute(null);
    }

    /// <summary>Ctrl+F goes to the search box. Esc closes the search, unless something on the way handled it already.</summary>
    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is not { } chat || e.Handled)
            return;
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control && SearchBox.IsEffectivelyVisible)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && chat.Search.CanClose)
        {
            e.Handled = true;
            chat.Search.CloseCommand.Execute(null);
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
            _viewModel.ComposerFocusRequested -= OnComposerFocusRequested;
        _viewModel = DataContext as ChatViewModel;
        if (_viewModel != null)
            _viewModel.ComposerFocusRequested += OnComposerFocusRequested;
        if (TopLevel.GetTopLevel(this) is Window window)
            _viewModel?.IsWindowActive = window.IsActive;
        ApplyRoomListWidth();
    }

    internal void FocusOnWindowActivated(IInputElement? previousFocus)
    {
        if (FindTopDialog() is { } dialog)
        {
            if (MainWindow.CanRestoreFocus(previousFocus, dialog))
                previousFocus!.Focus();
            else
                dialog.Focus();
            return;
        }
        if (Viewer.IsVisible)
        {
            if (MainWindow.CanRestoreFocus(previousFocus, Viewer))
                previousFocus!.Focus();
            else
                Viewer.Focus();
            return;
        }
        if (_viewModel?.Threads.IsOpen == true || _viewModel?.PinnedMessages.IsOpen == true || PresenceButton.Flyout?.IsOpen == true)
        {
            if (MainWindow.CanRestoreFocus(previousFocus))
                previousFocus!.Focus();
            return;
        }
        if (Composer.IsEffectivelyVisible && Composer.IsEffectivelyEnabled)
            Composer.Focus();
    }

    /// <summary>While a dialog is open, the focus goes back there, so Esc still closes it.</summary>
    private void OnComposerFocusRequested()
    {
        if (TopLevel.GetTopLevel(this) is Window { IsActive: false })
            return;
        if (TopLevel.GetTopLevel(this) is MainWindow { HasOverlay: true })
            return;
        if (FindTopDialog() is { } dialog)
        {
            dialog.Focus();
            return;
        }
        if (Viewer.IsVisible)
        {
            Viewer.Focus();
            return;
        }
        if (Composer.IsEffectivelyVisible && Composer.IsEffectivelyEnabled)
            Composer.Focus();
    }

    private Control? FindTopDialog()
    {
        for (var i = DialogHosts.Children.Count - 1; i >= 0; i--)
        {
            if (DialogHosts.Children[i] is ContentControl { Content: not null, Presenter.Child: { } dialog })
                return dialog;
        }
        return null;
    }

    /// <summary>The suggestions follow the caret, which also moves while typing.</summary>
    private void OnComposerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.CaretIndexProperty && Composer.IsFocused && _viewModel?.SelectedConversation is { } conversation)
            _ = conversation.UpdateMentionSuggestionsAsync(Composer.CaretIndex);
    }

    private void OnMentionSuggestionTapped(object? sender, TappedEventArgs e)
    {
        if (_viewModel?.SelectedConversation?.AcceptMentionSuggestion() is { } caretIndex)
            Composer.CaretIndex = caretIndex;
    }

    /// <summary>While suggestions show, the arrow keys pick one, Enter or Tab puts it in, and Esc hides them.</summary>
    private bool HandleMentionSuggestionKey(ConversationViewModel conversation, KeyEventArgs e)
    {
        if (!conversation.HasMentionSuggestions || e.KeyModifiers != KeyModifiers.None)
            return false;
        switch (e.Key)
        {
            case Key.Up:
                conversation.MoveMentionSelection(-1);
                return true;
            case Key.Down:
                conversation.MoveMentionSelection(1);
                return true;
            case Key.Enter or Key.Tab:
                if (conversation.AcceptMentionSuggestion() is { } caretIndex)
                    Composer.CaretIndex = caretIndex;
                return true;
            case Key.Escape:
                conversation.CloseMentionSuggestions();
                return true;
            default:
                return false;
        }
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        var conversation = _viewModel?.SelectedConversation;
        if (conversation != null && HandleMentionSuggestionKey(conversation, e))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && conversation is { IsEditing: true })
        {
            e.Handled = true;
            conversation.CancelEditCommand.Execute(null);
            return;
        }
        if (e.Key == Key.Escape && conversation is { IsReplying: true })
        {
            e.Handled = true;
            conversation.CancelReplyCommand.Execute(null);
            return;
        }
        if (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.None && conversation is { IsEditing: false, Draft.Length: 0 })
        {
            e.Handled = true;
            conversation.EditLastMessage();
            return;
        }
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None)
            return;
        e.Handled = true;
        if (conversation?.SendCommand.CanExecute(null) == true)
            conversation.SendCommand.Execute(null);
    }

    private void OnMoreThreadsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MoreThreadsViewModel more } button || _viewModel is not { } chat)
            return;
        var menu = new MenuFlyout { Placement = PlacementMode.RightEdgeAlignedTop };
        foreach (var thread in more.Threads)
        {
            var item = new MenuItem { Header = thread.Title };
            item.Click += (_, _) => chat.SelectedConversation = thread;
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }
}
