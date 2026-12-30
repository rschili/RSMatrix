using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// Confirms leaving a space and lets the user choose which of its joined rooms and subspaces to leave as well,
/// flagging rooms where the user is the last owner/admin.
/// </summary>
public sealed partial class LeaveSpaceViewModel : ObservableObject, IDisposable
{
    private readonly Room _space;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime;

    public LeaveSpaceViewModel(ChatViewModel chat, Room space, IReadOnlyList<LeaveSpaceItemViewModel> children, Action close)
    {
        _space = space;
        AccountId = chat.CurrentUser.UserId;
        Title = $"Leave {space.DisplayName}?";
        _close = close;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        Items = children;
        _ = CheckLastOwnersAsync(AccountId);
    }

    public string AccountId { get; }
    public string Title { get; }
    public IReadOnlyList<LeaveSpaceItemViewModel> Items { get; }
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
            var token = _lifetime.Token;
            foreach (var item in Items.Where(i => i.IsSelected).ToList())
                await item.Model.LeaveAsync(token);
            await _space.LeaveAsync(token);
            _close();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't leave: {ChatViewModel.LeaveError(ex)}";
        }
        finally
        {
            IsLeaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _close();

    private async Task CheckLastOwnersAsync(string ownId)
    {
        foreach (var item in Items)
        {
            if (_lifetime.IsCancellationRequested)
                return;
            try
            {
                var members = await item.Model.GetMembersAsync(_lifetime.Token);
                var owners = members.Where(m => m.Membership == Membership.Join && m.Role is RoomRole.Creator or RoomRole.Admin);
                item.IsLastOwner = owners.Take(2).ToList() is [var owner] && owner.User.UserId.Full == ownId;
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

public sealed partial class LeaveSpaceItemViewModel(Room model, string name, string? avatarUrl) : ObservableObject
{
    internal Room Model { get; } = model;
    public string RoomId => Model.RoomId.Full;
    public string Name { get; } = name;
    public string? AvatarUrl { get; } = avatarUrl;
    public bool IsSpace => Model.IsSpace;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial bool IsLastOwner { get; internal set; }
}
