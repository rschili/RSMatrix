using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Matrix;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Owns the accounts, sign-in screen and app-wide dialogs.</summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    public const string DefaultWindowTitle = "Matrix";

    private readonly LocalData _localData;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Action<Uri>? _openBrowser;
    private readonly AppSettings _settings;
    private readonly ObservableCollection<AccountEntry> _accounts = [];
    private readonly Action _playNotificationSound = NotificationSound.OncePerSecond(NotificationSound.Play, () => DateTimeOffset.UtcNow);
    private int _nextLogNumber;
    private bool _closing;
    private LoginViewModel? _initialLogin;
    private Task _cancelledLogins = Task.CompletedTask;

    public bool HasAccounts => _accounts.Count > 0;
    public bool AllAccountsDisconnected => HasAccounts && SelectedAccount == null;
    public IReadOnlyList<AccountEntry> Accounts => _accounts;
    internal AccountEntry? SelectedAccount { get; private set; }
    private LoginViewModel? SelectedLogin => SelectedAccount == null ? _initialLogin : SelectedAccount.Attempt;

    internal Func<MatrixLogin, CancellationToken, Task<MatrixClient>>? ConnectLegacy { get; init; }
    internal Func<DateTimeOffset>? GetNow { get; init; }
    internal Troubleshooting Troubleshooting { get; } = new();
    private IEnumerable<ChatViewModel> Chats => _accounts.Select(account => account.Chat).OfType<ChatViewModel>();

    public MainWindowViewModel(LocalData localData, ILoggerFactory loggerFactory, Action<Uri>? openBrowser = null, AppSettings? settings = null)
    {
        _localData = localData;
        _settings = settings ?? localData.LoadSettings();
        _accounts.CollectionChanged += (_, _) => RefreshNavigation();
        _loggerFactory = loggerFactory;
        _openBrowser = openBrowser;
    }

    /// <summary>Whether the main window currently has focus. Tracked from startup so a resumed session doesn't mark rooms read in the background.</summary>
    public bool IsWindowActive
    {
        get;
        set
        {
            field = value;
            Chat?.IsWindowActive = CanSeeConversation;
            if (value)
                ReportActivity();
        }
    } = true;

    internal void ReportActivity()
    {
        foreach (var account in _accounts)
            account.Chat?.Presence.ReportActivity();
    }

    /// <summary>The selected account's chat, if connected.</summary>
    public ChatViewModel? Chat => SelectedAccount?.Chat;

    /// <summary>The account whose settings or confirmation cover the window, independent of the visible chat.</summary>
    [ObservableProperty]
    public partial ChatViewModel? AccountDialogOwner { get; private set; }

    private void UpdateAccountDialogOwner()
    {
        AccountDialogOwner = Chats.FirstOrDefault(chat => chat.AccountSettings != null || chat.AccountQuestion != null || chat.RecoveryKey != null);
    }

    public bool IsWorkspaceVisible => Chat is { SecurityScreen: null };

    public bool IsWorkspaceEnabled => AccountLogin == null && ManageAccounts == null && AccountDialogOwner == null
        && Settings == null && About == null && ForgotPassword == null;

    private bool CanSeeConversation => IsWindowActive && IsWorkspaceEnabled;

    private void OnWindowDialogChanged()
    {
        OnPropertyChanged(nameof(IsWorkspaceEnabled));
        Chat?.IsWindowActive = CanSeeConversation;
    }

    partial void OnAccountDialogOwnerChanged(ChatViewModel? value) => OnWindowDialogChanged();
    partial void OnAccountLoginChanged(LoginViewModel? value) => OnWindowDialogChanged();
    partial void OnManageAccountsChanged(ManageAccountsViewModel? value) => OnWindowDialogChanged();
    partial void OnSettingsChanged(SettingsViewModel? value) => OnWindowDialogChanged();
    partial void OnAboutChanged(AboutViewModel? value) => OnWindowDialogChanged();
    partial void OnForgotPasswordChanged(ForgotPasswordViewModel? value) => OnWindowDialogChanged();

    public string WindowTitle
    {
        get
        {
            var title = Chat?.WindowTitle ?? DefaultWindowTitle;
            return Chats.Any(chat => chat.HasMessagesWhileAway) ? $"* {title}" : title;
        }
    }

    public LoginViewModel? ConnectingLogin => SelectedLogin is { IsAutomatic: true } login ? login : null;
    public LoginViewModel? Login => SelectedLogin is { IsAutomatic: false } login ? login : null;

    private void RefreshLoginScreen()
    {
        OnPropertyChanged(nameof(ConnectingLogin));
        OnPropertyChanged(nameof(Login));
    }

    /// <summary>Sign-in opened from Manage accounts. The underlying chat or startup screen stays in place.</summary>
    [ObservableProperty]
    public partial LoginViewModel? AccountLogin { get; private set; }

    [ObservableProperty]
    public partial ManageAccountsViewModel? ManageAccounts { get; private set; }

    [ObservableProperty]
    public partial SettingsViewModel? Settings { get; private set; }

    [ObservableProperty]
    public partial AboutViewModel? About { get; private set; }

    [ObservableProperty]
    public partial ForgotPasswordViewModel? ForgotPassword { get; private set; }

    public void Start(StartupOptions options)
    {
        try
        {
            foreach (var saved in _localData.LoadOrMigrateAccounts(_settings))
                _accounts.Add(new AccountEntry(saved, SaveSettings));
        }
        catch (Exception ex)
        {
            CreateAttempt(null).ShowError(ex.Message);
            RefreshLoginScreen();
            return;
        }

        var first = options.Accounts.FirstOrDefault() ?? new StartupAccount();
        var requested = new Dictionary<string, StartupAccount>();
        foreach (var startup in options.Accounts)
        {
            if (startup.UserId == null)
                continue;
            var id = LoginViewModel.NormalizeUserId(startup.UserId);
            if (!requested.TryAdd(id, startup))
                continue;
            if (_accounts.All(a => a.UserId != id))
                _accounts.Add(new AccountEntry(new AccountSettings(id), SaveSettings) { IsSaved = false });
        }
        var preferred = first.UserId == null ? _settings.LastUserId : LoginViewModel.NormalizeUserId(first.UserId);
        var connecting = _accounts.Where(a => !a.Settings.StayDisconnected || requested.ContainsKey(a.UserId)).ToList();
        OnPropertyChanged(nameof(HasAccounts));
        if (!HasAccounts)
        {
            StartLogin(null, first, select: true);
            return;
        }
        if (connecting.Count == 0)
        {
            ShowAccount(null);
            OpenManageAccounts();
            return;
        }
        var selected = connecting.FirstOrDefault(a => a.UserId == preferred) ?? connecting[0];

        // Start the others first so even a synchronous failure of the preferred login has a fallback.
        foreach (var account in connecting.Where(a => a != selected))
            StartLogin(account, requested.GetValueOrDefault(account.UserId) ?? new StartupAccount(), select: false);
        StartLogin(selected, first, select: true);
    }

    private void StartLogin(AccountEntry? account, StartupAccount options, bool select)
    {
        // An earlier command-line login may have confirmed this same Matrix ID.
        if (account?.Chat != null)
        {
            if (select)
                SelectAccount(account);
            return;
        }
        if (account?.Settings.StayDisconnected == true)
        {
            account.Settings.StayDisconnected = false;
            SaveAccounts();
        }
        var login = CreateAttempt(account, options.Homeserver);
        login.RecoveryKeyFile = options.RecoveryKeyFile;
        login.IsAutomatic = options.Password != null || account is { IsSaved: true } || (account != null && HasStoredSession(login));
        if (select)
            ShowAccount(account);
        if (login.IsAutomatic)
            _ = ConnectAutomaticallyAsync(login, options.Password);
    }

    private bool HasStoredSession(LoginViewModel login)
    {
        try
        {
            return login.UserId.Length > 0 && MatrixClient.GetStoredSession(_localData.StoreDirectory, login.UserId) != null;
        }
        catch (Exception ex)
        {
            login.ShowError(ex.Message);
            return false;
        }
    }

    private LoginViewModel CreateLogin(AccountEntry? owner, bool additional = false)
    {
        var logs = new AccountLoggerFactory(_loggerFactory, ++_nextLogNumber);
        return new LoginViewModel(_localData, logs, (attempt, client) => OpenSession(owner, attempt, client, logs),
            OpenSettings, OpenAbout, OpenForgotPassword, _openBrowser, connectLegacy: ConnectLegacy)
        {
            Dismiss = additional ? CancelAccountLogin : null,
            IsDialog = additional && Chat is { SecurityScreen: null },
            IsConnected = id => _accounts.Any(a => a.UserId == id && a.Chat != null),
        };
    }

    private LoginViewModel CreateAttempt(AccountEntry? owner, string? homeserver = null)
    {
        var login = CreateLogin(owner);
        login.Prefill(owner?.UserId ?? _settings.LastUserId, homeserver ?? (owner == null ? _settings.LastHomeserver : owner.Settings.Homeserver));
        if (homeserver != null)
            login.Server = homeserver;
        if (owner == null)
            _initialLogin = login;
        else
            owner.Attempt = login;
        return login;
    }

    private async Task ConnectAutomaticallyAsync(LoginViewModel login, string? password)
    {
        if (password != null)
        {
            login.ShowPasswordStep();
            login.Password = password;
            await login.SignInCommand.ExecuteAsync(null);
        }
        else
        {
            await login.ResumeCommand.ExecuteAsync(null);
        }

        login.IsAutomatic = false;
        if (_closing || SelectedLogin != login)
            return;
        if (login.ErrorText != null && FindAvailableAccount() is { } next)
            SelectAccount(next);
        else
            RefreshLoginScreen();
    }

    private void OpenSession(AccountEntry? owner, LoginViewModel login, MatrixClient client, ILoggerFactory logs)
    {
        var additional = login == AccountLogin;
        var currentAttempt = owner == null ? _initialLogin : owner.Attempt;
        if (_closing || (!additional && currentAttempt != login))
        {
            _ = client.DisposeAsync();
            return;
        }

        var account = ConfirmAccount(owner, client.CurrentUser.UserId.Full);
        account.Settings.StayDisconnected = false;
        account.Settings.Homeserver = login.ExplicitServerUrl;
        var chat = CreateChat(account, client, login.RecoveryKeyFile, logs);
        var previous = account.Attempt ?? _initialLogin;
        _initialLogin = null;
        account.Attempt = null;
        if (previous != login && previous?.IsConnecting == true)
            CancelLogin(previous);
        account.Chat = chat;
        RefreshNavigation();
        if (additional || owner == SelectedAccount || account == SelectedAccount)
            SelectAccount(account);
        else
            SaveAccounts();
        if (additional)
            CloseAccountLogin();
        _ = chat.RunAsync();
    }

    // Only the spelling confirmed by the server identifies the SDK store.
    private AccountEntry ConfirmAccount(AccountEntry? owner, string userId)
    {
        var account = _accounts.FirstOrDefault(entry => entry.UserId == userId);
        if (account?.Chat != null)
            throw new InvalidOperationException("This account is already connected.");
        if (account == null)
        {
            account = new AccountEntry(new AccountSettings(userId), SaveSettings);
            if (owner is { IsSaved: false })
                _accounts[_accounts.IndexOf(owner)] = account;
            else
                _accounts.Add(account);
        }
        else if (owner is { IsSaved: false } && owner != account)
        {
            _accounts.Remove(owner);
        }
        if (owner is { IsSaved: true } && owner != account)
            CreateAttempt(owner);
        account.IsSaved = true;
        return account;
    }

    private AccountEntry? FindAvailableAccount() => _accounts.FirstOrDefault(a => a.Chat != null)
        ?? _accounts.FirstOrDefault(a => a.Attempt?.IsConnecting == true);

    // A single list lets the view virtualize rows across account boundaries.
    public ObservableCollection<object> Navigation { get; } = [];

    private void RefreshNavigation()
    {
        if (_closing)
            return;
        var rows = new List<object>();
        for (var i = 0; i < _accounts.Count; i++)
        {
            var account = _accounts[i];
            account.ShowDivider = i > 0;
            rows.Add(account);
            if (account.IsExpanded && account.Chat is { SecurityScreen: null } chat)
                rows.AddRange(chat.SidebarEntries);
        }
        CollectionSync.Apply(Navigation, rows);
    }

    public double? RoomListWidth
    {
        get => _settings.RoomListWidth;
        set
        {
            if (_settings.RoomListWidth == value)
                return;
            _settings.RoomListWidth = value;
            SaveSettings();
        }
    }

    [RelayCommand]
    private void AddAccount() => OpenAccountLogin(null);

    [RelayCommand]
    private void ToggleAccount(AccountEntry account)
    {
        if (account.Chat == null)
            OpenManageAccounts();
        else if (account.Chat.SecurityScreen != null)
            ActivateChat(account.Chat);
        else
        {
            account.IsExpanded = !account.IsExpanded;
            RefreshNavigation();
        }
    }

    internal void OpenEntry(SidebarEntry entry)
    {
        if (!Navigation.Contains(entry))
            return;
        // Choose the destination before activating the account so its previous room stays unread.
        entry.Chat.SelectEntry(entry);
        if (entry.Chat == Chat)
            entry.Chat.RequestComposerFocus();
        else
            ActivateChat(entry.Chat);
    }

    internal void ActivateChat(ChatViewModel chat)
    {
        if (chat != Chat && _accounts.FirstOrDefault(a => a.Chat == chat) is { } account)
            SelectAccount(account);
    }

    private void SelectAccount(AccountEntry account)
    {
        SaveAccounts(account);
        ShowAccount(account);
    }

    private void ShowAccount(AccountEntry? account)
    {
        if (SelectedAccount != account)
            Chat?.SetSelected(false, IsWindowActive);
        SelectedAccount = account;
        OnPropertyChanged(nameof(AllAccountsDisconnected));
        RefreshLoginScreen();
        OnPropertyChanged(nameof(Chat));
        OnPropertyChanged(nameof(IsWorkspaceVisible));
        OnPropertyChanged(nameof(WindowTitle));
        Chat?.SetSelected(true, CanSeeConversation);
        Chat?.RequestComposerFocus();
    }

    private ChatViewModel CreateChat(AccountEntry account, MatrixClient client, string? recoveryKeyFile, ILoggerFactory logs)
    {
        var chat = new ChatViewModel(client, error => OnSessionEnded(account, client, error), getNow: GetNow,
            avatarCache: new AvatarCache(_localData.AvatarCacheDirectory),
            playNotificationSound: _playNotificationSound, openBrowser: _openBrowser,
            recoveryKeyFile: recoveryKeyFile, logger: logs.CreateLogger<ChatViewModel>(), isSelected: false,
            collapsedGroups: account.Settings.CollapsedGroups)
        {
            PlaySound = _settings.PlaySound,
            OpenRoomsAtFirstUnread = _settings.OpenRoomsAtFirstUnread,
            MemberSort = _settings.MemberSort,
            MemberListWidth = _settings.MemberListWidth,
            IsMemberListOpen = _settings.IsMemberListOpen,
            UserColors = _settings.UserColors,
            RoomIdToOpenAtStart = account.Settings.LastRoomId,
            RecordIssue = issue => RecordIssue(account, issue),
        };
        chat.ApplyMessageFilters(_settings.Filters);
        chat.Presence.Start(_settings.Presence with { Mode = account.Settings.PresenceMode });
        chat.PropertyChanged += OnChatPropertyChanged;
        return chat;
    }

    private void SaveAccounts(AccountEntry? selected = null)
    {
        if (selected is { IsSaved: true })
        {
            _settings.LastUserId = selected.UserId;
            _settings.LastHomeserver = null;
        }
        OnPropertyChanged(nameof(HasAccounts));
        _settings.Accounts = _accounts.Where(account => account.IsSaved).Select(account => account.Settings).ToList();
        SaveSettings();
    }

    private void DetachChat(AccountEntry account, ChatViewModel chat)
    {
        chat.PropertyChanged -= OnChatPropertyChanged;
        account.Chat = null;
        RefreshNavigation();
        if (account == SelectedAccount)
        {
            OnPropertyChanged(nameof(Chat));
            OnPropertyChanged(nameof(IsWorkspaceVisible));
        }
        if (account == SelectedAccount || chat.HasMessagesWhileAway)
            OnPropertyChanged(nameof(WindowTitle));
        if (AccountDialogOwner == chat)
            UpdateAccountDialogOwner();
    }

    public Task CloseAsync()
    {
        _closing = true;
        var pending = _accounts.Select(a => a.Disconnecting).OfType<Task>().ToList();
        pending.Add(_cancelledLogins);
        foreach (var attempt in _accounts.Select(a => a.Attempt).Append(_initialLogin).Append(AccountLogin).OfType<LoginViewModel>())
            pending.Add(attempt.CancelAndWaitAsync());
        foreach (var account in _accounts)
        {
            if (account.Chat is not { } chat)
                continue;
            DetachChat(account, chat);
            pending.Add(chat.DisposeAsync().AsTask());
        }
        return Task.WhenAll(pending);
    }

    [RelayCommand]
    private void OpenManageAccounts()
    {
        ManageAccounts ??= new ManageAccountsViewModel(Accounts, SelectAccount, () => OpenAccountLogin(null), RecoverAccount, () =>
        {
            ManageAccounts = null;
            Login?.RequestInputFocus();
            Chat?.RequestComposerFocus();
        });
    }

    [RelayCommand]
    private async Task DisconnectAccountAsync(AccountEntry account)
    {
        var chat = account.Chat;
        if ((chat == null && !account.HasFailedLogin) || chat?.SecurityScreen is { CanSignOut: false })
            return;
        account.Settings.StayDisconnected = true;
        account.Attempt = null;
        if (chat != null)
            DetachChat(account, chat);
        if (SelectedAccount == account)
            SelectAfterDisconnect(account);
        else
            SaveAccounts();

        if (chat == null)
            return;
        // Wait for the old client to release the session store before offering Connect.
        account.Disconnecting = chat.DisposeAsync().AsTask();
        try
        {
            await account.Disconnecting;
        }
        finally
        {
            account.Disconnecting = null;
        }
    }

    private void RecoverAccount(AccountEntry account)
    {
        if (account.Chat != null || account.Disconnecting != null)
            return;
        var attempt = account.Attempt;
        if (attempt?.IsConnecting == true)
        {
            attempt.CancelCommand.Execute(null);
            return;
        }
        if (!account.Settings.StayDisconnected && attempt?.CanRetryResume != true)
        {
            OpenAccountLogin(account);
            return;
        }

        if (Chat == null)
            ManageAccounts = null;
        StartLogin(account, new StartupAccount(RecoveryKeyFile: attempt?.RecoveryKeyFile), select: Chat == null);
    }

    private void OpenAccountLogin(AccountEntry? account)
    {
        var login = CreateLogin(null, additional: true);
        if (account != null)
        {
            login.Prefill(account.UserId, account.Settings.Homeserver);
            if (account.Attempt?.IsPasswordStep == true)
                login.ShowPasswordStep();
        }
        AccountLogin = login;
        ManageAccounts = null;
    }

    private void CancelLogin(LoginViewModel login)
    {
        var pending = login.CancelAndWaitAsync();
        _cancelledLogins = Task.WhenAll(_cancelledLogins, pending);
    }

    private void CancelAccountLogin()
    {
        if (AccountLogin is { IsConnecting: true } login)
            CancelLogin(login);
        CloseAccountLogin();
    }

    private void CloseAccountLogin()
    {
        AccountLogin = null;
        Login?.RequestInputFocus();
        Chat?.RequestComposerFocus();
    }

    private void RecordIssue(AccountEntry account, Models.ClientIssue issue)
    {
        var report = Troubleshooting.Record(account.UserId, issue);
        if (!_settings.ShowIssueWarnings || account.Chat is not { } chat || Chats.Any(c => c.Question?.Report != null))
            return;

        var skippedEvent = issue.Kind == Models.ClientIssueKind.MalformedEvent;
        chat.ShowIssueWarning(new QuestionViewModel(
            skippedEvent ? "RSMatrix skipped an unreadable event" : "RSMatrix couldn't read a sync response",
            skippedEvent ? "A message or room update may be missing. You can keep using chat."
                : "New messages and room updates may be delayed. RSMatrix retries up to three times.",
            [
                QuestionChoice.Cancel("Dismiss"),
                new("Turn off warnings", TurnOffWarningsAsync, RequiresClick: true),
            ])
        {
            AccountId = account.UserId,
            Report = report,
        });

        Task TurnOffWarningsAsync()
        {
            SetIssueWarnings(false);
            try
            {
                SaveSettings();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                chat.ReportIssue($"Couldn't save warning settings: {ex.Message}");
            }
            return Task.CompletedTask;
        }
    }

    private void SetIssueWarnings(bool enabled)
    {
        _settings.ShowIssueWarnings = enabled;
        if (!enabled)
            foreach (var chat in Chats)
                chat.ClearIssueWarning();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var settings = _settings;
        Settings ??= new SettingsViewModel(settings.Appearance, settings.Presence.IdleMinutes, settings.PlaySound,
            settings.OpenRoomsAtFirstUnread, Appearance.GetFontFamilies(), CloseSettings, settings.Filters)
        {
            Troubleshooting = Troubleshooting,
            ShowIssueWarnings = settings.ShowIssueWarnings,
            LogDirectory = Path.GetFullPath(_localData.LogDirectory),
            DebugLogging = settings.DebugLogging,
            DebugLoggingStartsRemaining = settings.DebugLoggingStartsRemaining,
            Verbose = _localData.Verbose,
        };
    }

    [RelayCommand]
    private void OpenAbout() => About ??= new AboutViewModel(() =>
    {
        About = null;
        Login?.RequestInputFocus();
        Chat?.RequestComposerFocus();
    });

    private void OpenForgotPassword(string? initialServer)
    {
        if (ForgotPassword != null)
            return;
        var login = AccountLogin ?? Login;
        ForgotPasswordViewModel? dialog = null;
        dialog = new ForgotPasswordViewModel(
            initialServer,
            (server, email, ct) => MatrixClient.StartPasswordResetAsync(server, email, _loggerFactory.CreateLogger<MatrixClient>(), ct),
            () => login?.OnPasswordReset(),
            () =>
            {
                if (ForgotPassword == dialog)
                {
                    ForgotPassword = null;
                    login?.RequestInputFocus();
                }
            });
        ForgotPassword = dialog;
    }

    private void CloseSettings(SettingsDialogResult? result)
    {
        if (result == null)
        {
            Settings = null;
            Login?.RequestInputFocus();
            Chat?.RequestComposerFocus();
            return;
        }
        var settings = _settings;
        settings.Appearance = result.Appearance;
        settings.Presence = settings.Presence with { IdleMinutes = result.IdleMinutes };
        settings.PlaySound = result.PlaySound;
        settings.DebugLogging = result.DebugLogging;
        SetIssueWarnings(result.ShowIssueWarnings);
        settings.OpenRoomsAtFirstUnread = result.OpenRoomsAtFirstUnread;
        if (result.Filters != null)
            settings.Filters = result.Filters;
        SaveSettings();
        Settings = null;
        Appearance.Apply(Application.Current!, result.Appearance);
        foreach (var chat in Chats)
        {
            chat.Presence.IdleMinutes = result.IdleMinutes;
            chat.PlaySound = result.PlaySound;
            chat.OpenRoomsAtFirstUnread = result.OpenRoomsAtFirstUnread;
            if (result.Filters != null)
                chat.ApplyMessageFilters(result.Filters);
        }
        Login?.RequestInputFocus();
        Chat?.RequestComposerFocus();
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ChatViewModel chat)
            return;
        switch (e.PropertyName)
        {
            case nameof(ChatViewModel.AccountSettings):
            case nameof(ChatViewModel.AccountQuestion):
            case nameof(ChatViewModel.RecoveryKey):
                UpdateAccountDialogOwner();
                return;
            case nameof(ChatViewModel.HasMessagesWhileAway):
            case nameof(ChatViewModel.WindowTitle) when chat == Chat:
                OnPropertyChanged(nameof(WindowTitle));
                return;
            case nameof(ChatViewModel.UserColors) when _settings.UserColors != chat.UserColors:
                _settings.UserColors = chat.UserColors;
                foreach (var other in Chats)
                    other.UserColors = chat.UserColors;
                break;
            case nameof(ChatViewModel.IsMemberListOpen) when _settings.IsMemberListOpen != chat.IsMemberListOpen:
                _settings.IsMemberListOpen = chat.IsMemberListOpen;
                foreach (var other in Chats)
                    other.IsMemberListOpen = chat.IsMemberListOpen;
                break;
            case nameof(ChatViewModel.MemberSort) when _settings.MemberSort != chat.MemberSort:
                _settings.MemberSort = chat.MemberSort;
                foreach (var other in Chats)
                    other.MemberSort = chat.MemberSort;
                break;
            case nameof(ChatViewModel.MemberListWidth) when _settings.MemberListWidth != chat.MemberListWidth:
                _settings.MemberListWidth = chat.MemberListWidth;
                foreach (var other in Chats)
                    other.MemberListWidth = chat.MemberListWidth;
                break;
            case nameof(ChatViewModel.SecurityScreen):
                if (chat == Chat)
                    OnPropertyChanged(nameof(IsWorkspaceVisible));
                RefreshNavigation();
                return;
            case nameof(ChatViewModel.SidebarEntries):
                RefreshNavigation();
                return;
            default:
                return;
        }
        SaveSettings();
    }

    private void SaveSettings() => _localData.SaveSettings(_settings);

    /// <summary>Shows an error that nothing else caught, in the chat's banner or on the sign-in screen.</summary>
    public void ShowUnexpectedError(Exception exception)
    {
        var message = $"Something went wrong: {exception.Message}";
        if (Chat != null)
            Chat.ReportIssue(message);
        else
            Login?.ShowError(message);
    }

    private void OnSessionEnded(AccountEntry account, MatrixClient client, string? error)
    {
        if (account.Chat is not { } chat || chat.Client != client)
            return;
        DetachChat(account, chat);
        if (error == null)
            _accounts.Remove(account);
        else
            CreateAttempt(account).ShowError(error);
        if (SelectedAccount != account)
        {
            if (error == null)
                SaveAccounts();
            return;
        }

        ManageAccounts = null;
        SelectAfterDisconnect(account);
    }

    private void SelectAfterDisconnect(AccountEntry account)
    {
        if (FindAvailableAccount() is { } available)
        {
            SelectAccount(available);
            return;
        }
        var next = account.Attempt != null ? account : _accounts.FirstOrDefault(a => a.Attempt != null);
        _settings.LastUserId = next?.UserId ?? account.UserId;
        _settings.LastHomeserver = HasAccounts ? null : account.Settings.Homeserver;
        SaveAccounts();
        if (!HasAccounts)
            CreateAttempt(null);
        ShowAccount(next);
        if (AllAccountsDisconnected)
            OpenManageAccounts();
    }
}
