using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Selection and visit history across all accounts in the main window.</summary>
public sealed partial class WorkspaceNavigation : ObservableObject
{
    private readonly List<RoomViewModel> _visitedRooms = [];

    public ConversationViewModel? SelectedConversation { get; private set; }

    internal event Action<ConversationViewModel?>? SelectionChanged;
    internal event PropertyChangedEventHandler? DetachedPanePropertyChanged;
    internal Action<ConversationPaneViewModel>? ActivatePane { get; set; }
    internal Action<ConversationPaneViewModel, bool>? ShowWindow { get; set; }

    [ObservableProperty]
    public partial bool SeparateChatWindows { get; internal set; }

    partial void OnSeparateChatWindowsChanged(bool value)
    {
        if (!value)
            return;
        _visitedRooms.Clear();
        if (SelectedConversation is { } current)
            Detach(current, activate: false);
    }

    internal bool HasNavigated { get; private set; }

    /// <summary>Open a sidebar entry or room link. Keep the thread when bringing an existing window forward.</summary>
    internal void Open(ConversationViewModel conversation)
    {
        if (conversation is not RoomViewModel { IsDetached: true })
            conversation.Chat.SelectedConversation = conversation;
        if (conversation.Room.Pane is { } pane)
        {
            ActivatePane?.Invoke(pane);
            pane.RequestComposerFocus();
        }
    }

    internal void Select(ConversationViewModel? conversation)
    {
        if (conversation?.Room.DetachedPane is { } pane)
        {
            pane.Show(conversation);
            return;
        }

        if (SeparateChatWindows && conversation != null)
        {
            Detach(conversation);
            return;
        }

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

        if (previous?.Chat != conversation?.Chat)
            previous?.Chat.ShowInMainPane(null);
        conversation?.Chat.ShowInMainPane(conversation);
        SelectionChanged?.Invoke(previous);
    }

    internal ConversationPaneViewModel Detach(ConversationViewModel conversation, bool activate = true)
    {
        var room = conversation.Room;
        if (room.DetachedPane is { } existing)
        {
            if (activate)
                ActivatePane?.Invoke(existing);
            return existing;
        }

        HasNavigated = true;
        conversation = room.Pane?.SelectedConversation ?? conversation;
        RemoveFromMainWindow(room);
        var main = room.Chat.MainPane;
        var pane = new ConversationPaneViewModel(room.Chat)
        {
            IsWindowActive = false,
            IsMemberListOpen = main.IsMemberListOpen,
            MemberSort = main.MemberSort,
            MemberListWidth = main.MemberListWidth,
        };
        pane.PropertyChanged += (sender, e) => DetachedPanePropertyChanged?.Invoke(sender, e);
        pane.Show(conversation);
        ShowWindow?.Invoke(pane, activate);
        return pane;
    }

    internal void RemoveFromMainWindow(RoomViewModel room)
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
        room.Pane == null && room.Chat.SecurityScreen == null && !room.Chat.Lifetime.IsCancellationRequested));
}
