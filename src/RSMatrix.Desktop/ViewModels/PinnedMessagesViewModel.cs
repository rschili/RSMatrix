using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// The pinned messages popup anchored to the pin button in the room header. Loads the room's pinned events newest
/// pinned first, skipping active server notices (shown in a banner instead).
/// </summary>
public sealed partial class PinnedMessagesViewModel(ChatViewModel chat) : ObservableObject
{
    private const int MaxConcurrentLoads = 4;
    private CancellationTokenSource? _load;
    private RoomViewModel? _room;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial string? ErrorText { get; private set; }

    public ObservableCollection<PinnedMessageItemViewModel> Items { get; } = [];

    public bool HasItems => Items.Count > 0;

    public bool IsEmpty => !IsLoading && ErrorText == null && Items.Count == 0;

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
            CancelLoad();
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
    private void JumpTo(PinnedMessageItemViewModel? item)
    {
        if (item == null || _room is not { } room)
            return;
        IsOpen = false;
        chat.SelectedConversation = room;
        _ = room.JumpToMessageAsync(item.ThreadRootId ?? item.EventId);
    }

    [RelayCommand]
    private async Task UnpinAsync(PinnedMessageItemViewModel? item)
    {
        if (item == null || _room is not { } room)
            return;
        try
        {
            await room.Model.UnpinMessageAsync(item.EventId, chat.Lifetime);
        }
        catch (OperationCanceledException) when (chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_room == room && IsOpen)
                ErrorText = $"Couldn't unpin the message: {ex.Message}";
        }
    }

    internal void OnRoomSelected(RoomViewModel? room)
    {
        if (room != _room)
            IsOpen = false;
    }

    internal void OnRoomUpdated(RoomViewModel room)
    {
        if (IsOpen && room == _room)
            _ = LoadAsync(room);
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
        IsLoading = false;
        ErrorText = null;
    }

    private async Task LoadAsync(RoomViewModel room)
    {
        CancelLoad();
        _room = room;
        var load = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _load = load;
        ErrorText = null;

        var ids = room.PinnedMessageIds;
        if (ids.Count == 0)
        {
            ReplaceItems([]);
            return;
        }

        IsLoading = true;
        try
        {
            // Matrix stores oldest pinned first; show newest pinned at the top.
            var newestFirst = ids.Reverse().ToList();
            var messages = await LoadMessagesAsync(room.Model, newestFirst, load.Token);
            if (load != _load)
                return;

            var canUnpin = room.Permissions.PinMessages;
            var today = chat.GetToday();
            var items = new List<PinnedMessageItemViewModel>();
            foreach (var message in messages)
            {
                if (message == null)
                    continue;
                // Active server notices in the server notices room show in a banner instead of the pins popup.
                if (room.IsServerNoticeRoom && message.Kind == ChatMessageKind.ServerNotice)
                    continue;
                if (message.IsDeleted && !canUnpin)
                    continue;
                items.Add(new PinnedMessageItemViewModel(message, today, canUnpin));
            }
            ReplaceItems(items);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (load == _load)
            {
                ReplaceItems([]);
                ErrorText = $"Couldn't load pinned messages: {ex.Message}";
            }
        }
        finally
        {
            if (load == _load)
                IsLoading = false;
        }
    }

    private async Task<ChatMessage?[]> LoadMessagesAsync(Room room, IReadOnlyList<string> eventIds, CancellationToken ct)
    {
        var currentUserId = chat.CurrentUser.UserId;
        var results = new ChatMessage?[eventIds.Count];
        using var gate = new SemaphoreSlim(MaxConcurrentLoads);
        var tasks = Enumerable.Range(0, eventIds.Count).Select(async index =>
        {
            await gate.WaitAsync(ct);
            try
            {
                results[index] = await LoadMessageAsync(room, eventIds[index], currentUserId, ct);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
        return results;
    }

    private static async Task<ChatMessage?> LoadMessageAsync(Room room, string eventId, string currentUserId, CancellationToken ct)
        => await room.GetMessageAsync(eventId, ct).ConfigureAwait(false) is { } message
            ? ChatMessage.From(message, currentUserId)
            : null;

    private void ReplaceItems(List<PinnedMessageItemViewModel> items)
    {
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
    }
}

/// <summary>One pinned message card in the pinned messages popup.</summary>
public sealed class PinnedMessageItemViewModel
{
    public PinnedMessageItemViewModel(ChatMessage message, DateOnly today, bool canUnpin)
    {
        EventId = message.EventId;
        ThreadRootId = message.ThreadRootId;
        Sender = message.Sender;
        IsDeleted = message.IsDeleted;
        IsEdited = message.IsEdited && !message.IsDeleted;
        IsNotice = message.Kind is ChatMessageKind.Notice or ChatMessageKind.ServerNotice;
        CanUnpin = canUnpin;
        Content = message.IsDeleted
            ? MessageDocument.Empty
            : message.Kind == ChatMessageKind.Emote ? PrefixEmote(message.Sender, message.Content)
            : message.Content;
        var local = message.Timestamp.ToLocalTime();
        var date = DateOnly.FromDateTime(local.DateTime);
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        TimeText = date == today ? time : $"{date.ToString("d", CultureInfo.CurrentCulture)} {time}";
        FullTimeText = local.ToString("f", CultureInfo.CurrentCulture);
    }

    public string EventId { get; }
    public string? ThreadRootId { get; }
    public bool IsInThread => ThreadRootId != null;
    public ChatUser Sender { get; }
    public string TimeText { get; }
    public string FullTimeText { get; }
    public MessageDocument Content { get; }
    public bool IsDeleted { get; }
    public bool IsEdited { get; }
    public bool IsNotice { get; }
    public bool CanUnpin { get; }

    private static MessageDocument PrefixEmote(ChatUser sender, MessageDocument content)
    {
        var prefix = new TextInline($"{sender.DisplayName} ");
        if (content.Blocks.Count > 0 && content.Blocks[0] is ParagraphBlock first)
            return new MessageDocument([new ParagraphBlock([prefix, .. first.Inlines]), .. content.Blocks.Skip(1)]);
        return new MessageDocument([new ParagraphBlock([prefix]), .. content.Blocks]);
    }
}
