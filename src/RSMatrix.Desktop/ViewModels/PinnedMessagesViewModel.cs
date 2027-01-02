using System.Collections.ObjectModel;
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
public sealed partial class PinnedMessagesViewModel(ConversationPaneViewModel pane) : ObservableObject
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
        if (pane.SelectedConversation?.Room is not { } room)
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
        pane.Chat.SelectedConversation = room;
        _ = room.JumpToMessageAsync(item.ThreadRootId ?? item.EventId);
    }

    [RelayCommand]
    private async Task UnpinAsync(PinnedMessageItemViewModel? item)
    {
        if (item == null || _room is not { } room)
            return;
        try
        {
            await room.Model.UnpinMessageAsync(item.EventId, pane.Chat.Lifetime);
        }
        catch (OperationCanceledException) when (pane.Chat.Lifetime.IsCancellationRequested)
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
        var load = CancellationTokenSource.CreateLinkedTokenSource(pane.Chat.Lifetime);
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
            var items = new PinnedMessageItemViewModel?[ids.Count];
            var canUnpin = room.Permissions.PinMessages;
            var model = room.Model;
            var isServerNoticeRoom = room.IsServerNoticeRoom;
            var today = pane.Chat.GetToday();
            var options = new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentLoads, CancellationToken = load.Token };
            await Parallel.ForAsync(0, ids.Count, options, async (index, token) =>
            {
                var message = await model.GetMessageAsync(ids[^(index + 1)], token);
                if (message == null || (message.IsDeleted && !canUnpin) || (isServerNoticeRoom && message.Kind == MessageKind.ServerNotice))
                    return;
                items[index] = new PinnedMessageItemViewModel(message, today, canUnpin);
            });
            if (load == _load)
                ReplaceItems(items.OfType<PinnedMessageItemViewModel>());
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

    private void ReplaceItems(IEnumerable<PinnedMessageItemViewModel> items)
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
    public PinnedMessageItemViewModel(Message message, DateOnly today, bool canUnpin)
    {
        EventId = message.Id;
        ThreadRootId = message.ThreadRoot?.Id;
        Sender = ChatUser.FromMember(message.Room, message.Sender);
        IsDeleted = message.IsDeleted;
        IsEdited = message.EditedAt != null && !message.IsDeleted;
        IsNotice = message.Kind is MessageKind.Notice or MessageKind.ServerNotice;
        CanUnpin = canUnpin;
        var content = MessageDocument.From(message);
        Content = message.Kind == MessageKind.Emote ? content.WithPrefix(new TextInline($"{Sender.DisplayName} ")) : content;
        (TimeText, FullTimeText) = MessageViewModel.FormatCardTime(message.Timestamp, today);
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
}
