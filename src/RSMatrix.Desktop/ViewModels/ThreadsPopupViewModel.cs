using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// The threads popup anchored to the threads button in the room header. Loads the room's threads from the server
/// newest activity first, with an All / My threads filter and paging.
/// </summary>
public sealed partial class ThreadsPopupViewModel(ChatViewModel chat) : ObservableObject
{
    private const int PageSize = 20;
    private CancellationTokenSource? _load;
    private RoomViewModel? _room;
    private Func<CancellationToken, Task<ChatThreadsPage>>? _nextPage;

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
        if (chat.SelectedConversation?.Room is not { } room)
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
        var thread = room.OpenThreadFromSummary(item.RootMessage);
        chat.SelectedConversation = thread;
        chat.RefreshSidebar();
    }

    [RelayCommand]
    public async Task LoadMoreAsync()
    {
        if (!CanLoadMore || _nextPage is not { } nextPage || _load is not { } load || _room is not { } room)
            return;
        IsLoadingMore = true;
        ErrorText = null;
        try
        {
            var page = await nextPage(load.Token);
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
        _nextPage = null;
        HasMore = false;
        IsLoading = false;
        IsLoadingMore = false;
        ErrorText = null;
    }

    private async Task LoadAsync(RoomViewModel room)
    {
        CancelLoad();
        _room = room;
        var load = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _load = load;
        Items.Clear();
        OnPropertyChanged(nameof(IsEmpty));
        IsLoading = true;
        try
        {
            var page = await chat.Session.GetThreadsAsync(room.RoomId, ParticipatedOnly, PageSize, load.Token);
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

    private void AppendPage(RoomViewModel room, ChatThreadsPage page)
    {
        var today = chat.GetToday();
        foreach (var root in page.Threads)
        {
            var unread = room.ThreadUnreadCounts.GetValueOrDefault(root.EventId);
            Items.Add(new ThreadListItemViewModel(root, today, unread));
        }
        _nextPage = page.NextPage;
        HasMore = page.HasMore && page.NextPage != null;
        OnPropertyChanged(nameof(IsEmpty));
    }
}

/// <summary>One thread card in the room's threads popup.</summary>
public sealed partial class ThreadListItemViewModel : ObservableObject
{
    public ThreadListItemViewModel(ChatMessage root, DateOnly today, UnreadCount? unread)
    {
        RootMessage = root;
        RootEventId = root.EventId;
        Sender = root.Sender;
        RootPreview = FormatLine(root.IsDeleted ? "Message deleted" : root.Body);
        var summary = root.Thread;
        var count = summary?.ReplyCount ?? 0;
        ReplyCountText = count == 1 ? "1 reply" : count > 1 ? $"{count} replies" : "Thread";
        if (summary?.LatestReply is { } latest)
        {
            var latestBody = FormatLine(latest.IsDeleted ? "Message deleted" : latest.Body);
            LatestReplyText = $"{latest.Sender.DisplayName}: {latestBody}";
            var local = latest.Timestamp.ToLocalTime();
            TimeText = FormatTime(local, today);
            FullTimeText = local.ToString("f", CultureInfo.CurrentCulture);
        }
        else
        {
            var local = root.Timestamp.ToLocalTime();
            TimeText = FormatTime(local, today);
            FullTimeText = local.ToString("f", CultureInfo.CurrentCulture);
        }
        UpdateUnread(unread);
    }

    internal ChatMessage RootMessage { get; }
    public string RootEventId { get; }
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

    private static string FormatLine(string text)
    {
        var trimmed = text.Trim();
        var nl = trimmed.IndexOfAny(['\r', '\n']);
        return nl >= 0 ? trimmed[..nl] : trimmed;
    }

    private static string FormatTime(DateTimeOffset local, DateOnly today)
    {
        var date = DateOnly.FromDateTime(local.DateTime);
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        return date == today ? time : $"{date.ToString("d", CultureInfo.CurrentCulture)} {time}";
    }
}
