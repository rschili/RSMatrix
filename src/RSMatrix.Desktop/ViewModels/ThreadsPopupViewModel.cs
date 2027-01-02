using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// The threads popup anchored to the threads button in the room header. Loads the room's threads from the server
/// newest activity first, with an All / My threads filter and paging.
/// </summary>
public sealed partial class ThreadsPopupViewModel(ConversationPaneViewModel pane) : ObservableObject
{
    private const int PageSize = 20;
    private CancellationTokenSource? _load;
    private RoomViewModel? _room;
    private ThreadsPage? _lastPage;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(CanLoadMore))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMore))]
    public partial bool IsLoadingMore { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLoadMore))]
    public partial bool HasMore { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllFilter))]
    public partial bool ParticipatedOnly { get; set; }

    public bool IsAllFilter
    {
        get => !ParticipatedOnly;
        set
        {
            if (value)
                ParticipatedOnly = false;
        }
    }

    public ObservableCollection<ThreadListItemViewModel> Items { get; } = [];

    public bool CanLoadMore => HasMore && !IsLoading && !IsLoadingMore;

    public bool IsEmpty => !IsLoading && ErrorText == null && Items.Count == 0;

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
            CancelLoad();
    }

    partial void OnParticipatedOnlyChanged(bool value)
    {
        if (IsOpen && _room is { } room)
            _ = LoadAsync(room);
    }

    [RelayCommand]
    private void Toggle()
    {
        if (IsOpen)
        {
            IsOpen = false;
            return;
        }
        if (pane.SelectedConversation?.Room is not { } room)
            return;
        IsOpen = true;
        _ = LoadAsync(room);
    }

    [RelayCommand]
    private void Close() => IsOpen = false;

    [RelayCommand]
    private void OpenThread(ThreadListItemViewModel? item)
    {
        if (item == null || _room is not { } room)
            return;
        IsOpen = false;
        pane.Chat.SelectedConversation = room.GetOrCreateThread(item.RootEventId, item.RootMessage);
        pane.Chat.RefreshSidebar();
    }

    [RelayCommand]
    public async Task LoadMoreAsync()
    {
        if (!CanLoadMore || _lastPage is not { HasMore: true } lastPage || _load is not { } load || _room is not { } room)
            return;
        IsLoadingMore = true;
        ErrorText = null;
        try
        {
            var page = await lastPage.GetNextAsync(load.Token);
            if (load != _load)
                return;
            AppendPage(room, page);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (load == _load)
                ErrorText = $"Couldn't load more threads: {ex.Message}";
        }
        finally
        {
            if (load == _load)
                IsLoadingMore = false;
        }
    }

    internal void OnRoomSelected(RoomViewModel? room)
    {
        if (room != _room)
            IsOpen = false;
    }

    internal void OnRoomUpdated(RoomViewModel room)
    {
        if (!IsOpen || room != _room)
            return;
        foreach (var item in Items)
            item.UpdateUnread(room.ThreadUnreadCounts.GetValueOrDefault(item.RootEventId));
    }

    internal void OnRoomRemoved(RoomViewModel room)
    {
        if (room == _room)
            IsOpen = false;
    }

    private void CancelLoad()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        _room = null;
        _lastPage = null;
        HasMore = false;
        IsLoading = false;
        IsLoadingMore = false;
        ErrorText = null;
    }

    private async Task LoadAsync(RoomViewModel room)
    {
        CancelLoad();
        _room = room;
        var load = CancellationTokenSource.CreateLinkedTokenSource(pane.Chat.Lifetime);
        _load = load;
        Items.Clear();
        OnPropertyChanged(nameof(IsEmpty));
        IsLoading = true;
        try
        {
            var page = await room.Model.GetThreadsAsync(ParticipatedOnly, PageSize, load.Token);
            if (load != _load)
                return;
            AppendPage(room, page);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (load == _load)
                ErrorText = $"Couldn't load threads: {ex.Message}";
        }
        finally
        {
            if (load == _load)
            {
                IsLoading = false;
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    private void AppendPage(RoomViewModel room, ThreadsPage page)
    {
        var today = pane.Chat.GetToday();
        foreach (var root in page.Threads)
        {
            var unread = room.ThreadUnreadCounts.GetValueOrDefault(root.Id);
            Items.Add(new ThreadListItemViewModel(root, today, unread));
        }
        _lastPage = page;
        HasMore = page.HasMore;
        OnPropertyChanged(nameof(IsEmpty));
    }
}

/// <summary>One thread card in the room's threads popup.</summary>
public sealed partial class ThreadListItemViewModel : ObservableObject
{
    public ThreadListItemViewModel(Message root, DateOnly today, UnreadCount? unread)
    {
        RootMessage = root;
        Sender = ChatUser.FromMember(root.Room, root.Sender);
        RootPreview = FormatLine(root);
        var summary = root.Thread;
        var count = summary?.ReplyCount ?? 0;
        ReplyCountText = count == 1 ? "1 reply" : count > 1 ? $"{count} replies" : "Thread";
        if (summary?.LatestReply is { } latest)
        {
            var latestBody = FormatLine(latest);
            LatestReplyText = $"{ChatUser.FromMember(root.Room, latest.Sender).DisplayName}: {latestBody}";
        }
        (TimeText, FullTimeText) = MessageViewModel.FormatCardTime((summary?.LatestReply ?? root).Timestamp, today);
        UpdateUnread(unread);
    }

    internal Message RootMessage { get; }
    public string RootEventId => RootMessage.Id;
    public ChatUser Sender { get; }
    public string RootPreview { get; }
    public string ReplyCountText { get; }
    public string? LatestReplyText { get; }
    public bool HasLatestReply => !string.IsNullOrEmpty(LatestReplyText);
    public string TimeText { get; }
    public string FullTimeText { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge))]
    public partial int UnreadCount { get; private set; }

    [ObservableProperty]
    public partial bool HasMention { get; private set; }

    public bool HasBadge => UnreadCount > 0;

    internal void UpdateUnread(UnreadCount? unread)
    {
        UnreadCount = unread?.NotificationCount ?? 0;
        HasMention = (unread?.MentionCount ?? 0) > 0;
    }

    private static string FormatLine(Message message)
    {
        if (message.IsDeleted)
            return "Message deleted";
        var trimmed = MessageDocument.DisplayBody(message).Trim();
        var nl = trimmed.IndexOfAny(['\r', '\n']);
        return nl >= 0 ? trimmed[..nl] : trimmed;
    }
}
