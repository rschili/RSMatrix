using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

public enum RoomSettingsPage
{
    General = 0,
    Access = 1,
    Addresses = 2,
    History = 3,
    Permissions = 4,
    JoinRequests = 5,
    Invited = 6,
    Banned = 7,
}

/// <summary>
/// Room settings: general details and upgrade, access and public directory listing, room addresses, history visibility,
/// permissions, join requests, invited users and bans.
/// </summary>
public sealed partial class RoomSettingsViewModel : ObservableObject, IDisposable
{
    internal const int PictureSize = 512;

    private readonly ChatViewModel _chat;
    private readonly Action _close;
    private string _savedName;
    private string _savedTopic;
    private bool _removePicture;
    private IReadOnlyList<string> _localAliasNames = [];

    public RoomSettingsViewModel(ChatViewModel chat, RoomViewModel room, Action close, bool isSpace = false,
        RoomSettingsPage initialPage = RoomSettingsPage.General)
    {
        _chat = chat;
        Room = room;
        _close = close;
        IsSpace = isSpace;
        SelectedPageIndex = (int)initialPage;
        _savedName = room.ExplicitName;
        _savedTopic = room.Topic ?? "";
        RoomName = _savedName;
        RoomTopic = _savedTopic;
        _historyVisibility = room.HistoryVisibility;
        _joinRule = room.JoinRule;
        PermissionsPage = new RoomPermissionsViewModel(chat, room, isSpace);
        room.PropertyChanged += OnRoomChanged;
    }

    public RoomPermissionsViewModel PermissionsPage { get; }

    [ObservableProperty]
    public partial int SelectedPageIndex { get; set; }

    public static RoomSettingsViewModel ForSpace(ChatViewModel chat, ChatSpaceInfo space, Action close,
        RoomSettingsPage initialPage = RoomSettingsPage.General)
        => new(chat, new RoomViewModel(space.Space, chat), close, isSpace: true, initialPage: initialPage);

    public bool IsSpace { get; }
    public string KindLabel => IsSpace ? "space" : "room";
    public string IdLabel => IsSpace ? "Space ID" : "Room ID";
    public string VersionText => IsSpace ? $"Space version {Room.RoomVersion}" : $"Room version {Room.RoomVersion}";
    public string NamePlaceholder => IsSpace ? "Unnamed space" : "Unnamed room";
    public string AccessDescription => IsSpace ? "Who can join this space." : "Who can join this room.";
    public string DirectoryDescription => IsSpace
        ? "List this space in the server's public room directory"
        : "List this room in the server's public room directory";

    private void OnRoomChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RoomViewModel.HistoryVisibility) when !IsSavingHistoryVisibility:
                ShowHistoryVisibility(Room.HistoryVisibility);
                break;
            case nameof(RoomViewModel.JoinRule) when !IsSavingJoinRule:
                ShowJoinRule(Room.JoinRule);
                OnPropertyChanged(nameof(ShowJoinRequestsPage));
                break;
            case nameof(RoomViewModel.PendingJoinRequestCount):
                OnPropertyChanged(nameof(ShowJoinRequestsPage));
                OnPropertyChanged(nameof(PendingJoinRequestCount));
                OnPropertyChanged(nameof(HasPendingJoinRequests));
                break;
            case nameof(RoomViewModel.ExplicitName) when !IsSavingGeneral:
                var wasNameUnedited = RoomName == _savedName;
                _savedName = Room.ExplicitName;
                if (wasNameUnedited)
                    RoomName = _savedName;
                SaveGeneralCommand.NotifyCanExecuteChanged();
                break;
            case nameof(RoomViewModel.Topic) when !IsSavingGeneral:
                var wasTopicUnedited = RoomTopic == _savedTopic;
                _savedTopic = Room.Topic ?? "";
                if (wasTopicUnedited)
                    RoomTopic = _savedTopic;
                SaveGeneralCommand.NotifyCanExecuteChanged();
                break;
            case nameof(RoomViewModel.RoomAvatarUrl) when !IsSavingGeneral:
                OnPropertyChanged(nameof(RoomAvatarUrl));
                OnPropertyChanged(nameof(HasRoomPicture));
                SaveGeneralCommand.NotifyCanExecuteChanged();
                break;
            case nameof(RoomViewModel.CanonicalAlias) or nameof(RoomViewModel.AltAliases):
                OnPropertyChanged(nameof(CanonicalAlias));
                OnPropertyChanged(nameof(HasCanonicalAlias));
                OnPropertyChanged(nameof(CanUnsetMainAlias));
                RebuildLocalAliasRows();
                break;
            case nameof(RoomViewModel.RoomVersion) or nameof(RoomViewModel.IsUpgraded):
                OnPropertyChanged(nameof(CanUpgradeRoom));
                OnPropertyChanged(nameof(UpgradeNote));
                OnPropertyChanged(nameof(CanEnableEncryption));
                break;
            case nameof(RoomViewModel.IsEncrypted):
                OnPropertyChanged(nameof(CanEnableEncryption));
                break;
            case nameof(RoomViewModel.Permissions):
                OnPropertyChanged(nameof(CanChangeName));
                OnPropertyChanged(nameof(CanChangeTopic));
                OnPropertyChanged(nameof(CanChangeAvatar));
                OnPropertyChanged(nameof(CanChangeHistoryVisibility));
                OnPropertyChanged(nameof(CanChangeJoinRule));
                OnPropertyChanged(nameof(CanChangeCanonicalAlias));
                OnPropertyChanged(nameof(CanUnsetMainAlias));
                OnPropertyChanged(nameof(CanUpgradeRoom));
                OnPropertyChanged(nameof(CanEnableEncryption));
                SaveGeneralCommand.NotifyCanExecuteChanged();
                RebuildLocalAliasRows();
                PermissionsPage.Refresh();
                break;
        }
    }

    public RoomViewModel Room { get; }

    public string ServerDomain => _chat.Session.ServerDomain;

    // --- General page ---

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveGeneralCommand))]
    public partial string RoomName { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveGeneralCommand))]
    public partial string RoomTopic { get; set; } = "";

    /// <summary>The room's picture now, or null while a new one is staged or after Remove.</summary>
    public string? RoomAvatarUrl => _removePicture || NewPicture != null ? null : Room.RoomAvatarUrl;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoomAvatarUrl), nameof(HasRoomPicture))]
    [NotifyCanExecuteChangedFor(nameof(SaveGeneralCommand))]
    public partial EncodedImage? NewPicture { get; private set; }

    public bool HasRoomPicture => NewPicture != null || RoomAvatarUrl != null;

    public bool CanChangeName => Room.Permissions.ChangeName && !IsSavingGeneral;
    public bool CanChangeTopic => Room.Permissions.ChangeTopic && !IsSavingGeneral;
    public bool CanChangeAvatar => Room.Permissions.ChangeAvatar && !IsSavingGeneral;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeName), nameof(CanChangeTopic), nameof(CanChangeAvatar))]
    [NotifyCanExecuteChangedFor(nameof(SaveGeneralCommand))]
    public partial bool IsSavingGeneral { get; private set; }

    [ObservableProperty]
    public partial string? GeneralError { get; private set; }

    internal async Task ChoosePictureAsync(byte[] content)
    {
        GeneralError = null;
        try
        {
            NewPicture = await Task.Run(() => ImageShrinker.Shrink(content, PictureSize, PictureSize));
            _removePicture = false;
        }
        catch (InvalidDataException)
        {
            GeneralError = "That file isn't a picture.";
        }
    }

    internal void ReportGeneralError(string message) => GeneralError = message;

    [RelayCommand]
    private void RemovePicture()
    {
        _removePicture = true;
        NewPicture = null;
        OnPropertyChanged(nameof(RoomAvatarUrl));
        OnPropertyChanged(nameof(HasRoomPicture));
        SaveGeneralCommand.NotifyCanExecuteChanged();
    }

    private bool HasNameChange => Room.Permissions.ChangeName && Normalize(RoomName) != Normalize(_savedName);
    private bool HasTopicChange => Room.Permissions.ChangeTopic && Normalize(RoomTopic) != Normalize(_savedTopic);
    private bool HasPictureRemoved => Room.Permissions.ChangeAvatar && _removePicture && Room.RoomAvatarUrl != null;
    private bool HasPictureChange => Room.Permissions.ChangeAvatar && (NewPicture != null || HasPictureRemoved);

    private static string? Normalize(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private bool CanSaveGeneral() => !IsSavingGeneral && (HasNameChange || HasTopicChange || HasPictureChange);

    [RelayCommand(CanExecute = nameof(CanSaveGeneral))]
    private async Task SaveGeneralAsync()
    {
        IsSavingGeneral = true;
        GeneralError = null;
        try
        {
            if (HasNameChange)
            {
                var name = Normalize(RoomName);
                await Room.Model.SetNameAsync(name, _chat.Lifetime);
                _savedName = name ?? "";
                RoomName = _savedName;
            }
            if (HasTopicChange)
            {
                var topic = Normalize(RoomTopic);
                await Room.Model.SetTopicAsync(topic, _chat.Lifetime);
                _savedTopic = topic ?? "";
                RoomTopic = _savedTopic;
            }
            if (Room.Permissions.ChangeAvatar && NewPicture is { } picture)
            {
                using var content = new MemoryStream(picture.Content, writable: false);
                await Room.Model.SetAvatarAsync(content, picture.MimeType, cancellationToken: _chat.Lifetime);
                NewPicture = null;
                _removePicture = false;
            }
            else if (HasPictureRemoved)
            {
                await Room.Model.RemoveAvatarAsync(_chat.Lifetime);
                _removePicture = false;
            }
            OnPropertyChanged(nameof(RoomAvatarUrl));
            OnPropertyChanged(nameof(HasRoomPicture));
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            GeneralError = $"Couldn't save: {ex.Message}";
        }
        finally
        {
            IsSavingGeneral = false;
        }
    }

    // --- Encryption ---

    public bool CanEnableEncryption => !IsSpace && Room.CanEnableEncryption && !IsEnablingEncryption;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableEncryption))]
    public partial bool IsEnablingEncryption { get; private set; }

    [RelayCommand]
    private void AskToEnableEncryption()
    {
        if (!CanEnableEncryption)
            return;
        _chat.AskToEnableEncryption(Room, EnableEncryptionAsync);
    }

    internal async Task EnableEncryptionAsync()
    {
        IsEnablingEncryption = true;
        GeneralError = null;
        try
        {
            await _chat.Session.EnableEncryptionAsync(Room.RoomId, _chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            GeneralError = $"Enabling encryption failed: {ex.Message}";
        }
        finally
        {
            IsEnablingEncryption = false;
        }
    }

    // --- Room upgrade ---

    public string? DefaultRoomVersion => _chat.Session.DefaultRoomVersion;

    public bool CanUpgradeRoom => Room.Permissions.Upgrade && !Room.IsUpgraded && !IsUpgrading
        && DefaultRoomVersion != null && Room.RoomVersion != DefaultRoomVersion;

    public string UpgradeNote => $"This room uses version {Room.RoomVersion}. Your server's default is version {DefaultRoomVersion}.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpgradeRoom))]
    public partial bool IsUpgrading { get; private set; }

    [RelayCommand]
    private void AskToUpgradeRoom()
    {
        if (!CanUpgradeRoom || DefaultRoomVersion is not { } targetVersion)
            return;
        _chat.Ask(new QuestionViewModel(
            $"Upgrade {Room.Name} to version {targetVersion}?",
            "This creates a new room and marks the current room as read-only. In invite-only rooms, members need to be invited to the new room.",
            [QuestionChoice.Cancel(), new("Upgrade room", () => UpgradeRoomAsync(targetVersion), IsAccent: true)]));
    }

    internal async Task UpgradeRoomAsync(string targetVersion)
    {
        IsUpgrading = true;
        GeneralError = null;
        try
        {
            var replacementRoomId = await _chat.Session.UpgradeRoomAsync(Room.RoomId, targetVersion, _chat.Lifetime);
            Close();
            _chat.OpenWhenJoined(replacementRoomId);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            GeneralError = $"Upgrading failed: {ex.Message}";
        }
        finally
        {
            IsUpgrading = false;
        }
    }

    // --- History visibility ---

    private HistoryVisibility _historyVisibility;

    // For radio buttons: checking one saves its setting, unchecking does nothing.
    public bool IsSharedHistory
    {
        get => _historyVisibility == HistoryVisibility.Shared;
        set => SelectHistoryVisibility(value, HistoryVisibility.Shared);
    }

    public bool IsInvitedHistory
    {
        get => _historyVisibility == HistoryVisibility.Invited;
        set => SelectHistoryVisibility(value, HistoryVisibility.Invited);
    }

    public bool IsJoinedHistory
    {
        get => _historyVisibility == HistoryVisibility.Joined;
        set => SelectHistoryVisibility(value, HistoryVisibility.Joined);
    }

    public bool IsWorldReadableHistory
    {
        get => _historyVisibility == HistoryVisibility.WorldReadable;
        set => SelectHistoryVisibility(value, HistoryVisibility.WorldReadable);
    }

    public bool CanChangeHistoryVisibility => Room.Permissions.ChangeHistoryVisibility && !IsSavingHistoryVisibility;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeHistoryVisibility))]
    public partial bool IsSavingHistoryVisibility { get; private set; }

    [ObservableProperty]
    public partial string? HistoryVisibilityError { get; private set; }

    private void SelectHistoryVisibility(bool isChecked, HistoryVisibility visibility)
    {
        if (isChecked && visibility != _historyVisibility)
            _ = SaveHistoryVisibilityAsync(visibility);
    }

    internal async Task SaveHistoryVisibilityAsync(HistoryVisibility visibility)
    {
        ShowHistoryVisibility(visibility);
        IsSavingHistoryVisibility = true;
        HistoryVisibilityError = null;
        try
        {
            await Room.Model.SetHistoryVisibilityAsync(visibility, _chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            HistoryVisibilityError = $"Saving failed: {ex.Message}";
            ShowHistoryVisibility(Room.HistoryVisibility);
        }
        finally
        {
            IsSavingHistoryVisibility = false;
        }
    }

    private void ShowHistoryVisibility(HistoryVisibility visibility)
    {
        _historyVisibility = visibility;
        OnPropertyChanged(nameof(IsSharedHistory));
        OnPropertyChanged(nameof(IsInvitedHistory));
        OnPropertyChanged(nameof(IsJoinedHistory));
        OnPropertyChanged(nameof(IsWorldReadableHistory));
    }

    // --- Access & public room directory ---

    private JoinRule _joinRule;

    public bool IsInviteJoinRule
    {
        get => _joinRule == JoinRule.Invite;
        set => SelectJoinRule(value, JoinRule.Invite);
    }

    public bool IsKnockJoinRule
    {
        get => _joinRule == JoinRule.Knock;
        set => SelectJoinRule(value, JoinRule.Knock);
    }

    public bool IsPublicJoinRule
    {
        get => _joinRule == JoinRule.Public;
        set => SelectJoinRule(value, JoinRule.Public);
    }

    private IReadOnlyList<string> ParentSpaceIdsForRestriction
        => IsSpace ? [] : _chat.GetRestrictionSpaceIdsForRoom(Room.RoomId);

    public bool CanChooseSpaceMembersJoinRule => !IsSpace && ParentSpaceIdsForRestriction.Count > 0;

    public bool IsSpaceMembersJoinRule
    {
        get => _joinRule is JoinRule.Restricted or JoinRule.KnockRestricted && CanChooseSpaceMembersJoinRule;
        set => SelectJoinRule(value, JoinRule.Restricted);
    }

    public bool IsRestrictedJoinRule => _joinRule is JoinRule.Restricted or JoinRule.KnockRestricted;
    public bool ShowExternalRestrictedNote => IsRestrictedJoinRule && !CanChooseSpaceMembersJoinRule;

    public bool CanChangeJoinRule => Room.Permissions.ChangeJoinRules && !IsSavingJoinRule;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeJoinRule))]
    public partial bool IsSavingJoinRule { get; private set; }

    [ObservableProperty]
    public partial string? JoinRuleError { get; private set; }

    private void SelectJoinRule(bool isChecked, JoinRule joinRule)
    {
        if (isChecked && joinRule != _joinRule)
            _ = SaveJoinRuleAsync(joinRule);
    }

    internal async Task SaveJoinRuleAsync(JoinRule joinRule)
    {
        ShowJoinRule(joinRule);
        IsSavingJoinRule = true;
        JoinRuleError = null;
        try
        {
            if (joinRule == JoinRule.Restricted)
                await Room.Model.SetJoinRuleAsync(joinRule, ParentSpaceIdsForRestriction.Select(RoomId.Parse).ToList(), _chat.Lifetime);
            else
                await Room.Model.SetJoinRuleAsync(joinRule, _chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            JoinRuleError = $"Saving failed: {ex.Message}";
            ShowJoinRule(Room.JoinRule);
        }
        finally
        {
            IsSavingJoinRule = false;
        }
    }

    private void ShowJoinRule(JoinRule joinRule)
    {
        _joinRule = joinRule;
        OnPropertyChanged(nameof(IsInviteJoinRule));
        OnPropertyChanged(nameof(IsKnockJoinRule));
        OnPropertyChanged(nameof(IsPublicJoinRule));
        OnPropertyChanged(nameof(IsSpaceMembersJoinRule));
        OnPropertyChanged(nameof(IsRestrictedJoinRule));
        OnPropertyChanged(nameof(ShowExternalRestrictedNote));
        OnPropertyChanged(nameof(ShowJoinRequestsPage));
    }

    private bool _isListedInDirectory;
    private bool _savedListedInDirectory;

    public bool IsListedInDirectory
    {
        get => _isListedInDirectory;
        set
        {
            if (value == _isListedInDirectory)
                return;
            _ = SaveDirectoryListingAsync(value);
        }
    }

    public bool CanChangeDirectoryListing => !IsLoading && !IsSavingDirectoryListing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeDirectoryListing))]
    public partial bool IsSavingDirectoryListing { get; private set; }

    [ObservableProperty]
    public partial string? DirectoryListingError { get; private set; }

    internal async Task SaveDirectoryListingAsync(bool listed)
    {
        ShowDirectoryListing(listed);
        IsSavingDirectoryListing = true;
        DirectoryListingError = null;
        try
        {
            await Room.Model.SetListedInDirectoryAsync(listed, _chat.Lifetime);
            _savedListedInDirectory = listed;
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DirectoryListingError = $"Saving failed: {ex.Message}";
            ShowDirectoryListing(_savedListedInDirectory);
        }
        finally
        {
            IsSavingDirectoryListing = false;
        }
    }

    private void ShowDirectoryListing(bool listed)
    {
        _isListedInDirectory = listed;
        OnPropertyChanged(nameof(IsListedInDirectory));
    }

    // --- Addresses ---

    public string? CanonicalAlias => Room.CanonicalAlias;
    public bool HasCanonicalAlias => CanonicalAlias != null;
    public bool CanChangeCanonicalAlias => Room.Permissions.ChangeCanonicalAlias && !IsSavingAlias;
    public bool CanUnsetMainAlias => CanChangeCanonicalAlias && HasCanonicalAlias;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoLocalAliases))]
    public partial IReadOnlyList<RoomAliasRowViewModel> LocalAliases { get; private set; } = [];

    public bool HasNoLocalAliases => !IsLoading && LocalAliases.Count == 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddAliasCommand))]
    public partial string NewAliasLocalpart { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeCanonicalAlias), nameof(CanUnsetMainAlias))]
    [NotifyCanExecuteChangedFor(nameof(AddAliasCommand))]
    public partial bool IsSavingAlias { get; private set; }

    [ObservableProperty]
    public partial string? AddressError { get; private set; }

    private void RebuildLocalAliasRows()
    {
        var main = Room.CanonicalAlias;
        var canChangeMain = CanChangeCanonicalAlias;
        LocalAliases = _localAliasNames
            .OrderByDescending(a => a == main)
            .ThenBy(a => a, StringComparer.OrdinalIgnoreCase)
            .Select(address => new RoomAliasRowViewModel(
                address,
                isMain: address == main,
                canMakeMain: canChangeMain && address != main,
                makeMain: () => _ = SetMainAliasAsync(address),
                remove: () => AskToRemoveAlias(address)))
            .ToList();
    }

    private bool CanAddAlias() => !IsSavingAlias && !string.IsNullOrWhiteSpace(NewAliasLocalpart);

    [RelayCommand(CanExecute = nameof(CanAddAlias))]
    private async Task AddAliasAsync()
    {
        AddressError = null;
        var localpart = NewAliasLocalpart.Trim();
        if (localpart.IndexOfAny(['#', ':']) >= 0)
        {
            AddressError = "Enter only the address name, without # or server.";
            return;
        }
        IsSavingAlias = true;
        try
        {
            var added = (await Room.Model.AddAliasAsync(localpart, _chat.Lifetime)).Full;
            if (!_localAliasNames.Contains(added, StringComparer.Ordinal))
                _localAliasNames = [.. _localAliasNames, added];
            NewAliasLocalpart = "";
            RebuildLocalAliasRows();
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_ROOM_IN_USE")
        {
            AddressError = "That room address is already taken.";
        }
        catch (Exception ex)
        {
            AddressError = $"Adding the address failed: {ex.Message}";
        }
        finally
        {
            IsSavingAlias = false;
        }
    }

    [RelayCommand]
    private Task UnsetMainAliasAsync() => SetMainAliasAsync(null);

    internal async Task SetMainAliasAsync(string? alias)
    {
        AddressError = null;
        IsSavingAlias = true;
        try
        {
            var alt = Room.Model.AltAliases.Where(a => a.Full != alias).ToList();
            await Room.Model.SetCanonicalAliasAsync(alias == null ? null : RoomAlias.Parse(alias), alt, _chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AddressError = $"Updating the main address failed: {ex.Message}";
        }
        finally
        {
            IsSavingAlias = false;
            RebuildLocalAliasRows();
        }
    }

    private void AskToRemoveAlias(string alias)
        => _chat.Ask(new QuestionViewModel(
            $"Remove {alias}?",
            "People won't be able to find or join the room through this address anymore.",
            [QuestionChoice.Cancel(), new("Remove", () => RemoveAliasAsync(alias), IsAccent: true)]));

    internal async Task RemoveAliasAsync(string alias)
    {
        AddressError = null;
        IsSavingAlias = true;
        try
        {
            await Room.Model.RemoveAliasAsync(RoomAlias.Parse(alias), _chat.Lifetime);
            _localAliasNames = _localAliasNames.Where(a => a != alias).ToList();
            if (Room.Model.CanonicalAlias?.Full == alias && Room.Permissions.ChangeCanonicalAlias)
            {
                var remainingAlt = Room.Model.AltAliases.Where(a => a.Full != alias).ToList();
                await Room.Model.SetCanonicalAliasAsync(null, remainingAlt, _chat.Lifetime);
            }
            RebuildLocalAliasRows();
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AddressError = $"Removing the address failed: {ex.Message}";
        }
        finally
        {
            IsSavingAlias = false;
        }
    }

    // --- Join requests, Invited & Banned ---

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoJoinRequests), nameof(ShowJoinRequestsPage), nameof(PendingJoinRequestCount), nameof(HasPendingJoinRequests))]
    public partial IReadOnlyList<JoinRequestRowViewModel> JoinRequests { get; private set; } = [];

    public bool HasNoJoinRequests => !IsLoading && JoinRequests.Count == 0;

    public int PendingJoinRequestCount => JoinRequests.Count > 0 ? JoinRequests.Count : Room.PendingJoinRequestCount;

    public bool HasPendingJoinRequests => PendingJoinRequestCount > 0;

    public bool ShowJoinRequestsPage => PendingJoinRequestCount > 0
        || _joinRule is JoinRule.Knock or JoinRule.KnockRestricted
        || Room.JoinRule is JoinRule.Knock or JoinRule.KnockRestricted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoInvited))]
    public partial IReadOnlyList<PersonRowViewModel> Invited { get; private set; } = [];

    public bool HasNoInvited => !IsLoading && Invited.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoBanned))]
    public partial IReadOnlyList<PersonRowViewModel> Banned { get; private set; } = [];

    public bool HasNoBanned => !IsLoading && Banned.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoJoinRequests), nameof(HasNoInvited), nameof(HasNoBanned), nameof(HasNoLocalAliases), nameof(CanChangeDirectoryListing))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    internal async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var membersTask = _chat.Session.GetMembersAsync(Room.RoomId, _chat.Lifetime);
            var bansTask = _chat.Session.GetBannedUsersAsync(Room.RoomId, _chat.Lifetime);
            var joinRequestsTask = Room.Model.GetJoinRequestsAsync(_chat.Lifetime);
            var aliasesTask = LoadAliasesSafeAsync();
            var directoryTask = LoadDirectoryVisibilitySafeAsync();

            var members = await membersTask;
            var bans = await bansTask;
            var joinRequests = await joinRequestsTask;
            _localAliasNames = await aliasesTask;
            _savedListedInDirectory = await directoryTask;
            ShowDirectoryListing(_savedListedInDirectory);
            RebuildLocalAliasRows();
            PermissionsPage.Load(members);

            ApplyJoinRequests(joinRequests);
            Invited = members.Where(m => m.IsInvited)
                .OrderBy(m => m.User.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(m => new PersonRowViewModel(m.User, null, "Cancel invite…", m.CanKick ? row => AskToCancelInvite(row) : null))
                .ToList();
            Banned = bans
                .OrderBy(b => b.User.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(b => new PersonRowViewModel(b.User, DescribeBan(b), "Unban…", b.CanUnban ? row => AskToUnban(row) : null))
                .ToList();
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't load the lists: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyJoinRequests(IReadOnlyList<JoinRequest> requests)
    {
        var permissions = Room.Model.Permissions;
        var rows = requests.Select(request => Row(ChatUser.From(request.From), request.Reason, permissions.CanKick(request.From.User.UserId)));
        if (requests.Count == 0 && Room.PendingJoinRequestCount > 0)
            rows = _chat.GetPendingJoinRequests(Room.RoomId).Select(request => Row(request.From, request.Reason, permissions.Invite));
        JoinRequests = rows.OrderBy(row => row.User.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();

        JoinRequestRowViewModel Row(ChatUser user, string? reason, bool canDecline)
            => new(user, reason, permissions.Invite, canDecline,
                row => AnswerJoinRequestAsync(row, accept: true), row => AnswerJoinRequestAsync(row, accept: false));
    }

    internal async Task RefreshJoinRequestsAsync()
    {
        try
        {
            var joinRequests = await Room.Model.GetJoinRequestsAsync(_chat.Lifetime);
            ApplyJoinRequests(joinRequests);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't load join requests: {ex.Message}";
        }
    }

    private async Task AnswerJoinRequestAsync(JoinRequestRowViewModel row, bool accept)
    {
        ErrorText = null;
        row.IsBusy = true;
        try
        {
            await _chat.HandleJoinRequestAsync(Room.RoomId, row.User.UserId, accept);
            JoinRequests = JoinRequests.Where(r => r != row).ToList();
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = accept
                ? $"Accepting {row.User.DisplayName}'s request failed: {ex.Message}"
                : $"Declining {row.User.DisplayName}'s request failed: {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    internal void RefreshPowerLevels() => PermissionsPage.Refresh();

    private async Task<IReadOnlyList<string>> LoadAliasesSafeAsync()
    {
        try
        {
            var aliases = await Room.Model.GetLocalAliasesAsync(_chat.Lifetime);
            return aliases.Select(alias => alias.Full).ToList();
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AddressError = $"Couldn't load local addresses: {ex.Message}";
            return [];
        }
    }

    private async Task<bool> LoadDirectoryVisibilitySafeAsync()
    {
        try
        {
            return await Room.Model.IsListedInDirectoryAsync(_chat.Lifetime);
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            DirectoryListingError = $"Couldn't check directory visibility: {ex.Message}";
            return false;
        }
    }

    private static string? DescribeBan(ChatBan ban) => (ban.BannedBy, ban.Reason) switch
    {
        ({ } by, { } reason) => $"Banned by {by.DisplayName}: {reason}",
        ({ } by, null) => $"Banned by {by.DisplayName}",
        (null, { } reason) => reason,
        _ => null,
    };

    private void AskToCancelInvite(PersonRowViewModel row)
        => _chat.Ask(new QuestionViewModel($"Cancel {row.User.DisplayName}'s invite?", $"They won't be able to join {Room.Name} with it.",
            [QuestionChoice.Cancel("Keep invite"), new("Cancel invite", () => RunAsync(row,
                () => _chat.Session.KickAsync(Room.RoomId, row.User.UserId, null, _chat.Lifetime), "Canceling the invite"), IsAccent: true)]));

    private void AskToUnban(PersonRowViewModel row)
        => _chat.Ask(new QuestionViewModel($"Unban {row.User.DisplayName}?",
            $"They can join {Room.Name} again if it's public or someone invites them.",
            [QuestionChoice.Cancel(), new("Unban", () => RunAsync(row,
                () => _chat.Session.UnbanAsync(Room.RoomId, row.User.UserId, _chat.Lifetime), "Unbanning"), IsAccent: true)]));

    /// <summary>Runs the row's action and takes the row out of its list once it worked.</summary>
    private async Task RunAsync(PersonRowViewModel row, Func<Task> action, string what)
    {
        ErrorText = null;
        try
        {
            await action();
            Invited = Invited.Where(r => r != row).ToList();
            Banned = Banned.Where(r => r != row).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorText = $"{what} failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Close()
    {
        Dispose();
        _close();
    }

    public void Dispose() => Room.PropertyChanged -= OnRoomChanged;
}

/// <summary>A pending join request row in Room settings → Join requests.</summary>
public sealed partial class JoinRequestRowViewModel(ChatUser user, string? reason, bool canAccept, bool canDecline,
    Func<JoinRequestRowViewModel, Task> accept, Func<JoinRequestRowViewModel, Task> decline) : ObservableObject
{
    public ChatUser User => user;
    public string? Reason => reason;
    public bool HasReason => !string.IsNullOrWhiteSpace(reason);
    public bool CanAccept => canAccept;
    public bool CanDecline => canDecline;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand), nameof(DeclineCommand))]
    public partial bool IsBusy { get; internal set; }

    [RelayCommand(CanExecute = nameof(CanRunAccept))]
    private Task AcceptAsync() => accept(this);

    private bool CanRunAccept() => CanAccept && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRunDecline))]
    private Task DeclineAsync() => decline(this);

    private bool CanRunDecline() => CanDecline && !IsBusy;
}

/// <summary>A local room address row in Room settings → Addresses.</summary>
public sealed partial class RoomAliasRowViewModel(string address, bool isMain, bool canMakeMain, Action makeMain, Action remove)
    : ObservableObject
{
    public string Address => address;
    public bool IsMain => isMain;
    public bool CanMakeMain => canMakeMain;

    [RelayCommand]
    private void MakeMain() => makeMain();

    [RelayCommand]
    private void Remove() => remove();
}

/// <summary>A person in a settings list, with one action like Unban.</summary>
/// <param name="detail">A line below the name, like who banned them.</param>
/// <param name="act">Null when the user may not take the action.</param>
public sealed partial class PersonRowViewModel(ChatUser user, string? detail, string actionText, Action<PersonRowViewModel>? act)
    : ObservableObject
{
    public ChatUser User => user;

    public string? Detail => detail;

    public bool HasDetail => detail != null;

    public string ActionText => actionText;

    public bool HasAction => act != null;

    [RelayCommand]
    private void Act() => act?.Invoke(this);
}
