using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ChatViewModel
{
    public WorkspaceDialogs Dialogs { get; init; } = new();
    internal bool IsDisposed => _disposed;

    internal void OnDialogVisibilityChanged()
    {
        if (!_disposed)
            OnChatVisibilityChanged();
    }

    // Sync updates only apply to dialogs opened by this account.
    public AccountSettingsViewModel? AccountSettings => Dialogs.Get<AccountSettingsViewModel>(this);
    public RoomSettingsViewModel? RoomSettings => Dialogs.Get<RoomSettingsViewModel>(this);
    public RoomPreviewViewModel? RoomPreview => Dialogs.Get<RoomPreviewViewModel>(this);
    public JoinRoomsViewModel? JoinRooms => Dialogs.Get<JoinRoomsViewModel>(this);
    public AddToSpaceViewModel? AddToSpace => Dialogs.Get<AddToSpaceViewModel>(this);
    public LeaveSpaceViewModel? LeaveSpace => Dialogs.Get<LeaveSpaceViewModel>(this);
    public CreateRoomViewModel? CreateRoom => Dialogs.Get<CreateRoomViewModel>(this);
    public UserColorViewModel? UserColorDialog => Dialogs.Get<UserColorViewModel>(this);
    public UserVerificationViewModel? UserVerification => Dialogs.Get<UserVerificationViewModel>(this);
    public DeactivateAccountViewModel? DeactivateAccount => Dialogs.Get<DeactivateAccountViewModel>(this);
    public RecoveryKeyViewModel? RecoveryKey => Dialogs.Get<RecoveryKeyViewModel>(this);
    public UploadViewModel? Upload => Dialogs.Get<UploadViewModel>(this);
    public QuestionViewModel? Question => Dialogs.Top?.Chat == this ? Dialogs.Question : null;

    internal Action<Models.ClientIssue>? RecordIssue { get; init; }

    internal void ShowIssueWarning(QuestionViewModel warning)
    {
        if (Question?.Report == null && Dialogs.PendingIssueWarning(this) == null)
            AskIncoming(warning);
    }

    internal void ClearIssueWarning()
    {
        if (Dialogs.PendingIssueWarning(this) is { } pending)
            Withdraw(pending);
        if (Question is { Report: not null } warning)
            Withdraw(warning);
    }

    public void OpenUploads(IReadOnlyList<UploadSource> sources)
    {
        if (SelectedConversation is not { } conversation || !conversation.Room.CanSendMessages)
            return;
        foreach (var source in sources)
            Dialogs.Open(this, close => new UploadViewModel(source, Client.MaxUploadSize, conversation.SendFileAsync, close), whenFree: true);
    }

    [RelayCommand]
    private void OpenAccountSettings() => OpenAccountSettings(AccountSettingsPage.Profile);

    [RelayCommand]
    private void OpenDevicesSettings() => OpenAccountSettings(AccountSettingsPage.Devices);

    private void OpenAccountSettings(AccountSettingsPage initialPage)
    {
        var settings = Dialogs.Open(this, close => new AccountSettingsViewModel(this, close, initialPage));
        _ = settings?.Devices.LoadAsync();
    }

    internal async Task ShowSourceAsync(RoomViewModel room, MessageViewModel message)
    {
        string json;
        try
        {
            var original = await room.Model.GetMessageAsync(message.EventId, _lifetimeToken)
                ?? throw new InvalidOperationException("The server doesn't have this message anymore.");
            json = await original.GetSourceAsync(_lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ReportIssue($"Couldn't load the message source: {ex.Message}");
            return;
        }
        Dialogs.Open(this, close => new MessageSourceViewModel(message.EventId, json, close), whenFree: true);
    }

    internal void OpenRoomSettings(RoomViewModel room, RoomSettingsPage initialPage = RoomSettingsPage.General)
    {
        var settings = Dialogs.Open(this, close => new RoomSettingsViewModel(this, room, close, initialPage: initialPage));
        _ = settings?.LoadAsync();
    }

    internal void OpenSpaceSettings(string spaceId, RoomSettingsPage initialPage = RoomSettingsPage.General)
    {
        if (!_spacesById.TryGetValue(spaceId, out var info))
            return;
        var settings = Dialogs.Open(this, close => RoomSettingsViewModel.ForSpace(this, info, close, initialPage: initialPage));
        _ = settings?.LoadAsync();
    }

    internal void OpenRoomPreview(string target, DirectoryEntryViewModel? entry = null)
    {
        var preview = Dialogs.Open(this, close => new RoomPreviewViewModel(this, target, close, entry));
        _ = preview?.LoadAsync();
    }

    [RelayCommand]
    internal void OpenJoinRooms()
    {
        if (JoinRooms != null)
            return;
        var dialog = Dialogs.Open(this, close => new JoinRoomsViewModel(this, close), whenFree: true);
        _ = dialog?.LoadAsync();
    }

    internal void OpenAddToSpace(string spaceId)
    {
        if (FindSpace(spaceId) is not { Permissions.ManageSpaceChildren: true } space)
            return;
        Dialogs.Open(this, close => new AddToSpaceViewModel(this, space, close));
    }

    internal void OpenLeaveSpace(string spaceId)
    {
        if (!_spacesById.TryGetValue(spaceId, out var info))
            return;
        var children = CollectLeaveSpaceChildren(info);
        Dialogs.Open(this, close => new LeaveSpaceViewModel(this, info.Space, children, close));
    }

    private List<LeaveSpaceItemViewModel> CollectLeaveSpaceChildren(ChatSpaceInfo space)
    {
        var result = new List<LeaveSpaceItemViewModel>();
        var visitedSpaces = new HashSet<string>(StringComparer.Ordinal) { space.SpaceId };
        var seenRooms = new HashSet<string>(StringComparer.Ordinal);
        void Walk(ChatSpaceInfo current)
        {
            foreach (var roomId in current.RoomIds)
            {
                if (seenRooms.Add(roomId) && _roomsById.TryGetValue(roomId, out var room))
                    result.Add(new(room.Model, room.Name, room.AvatarUrl));
            }
            foreach (var subId in current.Subspaces)
            {
                if (!visitedSpaces.Add(subId) || !_spacesById.TryGetValue(subId, out var sub))
                    continue;
                result.Add(new(sub.Space, sub.Name, sub.AvatarUrl));
                Walk(sub);
            }
        }
        Walk(space);
        return result;
    }

    [RelayCommand]
    internal void OpenCreateRoomDialog() => OpenCreateDialog(isSpace: false, parentSpaceId: null);

    internal void AskToCreateRoomInSpace(string spaceId)
        => OpenCreateDialog(isSpace: false, parentSpaceId: spaceId);

    [RelayCommand]
    private void CreateSpace() => AskToCreateSpace();

    internal void AskToCreateSpace(string? parentSpaceId = null)
        => OpenCreateDialog(isSpace: true, parentSpaceId: parentSpaceId);

    private void OpenCreateDialog(bool isSpace, string? parentSpaceId)
    {
        var parent = parentSpaceId == null ? null : FindSpace(parentSpaceId)?.Space;
        if (parentSpaceId != null && parent == null)
            return;
        var root = parentSpaceId == null ? null : FindSpace(FindRootSpaceId(parentSpaceId))?.Space;
        Dialogs.Open(this, close => new CreateRoomViewModel(Client, Lifetime, createdId =>
        {
            if (!isSpace)
                OpenWhenJoined(createdId);
        }, close, isSpace, parent, root));
    }

    internal void OpenUserColorDialog(ChatUser user)
        => Dialogs.Open(this, close => new UserColorViewModel(user.DisplayName, UserColors.GetValueOrDefault(user.UserId), AppThemes.Saved,
            color => SetUserColor(user.UserId, color), close));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecurityReminder), nameof(ShowAccountWarning))]
    public partial DeviceVerificationRequestViewModel? DeviceVerificationRequest { get; private set; }

    private void AskAboutDeviceVerification(Models.DeviceVerificationRequest request)
    {
        if (DeviceVerificationRequest != null || request.Expired.IsCancellationRequested)
            return;
        DeviceVerificationRequest = Dialogs.Open(this, close => new DeviceVerificationRequestViewModel(request, () =>
        {
            DeviceVerificationRequest = null;
            close();
        }), whenFree: true);
    }

    /// <summary>Non-modal top banner for an incoming user verification request, if any.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecurityReminder), nameof(ShowAccountWarning))]
    public partial UserVerificationBannerViewModel? IncomingUserVerification { get; private set; }

    private void OfferUserVerification(Models.UserVerificationRequest request)
    {
        if (IncomingUserVerification != null || UserVerification != null || request.Expired.IsCancellationRequested)
            return;
        UserVerificationBannerViewModel? banner = null;
        banner = new UserVerificationBannerViewModel(request, AcceptUserVerification, () =>
        {
            if (IncomingUserVerification == banner)
                IncomingUserVerification = null;
        });
        IncomingUserVerification = banner;
    }

    private void AcceptUserVerification(Models.UserVerificationRequest request)
        => Dialogs.Open(this, close => new UserVerificationViewModel(request, close));

    internal void StartUserVerification(ChatUser user)
    {
        if (user.UserId == CurrentUser.UserId)
            return;
        if (UserVerification is { IsDone: false, IsFailed: false, IsIntro: false })
            return;
        Dialogs.Open(this, close => new UserVerificationViewModel(user, ct => Client.VerifyUserAsync(user.MatrixId, ct), close));
    }

    internal Task ShowRecoveryKeyAsync(string recoveryKey)
    {
        Dialogs.Open(this, close => new RecoveryKeyViewModel(CurrentUser.UserId, recoveryKey, close));
        return KeepRecoveryKeyAsync(recoveryKey);
    }

    internal void OpenChangePassword()
        => Dialogs.Open(this, close => new ChangePasswordViewModel(Client, _lifetimeToken, signedOutOthers =>
        {
            if (signedOutOthers && AccountSettings != null)
                _ = AccountSettings.Devices.LoadAsync();
        }, close));

    internal void OpenAddEmail()
        => Dialogs.Open(this, close => new AddEmailViewModel(Client, _lifetimeToken, () =>
        {
            if (AccountSettings != null)
                _ = AccountSettings.Profile.LoadContactAddressesAsync();
        }, close));

    internal void OpenDeactivateAccount()
        => Dialogs.Open(this, close => new DeactivateAccountViewModel(Client, _lifetimeToken, () => _ = FinishDeactivationAsync(), close));

    private async Task FinishDeactivationAsync()
    {
        await DisposeAsync();
        _onSessionEnded(null);
    }

    internal void Ask(QuestionViewModel question) => Dialogs.Ask(this, question, incoming: false);

    private void AskIncoming(QuestionViewModel question) => Dialogs.Ask(this, question, incoming: true);

    private void Withdraw(QuestionViewModel question) => Dialogs.Close(question);
}
