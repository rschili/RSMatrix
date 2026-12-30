using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class PendingRoomViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;

    internal PendingRoomViewModel(ChatViewModel chat, RoomInvite invite)
    {
        _chat = chat;
        Invite = invite;
        RoomId = invite.RoomId;
        Name = invite.DisplayName;
        InviterId = invite.From.User.UserId.Full;
        Detail = $"Invited by {invite.From.DisplayName} ({InviterId})";
        Address = invite.CanonicalAlias?.Full ?? RoomId.Full;
        Topic = invite.Topic;
        AvatarUrl = invite.IsDirect ? invite.From.AvatarUrl ?? invite.AvatarUrl : invite.AvatarUrl;
        Title = invite.IsDirect ? $"{invite.From.DisplayName} wants to chat with you"
            : invite.IsSpace ? $"{invite.From.DisplayName} invited you to a space"
            : $"{invite.From.DisplayName} invited you to a room";
    }

    internal PendingRoomViewModel(ChatViewModel chat, KnockedRoom request)
    {
        _chat = chat;
        RoomId = request.RoomId;
        Name = request.DisplayName;
        Detail = request.CanonicalAlias is { } address ? $"Join requested · {address.Full}" : "Join requested";
        Address = request.CanonicalAlias?.Full ?? RoomId.Full;
        Topic = request.Topic;
        AvatarUrl = request.AvatarUrl;
        Title = request.IsSpace ? "You asked to join this space" : "You asked to join this room";
    }

    internal RoomInvite? Invite { get; }
    internal MatrixId RoomId { get; }
    internal string Title { get; }
    public string Name { get; }
    public bool HasName => Name != Address;
    public string Detail { get; }
    public string Address { get; }
    public string? Topic { get; }
    public string? AvatarUrl { get; }
    public string? InviterId { get; }
    public bool IsDirect => Invite?.IsDirect == true;
    public string ColorSeed => IsDirect ? InviterId! : RoomId.Full;
    public bool IsInvite => Invite != null;

    [ObservableProperty]
    public partial bool IsBusy { get; internal set; }

    [RelayCommand]
    private void Open()
    {
        if (IsInvite)
            _chat.ShowInvite(this);
        else
            _chat.Ask(new QuestionViewModel(Title, "", [
                QuestionChoice.Cancel("Close"),
                new("Cancel request", CancelRequestAsync),
            ]) { PendingRoom = this });
    }

    private async Task CancelRequestAsync()
    {
        IsBusy = true;
        try
        {
            await _chat.WithdrawKnockAsync(RoomId, _chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _chat.ReportIssue($"Couldn't cancel the request to join {Name}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }
}
