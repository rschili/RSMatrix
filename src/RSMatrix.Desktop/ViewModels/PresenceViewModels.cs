using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Storage;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// The current user's presence in the account header. In <see cref="PresenceMode.Online"/> the user is online
/// while active in the app and idle after <see cref="IdleMinutes"/>; Away and Invisible stay until the user changes them.
/// </summary>
public sealed partial class OwnPresenceViewModel : ObservableObject
{
    private readonly MatrixClient _client;
    private readonly Func<DateTimeOffset> _getNow;
    private readonly Action<string> _reportIssue;
    private readonly Action<string> _showIssueBanner;
    private readonly CancellationToken _lifetime;
    private DateTimeOffset _lastActivity;
    private ChatPresence? _reported;
    private int _differenceCheck;

    public OwnPresenceViewModel(MatrixClient client, Func<DateTimeOffset> getNow, Action<string> reportIssue,
        Action<string> showIssueBanner, CancellationToken lifetime)
    {
        _client = client;
        _getNow = getNow;
        _reportIssue = reportIssue;
        _showIssueBanner = showIssueBanner;
        _lifetime = lifetime;
        _lastActivity = getNow();
        _reported = ChatPresence.From(client.CurrentUser);
        StatusMessage = _reported?.StatusMessage;
    }

    /// <summary>
    /// How long a difference between what we asked for and what others see must last before it shows. Sending a
    /// message while away shows the user online for a moment.
    /// </summary>
    internal TimeSpan DifferenceDelay { get; init; } = TimeSpan.FromSeconds(3);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnlineMode), nameof(IsAwayMode), nameof(IsInvisibleMode))]
    [NotifyPropertyChangedFor(nameof(RequestedState), nameof(IsOnline), nameof(IsAway), nameof(IsOffline), nameof(StateText), nameof(LineText))]
    public partial PresenceMode Mode { get; private set; }

    /// <summary>The user was inactive for <see cref="IdleMinutes"/> in <see cref="PresenceMode.Online"/>; others see them away.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RequestedState), nameof(IsOnline), nameof(IsAway), nameof(IsOffline), nameof(StateText), nameof(LineText))]
    public partial bool IsIdle { get; private set; }

    /// <summary>Minutes without activity before the user shows as idle; 0 never.</summary>
    public int IdleMinutes { get; set; } = PresenceSettings.DefaultIdleMinutes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LineText))]
    public partial string? StatusMessage { get; private set; }

    /// <summary>The text field in the presence menu.</summary>
    [ObservableProperty]
    public partial string StatusDraft { get; set; } = "";

    /// <summary>
    /// Set while others see something else than <see cref="RequestedState"/>, usually because another device of the user is
    /// online.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LineText), nameof(DeviceNote))]
    public partial Presence? OthersSee { get; private set; }

    public Presence RequestedState => Mode switch
    {
        PresenceMode.Away => Presence.Unavailable,
        PresenceMode.Invisible => Presence.Offline,
        _ => IsIdle ? Presence.Unavailable : Presence.Online,
    };

    public bool IsOnline => RequestedState == Presence.Online;

    public bool IsAway => RequestedState == Presence.Unavailable;

    public bool IsOffline => RequestedState == Presence.Offline;

    public string StateText => Mode switch
    {
        PresenceMode.Away => "Away",
        PresenceMode.Invisible => "Invisible",
        _ => IsIdle ? "Idle" : "Online",
    };

    /// <summary>The line below the user's name, like "Online · lunch".</summary>
    public string LineText => OthersSee is { } othersSee
        ? $"{StateText} · others see you {PresenceText.StateName(othersSee)}"
        : StatusMessage is { } status ? $"{StateText} · {status}" : StateText;

    public string? DeviceNote => OthersSee is { } othersSee
        ? $"Another of your devices is {PresenceText.StateName(othersSee)}, so others see you {PresenceText.StateName(othersSee)}."
        : null;

    // For the radio buttons in the presence menu: checking one selects its mode, unchecking does nothing.
    public bool IsOnlineMode
    {
        get => Mode == PresenceMode.Online;
        set
        {
            if (value)
                SetMode(PresenceMode.Online);
        }
    }

    public bool IsAwayMode
    {
        get => Mode == PresenceMode.Away;
        set
        {
            if (value)
                SetMode(PresenceMode.Away);
        }
    }

    public bool IsInvisibleMode
    {
        get => Mode == PresenceMode.Invisible;
        set
        {
            if (value)
                SetMode(PresenceMode.Invisible);
        }
    }

    /// <summary>Applies the stored choice at the start of the session.</summary>
    public void Start(PresenceSettings settings)
    {
        IdleMinutes = settings.IdleMinutes;
        Mode = settings.Mode;
        Send(_showIssueBanner);
    }

    public void SetMode(PresenceMode mode)
    {
        if (mode == Mode)
            return;
        Mode = mode;
        IsIdle = false;
        _lastActivity = _getNow();
        Send(_reportIssue);
    }

    /// <summary>The user did something in the app, like moving the mouse or bringing the window to the front.</summary>
    public void ReportActivity()
    {
        _lastActivity = _getNow();
        if (!IsIdle)
            return;
        IsIdle = false;
        Send(_showIssueBanner);
    }

    /// <summary>Makes the user idle once the idle time has passed. Called regularly.</summary>
    public void CheckIdle()
    {
        if (_client.IsOwnPresenceUnavailable || Mode != PresenceMode.Online || IsIdle || IdleMinutes <= 0 || _getNow() - _lastActivity < TimeSpan.FromMinutes(IdleMinutes))
            return;
        IsIdle = true;
        Send(_showIssueBanner);
    }

    /// <summary>What the server reports for the current user, which is what others see.</summary>
    public void ApplyReported(ChatPresence presence)
    {
        _reported = presence;
        StatusMessage = presence.StatusMessage;
        UpdateOthersSee();
    }

    /// <summary>Fills the text field when the presence menu opens.</summary>
    public void BeginStatusEdit() => StatusDraft = StatusMessage ?? "";

    [RelayCommand]
    private void SaveStatus()
    {
        var status = string.IsNullOrWhiteSpace(StatusDraft) ? null : StatusDraft.Trim();
        StatusDraft = status ?? "";
        if (status == StatusMessage)
            return;
        StatusMessage = status;
        _ = RunAsync(() => _client.SetStatusMessageAsync(status, _lifetime), "Couldn't set your status", _reportIssue);
    }

    [RelayCommand]
    private void ClearStatus()
    {
        StatusDraft = "";
        SaveStatus();
    }

    private void Send(Action<string> onError)
    {
        if (_client.IsOwnPresenceUnavailable)
            return;
        var state = RequestedState;
        UpdateOthersSee();
        _ = RunAsync(() => _client.SetPresenceAsync(state, _lifetime), "Couldn't set your presence", onError);
    }

    private async Task RunAsync(Func<Task> request, string failure, Action<string> onError)
    {
        try
        {
            await request();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            onError($"{failure}: {ex.Message}");
        }
    }

    // Hides the difference right away when it's gone, but shows it only once it lasts.
    private void UpdateOthersSee()
    {
        var check = ++_differenceCheck;
        if (GetDifference() is not { } difference)
        {
            OthersSee = null;
            return;
        }
        if (OthersSee != null)
        {
            OthersSee = difference;
            return;
        }
        _ = ShowDifferenceLaterAsync(check);
    }

    private async Task ShowDifferenceLaterAsync(int check)
    {
        try
        {
            await Task.Delay(DifferenceDelay, _lifetime);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (check == _differenceCheck)
            OthersSee = GetDifference();
    }

    private Presence? GetDifference()
        => _reported is { } reported && reported.State != RequestedState ? reported.State : null;
}

/// <summary>
/// A member in the member list and in user cards, with the actions of both. Follows presence changes while the list is
/// open.
/// </summary>
public sealed partial class MemberViewModel(ChatMember member, Func<DateTimeOffset> getNow, ChatViewModel? chat = null,
    RoomViewModel? room = null) : ObservableObject
{
    private ChatMember _member = member;

    public ChatUser User => _member.User;

    public bool IsInvited => _member.IsInvited;

    public bool IsIgnored => _member.IsIgnored;

    public bool IsMuted => _member.IsMuted;

    public bool ShowMutedBadge => IsMuted && !IsIgnored;

    public bool CanIgnore => chat != null && User.UserId != chat.CurrentUser.UserId;

    public bool CanMute => CanIgnore;

    // In a direct chat, the other person's direct chat is the one already open.
    public bool CanMessage => CanIgnore && !IsIgnored && room is { IsDirect: false };

    public bool CanVerify => CanIgnore && !IsIgnored && !IsVerified && !IsSevereEncryptionNotice;

    public bool HasCardActions => CanMessage || CanVerify;

    // Removing someone from a direct chat ends it; leaving does the same.
    public bool CanKick => _member.CanKick && room is { IsDirect: false };

    public bool CanBan => _member.CanBan && room is { IsDirect: false };

    public bool HasCustomColor => chat?.UserColors.ContainsKey(User.UserId) == true;

    internal void RefreshColor() => OnPropertyChanged(nameof(HasCustomColor));

    [RelayCommand]
    private void SetColor() => chat?.OpenUserColorDialog(User);

    [RelayCommand]
    private void ResetColor() => chat?.SetUserColor(User.UserId, null);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVerified), nameof(ShowVerifiedShield), nameof(EncryptionNotice), nameof(HasEncryptionNotice),
        nameof(ShowEncryptionShield), nameof(IsSevereEncryptionNotice), nameof(EncryptionNoticeMessage), nameof(CanVerify),
        nameof(HasCardActions))]
    public partial ChatUserEncryption? Encryption { get; set; } = member.Encryption ?? chat?.GetUserEncryption(member.User);

    public bool IsVerified => Encryption is { IsVerified: true, Notice: null };

    public bool ShowVerifiedShield => IsVerified && !IsInvited && User.UserId != chat?.CurrentUser.UserId;

    public UserEncryptionNotice? EncryptionNotice => Encryption?.Notice;

    public bool HasEncryptionNotice => EncryptionNotice != null;

    public bool ShowEncryptionShield => ShowVerifiedShield || HasEncryptionNotice;

    public bool IsSevereEncryptionNotice => EncryptionNotice?.Kind == UserEncryptionNoticeKind.VerifiedIdentityChanged;

    public string? EncryptionNoticeMessage => EncryptionNotice?.Message;

    [RelayCommand]
    private void ReviewEncryptionNotice()
    {
        if (EncryptionNotice != null)
            chat?.AskToReviewEncryptionNotice(User, EncryptionNotice);
    }

    public string MuteText => IsMuted ? "Unmute notifications" : "Mute notifications";

    public string IgnoreText => IsIgnored ? "Stop ignoring" : "Ignore…";

    public string KickText => IsInvited ? "Cancel invite…" : "Remove from room…";

    internal void Update(ChatMember member)
    {
        if (_member == member && Presence == member.Presence && Encryption == member.Encryption)
            return;
        _member = member;
        Presence = member.Presence;
        Encryption = member.Encryption ?? chat?.GetUserEncryption(member.User);
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private Task Message() => CanMessage ? chat!.OpenDirectChatAsync(User.UserId) : Task.CompletedTask;

    [RelayCommand]
    private void Verify()
    {
        if (CanVerify)
            chat!.StartUserVerification(User);
    }

    [RelayCommand]
    private void ToggleMute()
    {
        if (chat != null && CanMute)
            _ = chat.SetMutedAsync(User, !IsMuted, error => chat.ReportIssue(error));
    }

    [RelayCommand]
    private void ToggleIgnore()
    {
        if (chat == null)
            return;
        if (IsIgnored)
            _ = chat.SetIgnoredAsync(User, ignore: false, error => chat.ReportIssue(error));
        else
            chat.AskToIgnore(User);
    }

    [RelayCommand]
    private void AskToKick()
    {
        if (room != null && CanKick)
            chat?.AskToKick(room, this);
    }

    [RelayCommand]
    private void AskToBan()
    {
        if (room != null && CanBan)
            chat?.AskToBan(room, this);
    }

    /// <summary>"Admin" and the like, or null for ordinary members.</summary>
    public string? RoleText => _member.Role switch
    {
        RoomRole.Creator => "Creator",
        RoomRole.Admin => "Admin",
        RoomRole.Moderator => "Moderator",
        _ => null,
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPresence), nameof(IsOnline), nameof(IsAway), nameof(IsOffline))]
    [NotifyPropertyChangedFor(nameof(StatusMessage), nameof(HasStatusMessage), nameof(PresenceLine), nameof(CardDetailText))]
    public partial ChatPresence? Presence { get; set; } = member.Presence;

    public bool HasPresence => Presence != null;

    public bool IsOnline => Presence?.State == Models.Presence.Online;

    public bool IsAway => Presence?.State == Models.Presence.Unavailable;

    public bool IsOffline => Presence?.State == Models.Presence.Offline;

    public string? StatusMessage => Presence?.StatusMessage;

    public bool HasStatusMessage => !IsInvited && !IsIgnored && StatusMessage != null;

    /// <summary>Like "Online" or "Offline, last seen yesterday". Null while the server hasn't told.</summary>
    public string? PresenceLine
    {
        get
        {
            if (Presence is not { } presence)
                return null;
            var state = PresenceText.StateName(presence.State);
            var line = char.ToUpperInvariant(state[0]) + state[1..];
            if (presence.State != Models.Presence.Online && PresenceText.LastSeen(presence, getNow()) is { } lastSeen)
                line += $", last seen {lastSeen}";
            return line;
        }
    }

    /// <summary>The line below the name in the user card, like "Admin · Online".</summary>
    public string? CardDetailText
    {
        get
        {
            var parts = new[] { RoleText, IsInvited ? "Invited" : null, IsIgnored ? "Ignored" : null, PresenceLine }.OfType<string>().ToList();
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }
}

internal static class PresenceText
{
    public static string StateName(Presence state) => state switch
    {
        Presence.Unavailable => "away",
        Presence.Offline => "offline",
        _ => "online",
    };

    /// <summary>A rough time like "today" or "last week", or null when unknown.</summary>
    public static string? LastSeen(ChatPresence presence, DateTimeOffset now)
    {
        if (presence.IsCurrentlyActive)
            return "just now";
        if (presence.LastActiveAt is not { } lastActive)
            return null;
        var days = DateOnly.FromDateTime(now.LocalDateTime).DayNumber - DateOnly.FromDateTime(lastActive.LocalDateTime).DayNumber;
        return days switch
        {
            <= 0 => "today",
            1 => "yesterday",
            < 7 => $"{days} days ago",
            < 14 => "last week",
            _ => "a while ago",
        };
    }
}
