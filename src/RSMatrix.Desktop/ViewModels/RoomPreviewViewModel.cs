using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// Shows a room's preview before joining or knocking, or lets the user cancel a pending join request.
/// </summary>
public sealed partial class RoomPreviewViewModel : ObservableObject, IDisposable
{
    private readonly ChatViewModel _chat;
    private readonly string _target;
    private readonly Action _close;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _lifetimeToken;
    private bool _disposed;

    public RoomPreviewViewModel(ChatViewModel chat, string target, Action close, ChatRoomPreview? initialPreview = null)
    {
        _chat = chat;
        _target = target;
        _close = close;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _lifetimeToken = _lifetime.Token;
        Preview = initialPreview;
        IsLoading = initialPreview == null;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview), nameof(DisplayName), nameof(Address), nameof(HasAddress),
        nameof(Topic), nameof(HasTopic), nameof(AvatarUrl), nameof(ColorSeed), nameof(HasMemberCount), nameof(MemberCountText),
        nameof(JoinRuleText), nameof(IsEncrypted), nameof(IsSpace),
        nameof(CanOpen), nameof(CanJoin), nameof(CanKnock), nameof(CanCancelKnock), nameof(IsInviteOnly),
        nameof(CanTryJoinFallback))]
    public partial ChatRoomPreview? Preview { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct), nameof(CanTryJoinFallback))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct), nameof(CanTryJoinFallback))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(CanTryJoinFallback))]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    public partial string KnockReason { get; set; } = "";

    public bool HasPreview => Preview != null;

    public bool HasError => ErrorText != null;

    public bool CanAct => !IsLoading && !IsBusy;

    public string DisplayName => Preview?.DisplayName ?? _target;

    public string? Address => Preview?.CanonicalAlias ?? Preview?.RoomId;

    public bool HasAddress => Address != null;

    public string? Topic => Preview?.Topic;

    public bool HasTopic => !string.IsNullOrWhiteSpace(Topic);

    public string? AvatarUrl => Preview?.AvatarUrl;

    public string ColorSeed => Preview?.RoomId ?? _target;

    public bool IsEncrypted => Preview?.IsEncrypted == true;

    public bool IsSpace => Preview?.IsSpace == true;

    public bool HasMemberCount => Preview is { MemberCount: > 0 };

    public string MemberCountText => Preview is not { MemberCount: > 0 } p ? ""
        : p.MemberCount == 1 ? "1 member" : $"{p.MemberCount} members";

    public string JoinRuleText => Preview?.JoinRule switch
    {
        ChatJoinRule.Public => "Public",
        ChatJoinRule.Knock => "Ask to join",
        ChatJoinRule.Restricted => "Restricted",
        ChatJoinRule.KnockRestricted => "Restricted or ask to join",
        ChatJoinRule.Invite => "Invite only",
        _ => "",
    };

    public bool CanOpen => Preview is { IsJoined: true };

    public bool CanCancelKnock => Preview is { IsJoined: false, IsKnocked: true };

    public bool CanJoin => Preview is { IsJoined: false, IsKnocked: false } p
        && (p.JoinRule == ChatJoinRule.Public
            || (p.JoinRule is ChatJoinRule.Restricted or ChatJoinRule.KnockRestricted && p.CanJoinRestricted));

    public bool CanKnock => Preview is { IsJoined: false, IsKnocked: false } p
        && (p.JoinRule == ChatJoinRule.Knock
            || (p.JoinRule == ChatJoinRule.KnockRestricted && !p.CanJoinRestricted));

    public bool IsInviteOnly => Preview is { IsJoined: false, IsKnocked: false } && !CanJoin && !CanKnock;

    /// <summary>When loading the preview failed (for example on a server without /room_summary), let the user try joining directly.</summary>
    public bool CanTryJoinFallback => !IsLoading && !IsBusy && Preview == null && ErrorText != null;

    public async Task LoadAsync()
    {
        if (Preview != null)
            return;
        IsLoading = true;
        ErrorText = null;
        try
        {
            Preview = await _chat.Session.GetRoomPreviewAsync(_target, _lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't load the room preview: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void Open()
    {
        if (Preview is not { IsJoined: true } preview)
            return;
        _chat.OpenJoinedRoom(preview.RoomId);
        Close();
    }

    [RelayCommand]
    private async Task JoinAsync()
    {
        if (!CanAct)
            return;
        IsBusy = true;
        ErrorText = null;
        try
        {
            var joinedId = await _chat.Session.JoinRoomAsync(_target, _lifetimeToken);
            if (Preview is not { IsSpace: true })
                _chat.CloseManageRooms();
            _chat.OpenWhenJoined(joinedId);
            Close();
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Joining failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task KnockAsync()
    {
        if (!CanAct || !CanKnock)
            return;
        IsBusy = true;
        ErrorText = null;
        try
        {
            var reason = string.IsNullOrWhiteSpace(KnockReason) ? null : KnockReason.Trim();
            await _chat.Session.KnockRoomAsync(_target, reason, _lifetimeToken);
            if (Preview != null)
                Preview = Preview with { IsKnocked = true };
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Asking to join failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CancelKnockAsync()
    {
        if (!CanAct || Preview is not { IsKnocked: true } preview)
            return;
        IsBusy = true;
        ErrorText = null;
        try
        {
            await _chat.Session.WithdrawKnockAsync(preview.RoomId, _lifetimeToken);
            Preview = preview with { IsKnocked = false };
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Cancelling the request failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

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
