using Microsoft.Extensions.Logging;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ChatViewModel
{
    private const int AutoLoadMemberLimit = 20;
    private readonly HashSet<RoomViewModel> _loadingMembers = [];

    internal bool IsLoadingMembers(RoomViewModel room) => _loadingMembers.Contains(room);

    /// <summary>Completes the member list of a small room when the user opens it, for mentions, user cards and the member list.</summary>
    internal async Task LoadSmallRoomMembersAsync(RoomViewModel room)
    {
        var count = room.Model.JoinedMemberCount + room.Model.InvitedMemberCount;
        if (count is 0 or > AutoLoadMemberLimit || room.Model.HasAllMembers)
            return;
        await LoadMembersAsync(room, ex => _logger?.LogDebug(ex, "Could not load the members of a small room."));
    }

    internal async Task LoadMembersAsync(RoomViewModel room, Action<Exception> onError)
    {
        if (!_loadingMembers.Add(room))
            return;
        room.Pane?.RefreshLoadingMembers();
        try
        {
            await room.Model.GetMembersAsync(Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            onError(ex);
        }
        finally
        {
            _loadingMembers.Remove(room);
            if (!Lifetime.IsCancellationRequested)
            {
                room.Pane?.RefreshMemberList();
                room.Pane?.RefreshLoadingMembers();
            }
        }
    }
}
