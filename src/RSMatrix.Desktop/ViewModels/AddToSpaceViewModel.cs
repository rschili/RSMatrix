using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class AddToSpaceViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;
    private readonly string _spaceId;
    private readonly Action _close;

    internal AddToSpaceViewModel(ChatViewModel chat, ChatSpaceInfo space, Action close)
    {
        _chat = chat;
        _spaceId = space.SpaceId;
        _close = close;
        PopulateCandidates(space);
    }

    public string AccountId => _chat.CurrentUser.UserId;

    [ObservableProperty]
    public partial string Title { get; private set; } = "";

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvailableRoomsToAdd))]
    public partial IReadOnlyList<SpaceCandidateOption> AvailableRoomsToAdd { get; private set; } = [];

    public bool HasAvailableRoomsToAdd => AvailableRoomsToAdd.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmAddToSpaceCommand))]
    public partial SpaceCandidateOption? SelectedRoomToAdd { get; set; }

    internal void Refresh()
    {
        if (_chat.FindSpace(_spaceId) is { Permissions.ManageSpaceChildren: true } space)
            PopulateCandidates(space);
        else
            Close();
    }

    private void PopulateCandidates(ChatSpaceInfo space)
    {
        Title = $"Add an existing room or space to {space.Name}";
        var excludedIds = new HashSet<string>(StringComparer.Ordinal) { space.SpaceId };
        // In a cycle a child can also lead to other ancestors. Visit parents before excluding children.
        var queue = new Queue<string>(space.ParentSpaces);
        while (queue.Count > 0)
        {
            var ancestorId = queue.Dequeue();
            if (!excludedIds.Add(ancestorId))
                continue;
            if (_chat.FindSpace(ancestorId) is { } ancestor)
            {
                foreach (var parentId in ancestor.ParentSpaces)
                    queue.Enqueue(parentId);
            }
        }

        excludedIds.UnionWith(space.RoomIds);
        excludedIds.UnionWith(space.Subspaces);
        var candidates = new List<SpaceCandidateOption>();
        foreach (var room in _chat.Rooms
            .Where(r => !r.IsDirect && !excludedIds.Contains(r.RoomId))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            candidates.Add(new SpaceCandidateOption(room.Model.RoomId, room.Name));
        }
        foreach (var otherSpace in _chat.AllSpaces
            .Where(s => !excludedIds.Contains(s.SpaceId))
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            candidates.Add(new SpaceCandidateOption(otherSpace.Space.RoomId, $"{otherSpace.Name} (Space)"));
        }
        var selectedId = SelectedRoomToAdd?.RoomId;
        AvailableRoomsToAdd = candidates;
        SelectedRoomToAdd = candidates.FirstOrDefault(c => c.RoomId == selectedId) ?? candidates.FirstOrDefault();
    }

    private bool CanConfirmAddToSpace() => SelectedRoomToAdd != null;

    [RelayCommand(CanExecute = nameof(CanConfirmAddToSpace))]
    private async Task ConfirmAddToSpaceAsync(CancellationToken cancellationToken)
    {
        if (SelectedRoomToAdd is not { } candidate || _chat.FindSpace(_spaceId) is not { Permissions.ManageSpaceChildren: true } space)
            return;
        ErrorText = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_chat.Lifetime, cancellationToken);
        try
        {
            await space.Space.AddChildAsync(candidate.RoomId, cancellationToken: lifetime.Token);
            _close();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't add {candidate.DisplayName}: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Close()
    {
        ConfirmAddToSpaceCommand.Cancel();
        _close();
    }
}

public sealed record SpaceCandidateOption(MatrixId RoomId, string DisplayName)
{
    public override string ToString() => DisplayName;
}
