namespace RSMatrix.Desktop.ViewModels;

/// <summary>One conversation and room visit history across all accounts in a window.</summary>
public sealed class WorkspaceNavigation
{
    private readonly List<RoomViewModel> _visitedRooms = [];

    public ConversationViewModel? SelectedConversation { get; private set; }

    internal event Action<ConversationViewModel?>? SelectionChanged;
    internal bool HasNavigated { get; private set; }

    internal void Select(ConversationViewModel? conversation)
    {
        var previous = SelectedConversation;
        if (previous == conversation)
            return;

        HasNavigated = true;
        SelectedConversation = conversation;
        if (conversation != null)
        {
            _visitedRooms.Remove(conversation.Room);
            _visitedRooms.Add(conversation.Room);
        }

        if (previous?.Chat == conversation?.Chat)
            previous?.Chat.NotifySelectionChanged(previous, conversation);
        else
        {
            previous?.Chat.NotifySelectionChanged(previous, null);
            conversation?.Chat.NotifySelectionChanged(null, conversation);
        }
        SelectionChanged?.Invoke(previous);
    }

    internal void CloseRoom(RoomViewModel room)
    {
        _visitedRooms.Remove(room);
        if (SelectedConversation?.Room == room)
            GoBack();
    }

    internal void RemoveAccount(ChatViewModel chat)
    {
        _visitedRooms.RemoveAll(room => room.Chat == chat);
        if (SelectedConversation?.Chat == chat)
            GoBack();
    }

    // An incoming message can open a room without the user ever visiting it.
    private void GoBack() => Select(_visitedRooms.LastOrDefault(room =>
        room.Chat.SecurityScreen == null && !room.Chat.Lifetime.IsCancellationRequested));
}
