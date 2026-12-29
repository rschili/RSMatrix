using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The dialogs over the chat. Each is open while its property is set.</summary>
public sealed partial class ChatViewModel
{
    private bool HasChatDialog => JoinRooms != null || AddToSpace != null || RoomSettings != null || RoomPreview != null || LeaveSpace != null
        || MessageSource != null || DeviceVerificationRequest != null || UserColorDialog != null || UserVerification != null
        || CreateRoom != null || Question != null || Upload != null;

    internal Action<Models.ClientIssue>? RecordIssue { get; init; }
    private QuestionViewModel? _pendingIssueWarning;

    internal void ShowIssueWarning(QuestionViewModel warning)
    {
        _pendingIssueWarning ??= warning;
        OnChatVisibilityChanged();
    }

    internal void ClearIssueWarning()
    {
        _pendingIssueWarning = null;
        if (Question is { Report: not null } warning)
            Withdraw(warning);
    }

    // Questions and uploads have their own queues instead of using OpenDialog.
    partial void OnQuestionChanged(QuestionViewModel? value) => OnChatVisibilityChanged();
    partial void OnUploadChanged(UploadViewModel? value) => OnChatVisibilityChanged();

    /// <summary>
    /// Creates a dialog and sets the property that holds it. The close callback for the dialog clears the property,
    /// unless another dialog has taken its place.
    /// </summary>
    private T OpenDialog<T>(Func<T?> get, Action<T?> set, Func<Action, T> create) where T : class
    {
        T? dialog = null;
        dialog = create(() =>
        {
            if (get() != dialog)
                return;
            set(null);
            OnChatVisibilityChanged();
            RequestComposerFocus();
        });
        set(dialog);
        OnChatVisibilityChanged();
        return dialog;
    }

    /// <summary>The open upload dialog, if any.</summary>
    [ObservableProperty]
    public partial UploadViewModel? Upload { get; private set; }

    /// <summary>
    /// Opens the upload dialog for files to send to the selected room or thread, one file after another. Canceling
    /// skips that file.
    /// </summary>
    public void OpenUploads(IReadOnlyList<UploadSource> sources)
    {
        if (SelectedConversation is not { } conversation || !conversation.Room.CanSendMessages || sources.Count == 0)
            return;
        OpenUpload(conversation, sources, 0);
    }

    private void OpenUpload(ConversationViewModel conversation, IReadOnlyList<UploadSource> sources, int index)
    {
        UploadViewModel? upload = null;
        upload = new UploadViewModel(sources[index], Client.MaxUploadSize, conversation.SendFileAsync, () =>
        {
            if (Upload != upload)
                return;
            if (index + 1 < sources.Count)
                OpenUpload(conversation, sources, index + 1);
            else
                Upload = null;
        });
        Upload = upload;
        _ = upload.LoadAsync();
    }

    /// <summary>The open Account settings dialog, if any.</summary>
    [ObservableProperty]
    public partial AccountSettingsViewModel? AccountSettings { get; private set; }

    /// <summary>Opens Account settings on the Profile page.</summary>
    [RelayCommand]
    private void OpenAccountSettings() => OpenAccountSettings(AccountSettingsPage.Profile);

    /// <summary>Opens Account settings directly on the Devices page.</summary>
    [RelayCommand]
    private void OpenDevicesSettings() => OpenAccountSettings(AccountSettingsPage.Devices);

    private void OpenAccountSettings(AccountSettingsPage initialPage)
    {
        var settings = OpenDialog(() => AccountSettings, value => AccountSettings = value,
            close => new AccountSettingsViewModel(this, close, initialPage));
        _ = settings.Devices.LoadAsync();
    }

    /// <summary>The open message source dialog, if any.</summary>
    [ObservableProperty]
    public partial MessageSourceViewModel? MessageSource { get; private set; }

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
        OpenDialog(() => MessageSource, value => MessageSource = value, close => new MessageSourceViewModel(message.EventId, json, close));
    }

    /// <summary>The open Room settings dialog, if any.</summary>
    [ObservableProperty]
    public partial RoomSettingsViewModel? RoomSettings { get; private set; }

    partial void OnRoomSettingsChanged(RoomSettingsViewModel? oldValue, RoomSettingsViewModel? newValue) => oldValue?.Dispose();

    internal void OpenRoomSettings(RoomViewModel room, RoomSettingsPage initialPage = RoomSettingsPage.General)
    {
        var settings = OpenDialog(() => RoomSettings, value => RoomSettings = value,
            close => new RoomSettingsViewModel(this, room, close, initialPage: initialPage));
        _ = settings.LoadAsync();
    }

    internal void OpenSpaceSettings(string spaceId, RoomSettingsPage initialPage = RoomSettingsPage.General)
    {
        if (!_spacesById.TryGetValue(spaceId, out var info))
            return;
        var settings = OpenDialog(() => RoomSettings, value => RoomSettings = value,
            close => RoomSettingsViewModel.ForSpace(this, info, close, initialPage: initialPage));
        _ = settings.LoadAsync();
    }

    /// <summary>The open room preview dialog, if any.</summary>
    [ObservableProperty]
    public partial RoomPreviewViewModel? RoomPreview { get; private set; }

    partial void OnRoomPreviewChanged(RoomPreviewViewModel? oldValue, RoomPreviewViewModel? newValue) => oldValue?.Dispose();

    internal void OpenRoomPreview(string target, DirectoryEntryViewModel? entry = null)
    {
        var preview = OpenDialog(() => RoomPreview, value => RoomPreview = value,
            close => new RoomPreviewViewModel(this, target, close, entry));
        _ = preview.LoadAsync();
    }

    [ObservableProperty]
    public partial JoinRoomsViewModel? JoinRooms { get; private set; }

    partial void OnJoinRoomsChanged(JoinRoomsViewModel? oldValue, JoinRoomsViewModel? newValue) => oldValue?.Dispose();

    [RelayCommand]
    internal void OpenJoinRooms()
    {
        if (JoinRooms != null)
            return;
        var dialog = OpenDialog(() => JoinRooms, value => JoinRooms = value, close => new JoinRoomsViewModel(this, close));
        _ = dialog.LoadAsync();
    }

    [ObservableProperty]
    public partial AddToSpaceViewModel? AddToSpace { get; private set; }

    internal void OpenAddToSpace(string spaceId)
    {
        if (FindSpace(spaceId) is not { Permissions.ManageSpaceChildren: true } space)
            return;
        OpenDialog(() => AddToSpace, value => AddToSpace = value, close => new AddToSpaceViewModel(this, space, close));
    }

    /// <summary>The open dialog for leaving a space and optionally its rooms, if any.</summary>
    [ObservableProperty]
    public partial LeaveSpaceViewModel? LeaveSpace { get; private set; }

    partial void OnLeaveSpaceChanged(LeaveSpaceViewModel? oldValue, LeaveSpaceViewModel? newValue) => oldValue?.Dispose();

    internal void OpenLeaveSpace(string spaceId)
    {
        if (!_spacesById.TryGetValue(spaceId, out var info))
            return;
        var children = CollectLeaveSpaceChildren(info);
        OpenDialog(() => LeaveSpace, value => LeaveSpace = value,
            close => new LeaveSpaceViewModel(this, info.Space, children, close));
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

    /// <summary>The open dialog for creating a room or space, if any.</summary>
    [ObservableProperty]
    public partial CreateRoomViewModel? CreateRoom { get; private set; }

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
        OpenDialog(() => CreateRoom, value => CreateRoom = value, close => new CreateRoomViewModel(Client, Lifetime, createdId =>
        {
            if (!isSpace)
                OpenWhenJoined(createdId);
        }, close, isSpace, parent, root));
    }

    /// <summary>The open dialog for choosing a user's name color, if any.</summary>
    [ObservableProperty]
    public partial UserColorViewModel? UserColorDialog { get; private set; }

    internal void OpenUserColorDialog(ChatUser user)
        => OpenDialog(() => UserColorDialog, value => UserColorDialog = value,
            close => new UserColorViewModel(user.DisplayName, UserColors.GetValueOrDefault(user.UserId), AppThemes.Saved,
                color => SetUserColor(user.UserId, color), close));

    /// <summary>The open dialog for another device that asks to be verified, if any.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecurityReminder), nameof(ShowAccountWarning))]
    public partial DeviceVerificationRequestViewModel? DeviceVerificationRequest { get; private set; }

    /// <summary>Requests that come while one is open are ignored; the other device can ask again.</summary>
    private void AskAboutDeviceVerification(Models.DeviceVerificationRequest request)
    {
        if (DeviceVerificationRequest != null || request.Expired.IsCancellationRequested)
            return;
        OpenDialog(() => DeviceVerificationRequest, value => DeviceVerificationRequest = value,
            close => new DeviceVerificationRequestViewModel(request, close));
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

    /// <summary>The open dialog for an interactive user-to-user emoji verification, if any.</summary>
    [ObservableProperty]
    public partial UserVerificationViewModel? UserVerification { get; private set; }

    private void AcceptUserVerification(Models.UserVerificationRequest request)
        => OpenDialog(() => UserVerification, value => UserVerification = value, close => new UserVerificationViewModel(request, close));

    internal void StartUserVerification(ChatUser user)
    {
        if (user.UserId == CurrentUser.UserId)
            return;
        if (UserVerification is { IsDone: false, IsFailed: false, IsIntro: false })
            return;
        OpenDialog(() => UserVerification, value => UserVerification = value,
            close => new UserVerificationViewModel(user, ct => Client.VerifyUserAsync(user.MatrixId, ct), close));
    }

    /// <summary>The dialog showing a new recovery key created or reset from settings, if any.</summary>
    [ObservableProperty]
    public partial RecoveryKeyViewModel? RecoveryKey { get; private set; }

    internal Task ShowRecoveryKeyAsync(string recoveryKey)
    {
        OpenDialog(() => RecoveryKey, value => RecoveryKey = value, close => new RecoveryKeyViewModel(CurrentUser.UserId, recoveryKey, close));
        return KeepRecoveryKeyAsync(recoveryKey);
    }

    /// <summary>The open Change password dialog, if any.</summary>
    [ObservableProperty]
    public partial ChangePasswordViewModel? ChangePassword { get; private set; }

    internal void OpenChangePassword()
        => OpenDialog(() => ChangePassword, value => ChangePassword = value,
            close => new ChangePasswordViewModel(Client, _lifetimeToken, signedOutOthers =>
            {
                if (signedOutOthers && AccountSettings != null)
                    _ = AccountSettings.Devices.LoadAsync();
            }, close));

    /// <summary>The open Add email dialog, if any.</summary>
    [ObservableProperty]
    public partial AddEmailViewModel? AddEmail { get; private set; }

    internal void OpenAddEmail()
        => OpenDialog(() => AddEmail, value => AddEmail = value,
            close => new AddEmailViewModel(Client, _lifetimeToken, () =>
            {
                if (AccountSettings != null)
                    _ = AccountSettings.Profile.LoadContactAddressesAsync();
            }, close));

    /// <summary>The open Deactivate account dialog, if any.</summary>
    [ObservableProperty]
    public partial DeactivateAccountViewModel? DeactivateAccount { get; private set; }

    internal void OpenDeactivateAccount()
        => OpenDialog(() => DeactivateAccount, value => DeactivateAccount = value,
            close => new DeactivateAccountViewModel(Client, _lifetimeToken, () => _ = FinishDeactivationAsync(), close));

    private async Task FinishDeactivationAsync()
    {
        await DisposeAsync();
        _onSessionEnded(null);
    }

    // A room invitation can already be waiting in the hidden chat's question queue.
    [ObservableProperty]
    public partial QuestionViewModel? AccountQuestion { get; private set; }

    internal void AskAccount(QuestionViewModel question)
    {
        if (AccountSettings != null)
            question.AccountId = CurrentUser.UserId;
        question.OnAnswer = async choice =>
        {
            if (AccountQuestion != question || !question.Choices.Contains(choice))
                return;
            AccountQuestion = null;
            await choice.Pick();
        };
        AccountQuestion = question;
    }

    /// <summary>The question shown over the chat, if any. Further questions wait until it is answered.</summary>
    [ObservableProperty]
    public partial QuestionViewModel? Question { get; private set; }

    private readonly Queue<QuestionViewModel> _waitingQuestions = new();

    internal void Ask(QuestionViewModel question)
    {
        question.OnAnswer = AnswerAsync;
        if (Question == null)
            Question = question;
        else
            _waitingQuestions.Enqueue(question);
    }

    [RelayCommand]
    private async Task AnswerAsync(QuestionChoice? choice)
    {
        if (choice == null || Question?.Choices.Contains(choice) != true)
            return;
        Question = _waitingQuestions.TryDequeue(out var next) ? next : null;
        if (Question == null)
            RequestComposerFocus();
        await choice.Pick();
    }

    /// <summary>Withdraws a question that is shown or waiting.</summary>
    private void Withdraw(QuestionViewModel question)
    {
        if (Question == question)
        {
            Question = _waitingQuestions.TryDequeue(out var next) ? next : null;
            if (Question == null)
                RequestComposerFocus();
            return;
        }
        var waiting = _waitingQuestions.Where(q => q != question).ToList();
        _waitingQuestions.Clear();
        foreach (var q in waiting)
            _waitingQuestions.Enqueue(q);
    }
}
