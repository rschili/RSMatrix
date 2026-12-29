using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class PendingRoomViewModel : ObservableObject
{
    internal ChatViewModel Chat { get; }

    internal PendingRoomViewModel(ChatViewModel chat, RoomInvite invite)
    {
        Chat = chat;
        Invite = invite;
        RoomId = invite.RoomId;
        Name = invite.DisplayName;
        Detail = $"Invited by {invite.From.DisplayName} ({invite.From.User.UserId.Full})";
    }

    internal PendingRoomViewModel(ChatViewModel chat, KnockedRoom request)
    {
        Chat = chat;
        RoomId = request.RoomId;
        Name = request.DisplayName;
        Detail = request.CanonicalAlias is { } address ? $"Join requested · {address.Full}" : "Join requested";
    }

    internal RoomInvite? Invite { get; }
    internal MatrixId RoomId { get; }
    public string Name { get; }
    public string Detail { get; }
    public bool IsInvite => Invite != null;

    [ObservableProperty]
    public partial bool IsBusy { get; internal set; }

    [RelayCommand]
    private Task AcceptAsync() => Chat.AnswerInviteAsync(RoomId.Full, true);

    [RelayCommand]
    private Task DeclineAsync() => Chat.AnswerInviteAsync(RoomId.Full, false);

    [RelayCommand]
    private async Task CancelRequestAsync()
    {
        IsBusy = true;
        try
        {
            await Chat.WithdrawKnockAsync(RoomId, Chat.Lifetime);
        }
        catch (OperationCanceledException) when (Chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Chat.ReportIssue($"Couldn't cancel the request to join {Name}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }
}
