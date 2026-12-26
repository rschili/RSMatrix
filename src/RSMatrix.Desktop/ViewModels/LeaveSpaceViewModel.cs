using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// Confirms leaving a space and lets the user choose which of its joined rooms and subspaces to leave as well,
/// flagging rooms where the user is the last owner/admin.
/// </summary>
public sealed partial class LeaveSpaceViewModel : ObservableObject, IDisposable
{
    private readonly ChatViewModel _chat;
    private readonly string _spaceId;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime;

    public LeaveSpaceViewModel(ChatViewModel chat, string spaceId, string spaceName,
        IReadOnlyList<(string Id, string Name, string? AvatarUrl, bool IsSpace)> children, Action close)
    {
        _chat = chat;
        _spaceId = spaceId;
        SpaceName = spaceName;
        _close = close;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        foreach (var child in children)
            Items.Add(new LeaveSpaceItemViewModel(child.Id, child.Name, child.AvatarUrl, child.IsSpace));
        _ = CheckLastOwnersAsync();
    }

    public string SpaceName { get; }
    public string Title => $"Leave {SpaceName}?";
    public ObservableCollection<LeaveSpaceItemViewModel> Items { get; } = [];
    public bool HasChildren => Items.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LeaveCommand))]
    public partial bool IsLeaving { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    private bool CanLeave() => !IsLeaving;

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items)
            item.IsSelected = true;
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var item in Items)
            item.IsSelected = false;
    }

    [RelayCommand(CanExecute = nameof(CanLeave))]
    private async Task LeaveAsync()
    {
        IsLeaving = true;
        ErrorText = null;
        try
        {
            foreach (var item in Items.Where(i => i.IsSelected).ToList())
                await _chat.Session.LeaveRoomAsync(item.RoomId, _lifetime.Token);
            await _chat.Session.LeaveRoomAsync(_spaceId, _lifetime.Token);
            _close();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't leave: {ex.Message}";
        }
        finally
        {
            IsLeaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _close();

    private async Task CheckLastOwnersAsync()
    {
        var ownId = _chat.CurrentUser.UserId;
        foreach (var item in Items)
        {
            if (_lifetime.IsCancellationRequested)
                return;
            try
            {
                var members = await _chat.Session.GetMembersAsync(item.RoomId, _lifetime.Token);
                var joined = members.Where(m => !m.IsInvited).ToList();
                var own = joined.FirstOrDefault(m => m.User.UserId == ownId);
                if (own is { Role: RoomRole.Creator or RoomRole.Admin } &&
                    !joined.Any(m => m.User.UserId != ownId && m.Role is RoomRole.Creator or RoomRole.Admin))
                {
                    item.IsLastOwner = true;
                }
            }
            catch (Exception)
            {
            }
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}

public sealed partial class LeaveSpaceItemViewModel(string roomId, string name, string? avatarUrl, bool isSpace) : ObservableObject
{
    public string RoomId { get; } = roomId;
    public string Name { get; } = name;
    public string? AvatarUrl { get; } = avatarUrl;
    public bool IsSpace { get; } = isSpace;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool IsLastOwner { get; internal set; }
}
