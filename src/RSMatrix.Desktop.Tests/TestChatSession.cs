using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.Tests;

/// <summary>
/// A session without a server for view model tests. Actions succeed and change nothing, queries find nothing. Tests
/// override what they look at. Events come from the tests through <see cref="ViewModels.ChatViewModel.Apply"/>.
/// </summary>
internal class TestChatSession : IChatSession
{
    public virtual ChatUser CurrentUser { get; protected set; } = new("@me:example.org", "Me");
    public virtual ChatPresence? CurrentUserPresence => null;
    public string ServerName => "example.org";
    public virtual ChatServer? Server => null;
    public virtual bool ManagesAccountInBrowser => false;
    public virtual Uri? GetAccountManagementUrl(ChatAccountManagementAction? action = null, string? deviceId = null) => null;
    public virtual long? MaxUploadSize => null;
    public virtual DeviceSecurity Security => DeviceSecurity.Verified;
    public virtual ChatKeyBackupState KeyBackupState => ChatKeyBackupState.None;
    public virtual ChatUserEncryption? GetUserEncryption(string userId) => null;
    public virtual Task AcceptUserEncryptionChangeAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual IReadOnlyList<ChatUser> IgnoredUsers => [];

    public virtual IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public virtual Task<string> SendTextAsync(string roomId, string text, IReadOnlyList<TextMention> mentions, string? replyToEventId,
        string? threadRootId, string transactionId, CancellationToken cancellationToken) => Task.FromResult($"$sent-{Guid.NewGuid():N}");
    public virtual Task<string> SendFileAsync(string roomId, OutgoingFile file, string? replyToEventId, string? threadRootId,
        string transactionId, CancellationToken cancellationToken) => Task.FromResult($"$sent-{Guid.NewGuid():N}");
    public virtual Task EditMessageAsync(string roomId, string eventId, string text, IReadOnlyList<TextMention> mentions,
        CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task DeleteMessageAsync(string roomId, string eventId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task PinMessageAsync(string roomId, string eventId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task UnpinMessageAsync(string roomId, string eventId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SendReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task RemoveReactionAsync(string roomId, string targetEventId, string key, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public virtual Task<HistoryPage> LoadHistoryAsync(string roomId, string? beforeEventId, int limit, CancellationToken cancellationToken)
        => Task.FromResult(new HistoryPage([], HasMore: false));
    public virtual Task<IReadOnlyList<ChatMessage>> LoadMessagesAroundAsync(string roomId, string eventId, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatMessage>>([]);
    public virtual Task<HistoryPage> LoadNewerHistoryAsync(string roomId, string afterEventId, int limit, CancellationToken cancellationToken)
        => Task.FromResult(new HistoryPage([], HasMore: false));
    public virtual Task<ChatSearchPage> SearchMessagesAsync(string roomId, string searchTerm, CancellationToken cancellationToken)
        => Task.FromResult(new ChatSearchPage([], [], 0, null));
    public virtual Task<ChatMessage?> GetMessageAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => Task.FromResult<ChatMessage?>(null);
    public virtual Task<string> GetMessageSourceAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => Task.FromResult("{}");
    public virtual ChatMessage? GetLatestMessage(string roomId) => null;
    public virtual Task<IReadOnlyList<ChatReaction>?> GetReactionsAsync(string roomId, string eventId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatReaction>?>(null);
    public virtual Task<string?> GetFirstUnreadEventIdAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);
    public virtual Task MarkAsReadAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<ChatDevice>> GetDevicesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatDevice>>([]);
    public virtual Task RenameDeviceAsync(string deviceId, string name, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SignOutDeviceAsync(string deviceId, string password, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task MarkAsReadUpToAsync(string roomId, string eventId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<ChatThreadsPage> GetThreadsAsync(string roomId, bool participatedOnly, int limit, CancellationToken cancellationToken)
        => Task.FromResult(new ChatThreadsPage([], HasMore: false, NextPage: null));
    public virtual Task MarkThreadAsReadAsync(string roomId, string threadRootId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetTypingAsync(string roomId, bool isTyping, CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual Task<IReadOnlyList<ChatMember>> GetMembersAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatMember>>([]);
    public virtual Task<IReadOnlyList<ChatBan>> GetBannedUsersAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatBan>>([]);
    public virtual Task<IReadOnlyList<ChatJoinRequest>> GetJoinRequestsAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatJoinRequest>>([]);
    public virtual Task KickAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task BanAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task UnbanAsync(string roomId, string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task IgnoreUserAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task UnignoreUserAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual bool CanBlockInvites => true;
    public virtual bool InvitesBlocked { get; set; }
    public virtual Task SetInvitesBlockedAsync(bool blocked, CancellationToken cancellationToken)
    {
        InvitesBlocked = blocked;
        return Task.CompletedTask;
    }

    public virtual Task<byte[]?> DownloadMediaAsync(string mxcUri, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
    public virtual Task DownloadMediaAsync(string mxcUri, Stream destination, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<byte[]?> DownloadThumbnailAsync(string mxcUri, int width, int height, bool crop, CancellationToken cancellationToken)
        => Task.FromResult<byte[]?>(null);

    public virtual Task SetPresenceAsync(PresenceState state, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetStatusMessageAsync(string? statusMessage, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetDisplayNameAsync(string name, CancellationToken cancellationToken)
    {
        CurrentUser = CurrentUser with { DisplayName = name };
        return Task.CompletedTask;
    }
    public virtual Task SetAvatarAsync(EncodedImage picture, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task RemoveAvatarAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual bool CanChangePassword => true;
    public virtual Task ChangePasswordAsync(string currentPassword, string newPassword, bool signOutOtherDevices, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual bool CanChangeContactAddresses => true;
    public virtual Task<IReadOnlyList<ChatContactAddress>> GetContactAddressesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ChatContactAddress>>([]);
    public virtual Task<IEmailVerification> StartAddEmailAsync(string email, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    public virtual Task RemoveContactAddressAsync(ChatContactAddress contact, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task DeactivateAccountAsync(string currentPassword, bool erase, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task<ChatServerSupport?> GetServerSupportAsync(CancellationToken cancellationToken)
        => Task.FromResult<ChatServerSupport?>(null);

    public virtual bool HasRecoveryKey => true;
    public virtual Task<string> SetUpEncryptionAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task VerifyWithRecoveryKeyAsync(string recoveryKey, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> ResetEncryptionAsync(string password, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<IEncryptionReset> StartEncryptionResetAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> CreateRecoveryKeyAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<IEmojiVerification> VerifyFromOtherDeviceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<IEmojiVerification> VerifyUserAsync(string userId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public virtual ChatRoomLink? ReadRoomLink(string link) => null;
    public virtual IReadOnlyList<ChatKnockedRoom> KnockedRooms => [];
    public virtual Task<ChatRoomPreview> GetRoomPreviewAsync(string roomIdAliasOrLink, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    public virtual Task KnockRoomAsync(string roomIdAliasOrLink, string? reason, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task WithdrawKnockAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<ChatRoomDirectoryPage> BrowseRoomDirectoryAsync(string? searchTerm, string? server, ChatRoomDirectoryKind kind, int limit,
        CancellationToken cancellationToken)
        => Task.FromResult(new ChatRoomDirectoryPage([], TotalEstimate: 0, HasMore: false, NextPage: null));
    public virtual Task<ChatSpaceDirectoryPage> BrowseSpaceAsync(string spaceId, int? maxDepth, bool suggestedOnly, int limit,
        CancellationToken cancellationToken)
        => Task.FromResult(new ChatSpaceDirectoryPage([], HasMore: false, NextPage: null));
    public virtual Task<string> CreateSpaceAsync(CreateSpaceRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task AddSpaceChildAsync(string spaceId, string childRoomId, bool suggested, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task RemoveSpaceChildAsync(string spaceId, string childRoomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<string> JoinRoomAsync(string roomIdAliasOrLink, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task<string> JoinReplacementRoomAsync(string roomId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual string? DefaultRoomVersion => null;
    public virtual string ServerDomain => "example.org";
    public virtual Task<string> CreateRoomAsync(CreateRoomRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task SetRoomNameAsync(string roomId, string? name, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetRoomTopicAsync(string roomId, string? topic, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetRoomAvatarAsync(string roomId, EncodedImage picture, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task RemoveRoomAvatarAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<IReadOnlyList<string>> GetRoomLocalAliasesAsync(string roomId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<string>>([]);
    public virtual Task<string> AddRoomAliasAsync(string roomId, string localpart, CancellationToken cancellationToken)
        => Task.FromResult($"#{localpart}:{ServerDomain}");
    public virtual Task RemoveRoomAliasAsync(string roomId, string alias, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetRoomCanonicalAliasAsync(string roomId, string? alias, IReadOnlyList<string> altAliases, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task<bool> IsRoomListedInDirectoryAsync(string roomId, CancellationToken cancellationToken) => Task.FromResult(false);
    public virtual Task SetRoomListedInDirectoryAsync(string roomId, bool listed, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<string> UpgradeRoomAsync(string roomId, string newVersion, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    public virtual Task EnableEncryptionAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task<string> OpenDirectChatAsync(string userId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public virtual Task LeaveRoomAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetFavouriteAsync(string roomId, bool isFavourite, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual ChatNotificationSettings NotificationSettings { get; set; } = new(Enabled: true, BotMessagesNotify: false);
    public virtual IReadOnlyList<ChatUser> MutedUsers => [];
    public virtual Task SetNotificationsEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        NotificationSettings = NotificationSettings with { Enabled = enabled };
        return Task.CompletedTask;
    }
    public virtual Task SetBotMessagesNotifyAsync(bool notify, CancellationToken cancellationToken)
    {
        NotificationSettings = NotificationSettings with { BotMessagesNotify = notify };
        return Task.CompletedTask;
    }
    public virtual Task MuteUserAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task UnmuteUserAsync(string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SetNotificationModeAsync(string roomId, ChatNotificationMode mode, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task SetHistoryVisibilityAsync(string roomId, ChatHistoryVisibility visibility, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task SetJoinRuleAsync(string roomId, ChatJoinRule joinRule, IReadOnlyList<string>? allowedRoomIds,
        CancellationToken cancellationToken)
        => SetJoinRuleAsync(roomId, joinRule, cancellationToken);
    public virtual Task SetJoinRuleAsync(string roomId, ChatJoinRule joinRule, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual ChatPowerLevels GetPowerLevels(string roomId) => new();
    public virtual Task SetPowerLevelsAsync(string roomId, ChatPowerLevels powerLevels, CancellationToken cancellationToken)
        => Task.CompletedTask;
    public virtual Task InviteAsync(string roomId, string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task AcceptInviteAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task DeclineInviteAsync(string roomId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task AcceptJoinRequestAsync(string roomId, string userId, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task DeclineJoinRequestAsync(string roomId, string userId, string? reason, CancellationToken cancellationToken) => Task.CompletedTask;
    public virtual Task SignOutAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
