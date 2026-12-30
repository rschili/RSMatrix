using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

internal enum RoomAccess { Open, Join, Knock, Withdraw, InviteOnly }

/// <summary>
/// Shows a room's preview before joining or knocking, or lets the user cancel a pending join request.
/// </summary>
public sealed partial class RoomPreviewViewModel : ObservableObject, IDisposable
{
    private readonly ChatViewModel _chat;
    private readonly string _target;
    private readonly SpaceDirectoryEntry? _spaceEntry;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _lifetimeToken;
    private bool _disposed;

    public RoomPreviewViewModel(ChatViewModel chat, string target, Action close, DirectoryEntryViewModel? entry = null)
    {
        _chat = chat;
        _target = target;
        TargetAddress = RoomLink.TryParse(target, out var link) ? link!.RoomIdOrAlias.Full : null;
        _spaceEntry = entry?.SpaceEntry;
        _close = close;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _lifetimeToken = _lifetime.Token;
        Preview = entry?.Preview;
        Access = entry?.Access;
        IsLoading = entry == null;
    }

    public string AccountId => _chat.CurrentUser.UserId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview), nameof(DisplayName), nameof(Address), nameof(HasAddress),
        nameof(Topic), nameof(HasTopic), nameof(AvatarUrl), nameof(ColorSeed), nameof(HasMemberCount), nameof(MemberCountText),
        nameof(JoinRuleText), nameof(IsEncrypted), nameof(IsSpace), nameof(CanTryJoinFallback))]
    public partial RoomPreview? Preview { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpen), nameof(CanJoin), nameof(CanKnock), nameof(CanCancelKnock), nameof(IsInviteOnly))]
    private partial RoomAccess? Access { get; set; }

    internal void RefreshAccess(bool knocksChanged = false)
    {
        if (Preview != null)
            Access = _chat.GetRoomAccess(Preview, pendingKnock: !knocksChanged && CanCancelKnock);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct), nameof(CanTryJoinFallback))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct), nameof(CanTryJoinFallback))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    public partial string KnockReason { get; set; } = "";

    public string? TargetAddress { get; }

    public bool HasPreview => Preview != null;

    public bool HasError => ErrorText != null;

    public bool CanAct => !IsLoading && !IsBusy;

    public string DisplayName => Preview?.DisplayName ?? _target;

    public string? Address => Preview?.CanonicalAlias?.Full ?? Preview?.RoomId.Full;

    public bool HasAddress => Address != null;

    public string? Topic => Preview?.Topic;

    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);

    public string? AvatarUrl => Preview?.AvatarUrl;

    public string ColorSeed => Preview?.RoomId.Full ?? _target;

    public bool IsEncrypted => Preview?.IsEncrypted == true;

    public bool IsSpace => Preview?.IsSpace == true;

    public bool HasMemberCount => Preview is { MemberCount: > 0 };

    public string MemberCountText => Preview is not { MemberCount: > 0 } p ? ""
        : p.MemberCount == 1 ? "1 member" : $"{p.MemberCount} members";

    public string JoinRuleText => Preview?.JoinRule switch
    {
        JoinRule.Public => "Public",
        JoinRule.Knock => "Ask to join",
        JoinRule.Restricted => "Restricted",
        JoinRule.KnockRestricted => "Restricted or ask to join",
        JoinRule.Invite => "Invite only",
        _ => "",
    };

    public bool CanOpen => Access == RoomAccess.Open;
    public bool CanCancelKnock => Access == RoomAccess.Withdraw;
    public bool CanJoin => Access == RoomAccess.Join;
    public bool CanKnock => Access == RoomAccess.Knock;
    public bool IsInviteOnly => Access == RoomAccess.InviteOnly;

    /// <summary>When loading the preview failed (for example on a server without /room_summary), let the user try joining directly.</summary>
    public bool CanTryJoinFallback => CanAct && Preview == null && TargetAddress != null;

    public async Task LoadAsync()
    {
        if (Preview != null)
            return;
        IsLoading = true;
        ErrorText = null;
        try
        {
            if (TargetAddress == null)
            {
                ErrorText = "Enter a room address, room ID or link to a room.";
                return;
            }
            Preview = await _chat.Client.GetRoomPreviewAsync(_target, _lifetimeToken);
            Access = _chat.GetRoomAccess(Preview);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode is "M_NOT_FOUND" or "M_UNRECOGNIZED" || ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // A server can resolve and join a remote room even when it has no summary.
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't load the room preview: {ErrorMessage(ex)}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void Open()
    {
        if (CanOpen && Preview != null)
            OpenRoom(Preview.RoomId, Preview.IsSpace);
    }

    private void OpenRoom(MatrixId roomId, bool isSpace)
    {
        if (!isSpace)
            _chat.CloseJoinRooms();
        _chat.OpenWhenJoined(roomId.Full);
        Close();
    }

    [RelayCommand]
    private Task JoinAsync() => RunAsync("Joining", async () =>
    {
        var room = _spaceEntry != null
            ? await _spaceEntry.JoinAsync(_lifetimeToken)
            : await _chat.Client.JoinRoomAsync(_target, _lifetimeToken);
        if (!_disposed)
            OpenRoom(room.RoomId, room.IsSpace);
    });

    [RelayCommand]
    private Task KnockAsync() => RunAsync("Asking to join", async () =>
    {
        if (!CanKnock)
            return;
        var reason = string.IsNullOrWhiteSpace(KnockReason) ? null : KnockReason.Trim();
        await _chat.Client.KnockAsync(_target, reason, _lifetimeToken);
        _chat.RefreshKnockedRooms();
    });

    [RelayCommand]
    private Task CancelKnockAsync() => RunAsync("Canceling the request", async () =>
    {
        if (CanCancelKnock && Preview != null)
            await _chat.WithdrawKnockAsync(Preview.RoomId, _lifetimeToken);
    });

    private async Task RunAsync(string action, Func<Task> run)
    {
        if (_disposed || !CanAct)
            return;
        IsBusy = true;
        ErrorText = null;
        try
        {
            await run();
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"{action} failed: {ErrorMessage(ex)}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string ErrorMessage(Exception ex) => ex is MatrixResponseException response ? response.ErrorMessage : ex.Message;

    [RelayCommand]
    private void Close()
    {
        Dispose();
        _close();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
