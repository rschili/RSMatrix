using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The conversation displayed in one chat view and the panels alongside it.</summary>
public sealed partial class ConversationPaneViewModel : ObservableObject
{
    private bool _openWhenVisible;

    internal ConversationPaneViewModel(ChatViewModel chat)
    {
        Chat = chat;
        OnChatVisibilityChanged();
        Search = new SearchViewModel(this);
        PinnedMessages = new PinnedMessagesViewModel(this);
        Threads = new ThreadsPopupViewModel(this);
    }

    public ChatViewModel Chat { get; }
    public WorkspaceDialogs Dialogs { get; internal set; } = new();
    public bool IsDetached => this != Chat.MainPane;
    public SearchViewModel Search { get; }
    public PinnedMessagesViewModel PinnedMessages { get; }
    public ThreadsPopupViewModel Threads { get; }
    public event Action? ComposerFocusRequested;

    internal void RequestComposerFocus() => ComposerFocusRequested?.Invoke();

    public ConversationViewModel? SelectedConversation { get; private set; }

    public string? Issue => SelectedConversation?.Room.Issue ?? Chat.GeneralIssue;
    public IReadOnlyList<ServerNoticeBanner> ServerNotices => Chat.GetServerNotices(SelectedConversation?.Room);

    [RelayCommand]
    private void DismissIssue() => Chat.DismissIssue(SelectedConversation?.Room);

    internal void RefreshBanners()
    {
        OnPropertyChanged(nameof(Issue));
        OnPropertyChanged(nameof(ServerNotices));
    }

    internal void MoveToMainWindow()
    {
        if (!IsDetached || Chat.NavigationState.SeparateChatWindows || Dialogs.IsOpen || SelectedConversation is not { } conversation)
            return;
        Show(null);
        Chat.SelectedConversation = conversation;
    }

    internal void CloseDetachedWindow()
    {
        if (IsDetached)
            Show(null);
    }

    internal void Show(ConversationViewModel? conversation)
    {
        var previous = SelectedConversation;
        if (previous == conversation)
            return;
        if (conversation != null && (conversation.Chat != Chat || conversation.Room.Pane is { } owner && owner != this))
            throw new InvalidOperationException("The conversation belongs to another account or pane.");

        previous?.StopTyping();
        if (previous is RoomViewModel left && CanSeeChat)
            _ = left.MarkSeenAsReadAsync();
        SelectedConversation = conversation;
        if (previous != null && previous.Room != conversation?.Room)
        {
            previous.Room.Pane = null;
            previous.Room.ApplyReadState();
        }
        if (conversation != null)
        {
            Chat.OpenRoom(conversation.Room);
            conversation.Room.Pane = this;
        }
        if (conversation == null && IsDetached)
            Dialogs.Clear(Chat);
        _openWhenVisible = conversation is RoomViewModel;
        UpdateVisibility();
        Search.OnRoomSelected(conversation?.Room);
        PinnedMessages.OnRoomSelected(conversation?.Room);
        Threads.OnRoomSelected(conversation?.Room);
        if (IsMemberListOpen && conversation?.Room != _membersRoom)
            ShowMembers(conversation?.Room);
        OnPropertyChanged(nameof(SelectedConversation));
        RefreshBanners();
        if (conversation == null)
            return;
        // Fill the view with some history if sync delivered only a few messages.
        if (conversation.Timeline.MessageCount < 20 && conversation.HasMoreHistory && conversation.LoadOlderMessagesCommand.CanExecute(null))
            _ = conversation.LoadOlderMessagesCommand.ExecuteAsync(null);
        RequestComposerFocus();
    }

    [ObservableProperty]
    public partial bool IsWindowActive { get; set; } = true;

    internal bool CanSeeChat { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitlePrefix))]
    internal partial bool HasAlertsWhileAway { get; set; }

    public string WindowTitlePrefix => HasAlertsWhileAway ? "* " : "";

    partial void OnIsWindowActiveChanged(bool value)
    {
        if (value)
            HasAlertsWhileAway = false;
        OnChatVisibilityChanged();
    }

    internal void OnChatVisibilityChanged()
    {
        var visible = !Chat.IsDisposed && IsWindowActive && Chat.SecurityScreen == null && !Dialogs.IsOpen;
        if (CanSeeChat == visible)
            return;
        CanSeeChat = visible;
        if (SelectedConversation == null)
            return;
        if (!visible && SelectedConversation is RoomViewModel previous)
            _ = previous.MarkSeenAsReadAsync();
        UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        SelectedConversation?.Room.ApplyReadState();
        Chat.RefreshSidebar();
        if (!CanSeeChat || SelectedConversation == null)
            return;
        if (SelectedConversation is RoomViewModel room)
        {
            // A room selected in the background opens at its first unread only once, when it becomes visible.
            _ = room.OpenAsync(atFirstUnread: _openWhenVisible && Chat.OpenRoomsAtFirstUnread, keepLine: !_openWhenVisible);
            _openWhenVisible = false;
        }
        else
            MarkSelectedRoomAsReadIfSeen();
        _ = Chat.LoadDirectProfileAsync(SelectedConversation.Room);
        _ = Chat.LoadSmallRoomMembersAsync(SelectedConversation.Room);
    }

    internal void MarkSelectedRoomAsReadIfSeen()
    {
        if (!CanSeeChat)
            return;
        if (SelectedConversation is RoomViewModel { IsAtNewest: true, IsOpening: false } room)
            _ = Chat.MarkAsReadAsync(room);
        else if (SelectedConversation is ThreadViewModel { IsAtNewest: true } thread)
        {
            if (thread.HasUnread)
            {
                thread.ClearUnread();
                Chat.RefreshSidebarUnread();
            }
            _ = Chat.MarkAsReadAsync(thread.Room, thread.RootEventId);
        }
    }

    internal void OpenUploads(IReadOnlyList<UploadSource> sources)
    {
        if (SelectedConversation is not { } conversation || !conversation.Room.CanSendMessages)
            return;
        foreach (var source in sources)
            Dialogs.Open(Chat, close => new UploadViewModel(source, Chat.Client.MaxUploadSize, conversation.SendFileAsync, close), whenFree: true);
    }

    internal ReplyCardViewModel? GetReplyCard(MessageViewModel target)
    {
        if (SelectedConversation is not { } conversation || target.IsCollapsedByFilter || target.IsHiddenCompletely)
            return null;
        return new ReplyCardViewModel(target, Chat.GetToday(), () => _ = conversation.JumpToMessageAsync(target.EventId));
    }
}
