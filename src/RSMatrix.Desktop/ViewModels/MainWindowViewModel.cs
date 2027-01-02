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
    private readonly Action _playNotificationSound;
    private SoundOption? _customSound;
    private SoundOption SelectedSound => SoundOption.Resolve(_settings.NotificationSoundId, _customSound);
    private int _nextLogNumber;
    private bool _closing;
    private LoginViewModel? _initialLogin;
    private Task _cancelledLogins = Task.CompletedTask;

    public bool HasAccounts => _accounts.Count > 0;
    public bool AllAccountsDisconnected => HasAccounts && !Chats.Any() && StartupLogin == null;
    public IReadOnlyList<AccountEntry> Accounts => _accounts;
    private string? _restoreUserId;
    private LoginViewModel? StartupLogin => Chats.Any() ? null : _initialLogin
        ?? _accounts.FirstOrDefault(a => a.Attempt is { IsAutomatic: true })?.Attempt
        ?? _accounts.FirstOrDefault(a => a.UserId == _restoreUserId)?.Attempt
        ?? _accounts.FirstOrDefault(a => a.Attempt != null)?.Attempt;

    internal Func<MatrixLogin, CancellationToken, Task<MatrixClient>>? ConnectLegacy { get; init; }
    internal Func<DateTimeOffset>? GetNow { get; init; }
    internal Troubleshooting Troubleshooting { get; } = new();
    private IEnumerable<ChatViewModel> Chats => _accounts.Select(account => account.Chat).OfType<ChatViewModel>();

    public MainWindowViewModel(LocalData localData, ILoggerFactory loggerFactory, Action<Uri>? openBrowser = null, AppSettings? settings = null)
    {
        _localData = localData;
        _settings = settings ?? localData.LoadSettings();
        if (CustomSound.Load(localData.Directory) is { } audio)
            _customSound = new SoundOption(audio);
        _playNotificationSound = NotificationSound.OncePerSecond(() => _ = NotificationSound.PlayAsync(SelectedSound), () => DateTimeOffset.UtcNow);
        _accounts.CollectionChanged += (_, _) =>
        {
            Dialogs.HasMultipleAccounts = Accounts.Count > 1;
            RefreshNavigation();
        };
        _loggerFactory = loggerFactory;
        _openBrowser = openBrowser;
        Dialogs.VisibilityChanged += OnWindowDialogChanged;
        RoomNavigation.SelectionChanged += OnSelectionChanged;
        RoomNavigation.DetachedPanePropertyChanged += OnPanePropertyChanged;
        RoomNavigation.SeparateChatWindows = _settings.SeparateChatWindows;
    }

    /// <summary>Whether the main window currently has focus. Tracked from startup so a resumed session doesn't mark rooms read in the background.</summary>
    public bool IsWindowActive
    {
        get;
        set
        {
            field = value;
            Dialogs.CanShowIncoming = value && !HasWindowDialog;
            Chat?.MainPane.IsWindowActive = CanSeeConversation;
            if (value)
            {
                HasAlertsWhileAway = false;
                ReportActivity();
            }
        }
    } = true;

    internal void ReportActivity()
    {
        foreach (var account in _accounts)
            account.Chat?.Presence.ReportActivity();
    }

    public WorkspaceDialogs Dialogs { get; } = new();
    internal WorkspaceNavigation RoomNavigation { get; } = new();
    public ChatViewModel? Chat => RoomNavigation.SelectedConversation?.Chat;
    public bool SeparateChatWindows => RoomNavigation.SeparateChatWindows;
    public ConversationPaneViewModel? ChatContent => SeparateChatWindows ? null : (Chat ?? (Accounts.Count == 1 ? Accounts[0].Chat : null))?.MainPane;

    [ObservableProperty]
    public partial DeviceSecurityViewModel? SecurityScreen { get; private set; }

    public bool IsWorkspaceVisible => Chats.Any(chat => chat.SecurityScreen == null) || Chats.Skip(1).Any();

    private bool HasWindowDialog => AccountLogin != null || ManageAccounts != null || SecurityScreen != null
        || Settings != null || About != null || ForgotPassword != null;
    public bool IsWorkspaceEnabled => !HasWindowDialog && !Dialogs.IsOpen;

    private bool CanSeeConversation => IsWindowActive && IsWorkspaceEnabled;

    private void OnWindowDialogChanged()
    {
        if (_closing)
            return;
        Dialogs.CanShowIncoming = IsWindowActive && !HasWindowDialog;
        OnPropertyChanged(nameof(IsWorkspaceEnabled));
        Chat?.MainPane.IsWindowActive = CanSeeConversation;
    }

    partial void OnSecurityScreenChanged(DeviceSecurityViewModel? value) => OnWindowDialogChanged();
    partial void OnAccountLoginChanged(LoginViewModel? value) => OnWindowDialogChanged();
    partial void OnManageAccountsChanged(ManageAccountsViewModel? value) => OnWindowDialogChanged();
    partial void OnSettingsChanged(SettingsViewModel? value) => OnWindowDialogChanged();
    partial void OnAboutChanged(AboutViewModel? value) => OnWindowDialogChanged();
    partial void OnForgotPasswordChanged(ForgotPasswordViewModel? value) => OnWindowDialogChanged();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private partial bool HasAlertsWhileAway { get; set; }

    private void OnAlert(RoomViewModel? room)
    {
        if (_settings.PlaySound)
            _playNotificationSound();

        if (room != null && room.Pane == null && SeparateChatWindows && _settings.OpenWindowOnNotification &&
            !_closing && IsWorkspaceEnabled && room.Chat.SecurityScreen == null)
            RoomNavigation.Detach(room, activate: _settings.FocusWindowOnNotification);

        if (room?.DetachedPane is { } pane)
            pane.HasAlertsWhileAway = !pane.IsWindowActive;
        else if (!IsWindowActive)
            HasAlertsWhileAway = true;
    }

    public string WindowTitle
    {
        get
        {
            var title = Chat?.WindowTitle ?? DefaultWindowTitle;
            return HasAlertsWhileAway ? $"* {title}" : title;
        }
    }

    public LoginViewModel? ConnectingLogin => StartupLogin is { IsAutomatic: true } login ? login : null;
    public LoginViewModel? Login => StartupLogin is { IsAutomatic: false } login ? login : null;

    private void RefreshLoginScreen()
    {
        OnPropertyChanged(nameof(AllAccountsDisconnected));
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
        _restoreUserId = first.UserId == null ? _settings.LastUserId : LoginViewModel.NormalizeUserId(first.UserId);
        var connecting = _accounts.Where(a => !a.Settings.StayDisconnected || requested.ContainsKey(a.UserId)).ToList();
        OnPropertyChanged(nameof(HasAccounts));
        if (!HasAccounts)
        {
            StartLogin(null, first);
            return;
        }
        if (connecting.Count == 0)
        {
            RefreshLoginScreen();
            OpenManageAccounts();
            return;
        }
        var firstLogin = connecting.FirstOrDefault(a => a.UserId == _restoreUserId) ?? connecting[0];
        foreach (var account in connecting.Where(a => a != firstLogin))
            StartLogin(account, requested.GetValueOrDefault(account.UserId) ?? new StartupAccount());
        StartLogin(firstLogin, first);
    }

    private void StartLogin(AccountEntry? account, StartupAccount options)
    {
        // An earlier command-line login may have confirmed this same Matrix ID.
        if (account?.Chat != null)
            return;
        if (account?.Settings.StayDisconnected == true)
        {
            account.Settings.StayDisconnected = false;
            SaveAccounts();
        }
        var login = CreateAttempt(account, options.Homeserver);
        login.RecoveryKeyFile = options.RecoveryKeyFile;
        login.IsAutomatic = options.Password != null || account is { IsSaved: true } || (account != null && HasStoredSession(login));
        RefreshLoginScreen();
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
            IsDialog = additional && IsWorkspaceVisible,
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
        if (!_closing)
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
        if (Accounts.Count == 1 || _settings.LastUserId == null)
        {
            _settings.LastUserId = account.UserId;
            _settings.LastHomeserver = null;
        }
        SaveAccounts();
        RefreshWorkspace();
        if (additional && chat.SecurityScreen != null)
            ShowSecurity(chat);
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

    // A single list lets the view virtualize rows across account boundaries.
    public ObservableCollection<object> Navigation { get; } = [];

    private void RefreshNavigation()
    {
        if (_closing)
            return;
        var rows = new List<object>();
        foreach (var account in _accounts)
        {
            rows.Add(account);
            var entries = account.IsExpanded && account.Chat is { SecurityScreen: null } chat ? chat.SidebarEntries : [];
            account.HasVisibleRows = entries.Count > 0;
            rows.AddRange(entries);
        }
        CollectionSync.Apply(Navigation, rows);
    }

    private double? _draggedNameWidth;

    public double ClassicNameWidth
    {
        get => _draggedNameWidth ?? _settings.ClassicNameWidth ?? Math.Round(120 * _settings.Appearance.FontSize / AppearanceSettings.DefaultFontSize);
        internal set => SetProperty(ref _draggedNameWidth, Math.Clamp(value, AppSettings.MinClassicNameWidth, AppSettings.MaxClassicNameWidth));
    }

    internal void SaveClassicNameWidth()
    {
        if (_draggedNameWidth is not { } width)
            return;
        _draggedNameWidth = null;
        _settings.ClassicNameWidth = width;
        SaveSettings();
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
            ShowSecurity(account.Chat);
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
        entry.Chat.SelectEntry(entry);
    }

    internal ConversationPaneViewModel? OpenInNewWindow(RoomViewModel room)
    {
        if (_closing || !IsWorkspaceEnabled || room.Chat.SecurityScreen != null || !Chats.Contains(room.Chat) ||
            room.Chat.FindRoom(room.RoomId) != room)
            return null;

        // Hand off focus before selecting a fallback room so it doesn't send a read receipt.
        IsWindowActive = false;
        return RoomNavigation.Detach(room);
    }

    private void OnSelectionChanged(ConversationViewModel? previous)
    {
        if (_closing)
            return;
        if (previous != null && previous.Chat != Chat)
        {
            previous.Chat.MainPane.IsWindowActive = false;
            _accounts.FirstOrDefault(a => a.Chat == previous.Chat)?.Settings.LastRoomId = null;
        }
        if (RoomNavigation.SelectedConversation is { } current)
        {
            var account = _accounts.First(a => a.Chat == current.Chat);
            _settings.LastUserId = account.UserId;
            _settings.LastHomeserver = null;
            account.Settings.LastRoomId = current.Room.RoomId;
            current.Chat.MainPane.IsWindowActive = CanSeeConversation;
        }
        SaveSettings();
        OnPropertyChanged(nameof(Chat));
        OnPropertyChanged(nameof(ChatContent));
        OnPropertyChanged(nameof(WindowTitle));
        Chat?.MainPane.RequestComposerFocus();
    }

    private void RefreshWorkspace()
    {
        RefreshLoginScreen();
        RefreshNavigation();
        OnPropertyChanged(nameof(IsWorkspaceVisible));
        OnPropertyChanged(nameof(ChatContent));
        OnPropertyChanged(nameof(WindowTitle));
        if (SecurityScreen != null && !Chats.Any(chat => chat.SecurityScreen == SecurityScreen))
            SecurityScreen = null;
        if (!IsWorkspaceVisible && Chats.FirstOrDefault() is { } only)
            ShowSecurity(only);
        if (SecurityScreen is { } screen)
            ConfigureSecurity(screen);
    }

    internal void ShowSecurity(ChatViewModel chat)
    {
        if (chat.SecurityScreen is not { } screen || SecurityScreen != null || !Chats.Contains(chat))
            return;
        ConfigureSecurity(screen);
        SecurityScreen = screen;
        if (screen is { IsSettingUp: true, IsBusy: false, ErrorText: null })
            screen.SetUpCommand.Execute(null);
    }

    private void ConfigureSecurity(DeviceSecurityViewModel screen)
    {
        screen.IsDialog = IsWorkspaceVisible;
        screen.Dismiss = screen.IsDialog ? () =>
        {
            if (SecurityScreen != screen || !screen.CanSignOut)
                return;
            if (Chat?.SecurityScreen == screen)
                RoomNavigation.RemoveAccount(Chat);
            SecurityScreen = null;
        } : null;
    }

    private ChatViewModel CreateChat(AccountEntry account, MatrixClient client, string? recoveryKeyFile, ILoggerFactory logs)
    {
        var chat = new ChatViewModel(client, error => OnSessionEnded(account, client, error), getNow: GetNow,
            avatarCache: new AvatarCache(_localData.AvatarCacheDirectory),
            onAlert: OnAlert, openBrowser: _openBrowser,
            recoveryKeyFile: recoveryKeyFile, logger: logs.CreateLogger<ChatViewModel>(), isWindowActive: false,
            collapsedGroups: account.Settings.CollapsedGroups)
        {
            OpenRoomsAtFirstUnread = _settings.OpenRoomsAtFirstUnread,
            MainPane =
            {
                MemberSort = _settings.MemberSort,
                MemberListWidth = _settings.MemberListWidth,
                IsMemberListOpen = _settings.IsMemberListOpen,
            },
            UserColors = _settings.UserColors,
            Dialogs = Dialogs,
            NavigationState = RoomNavigation,
            RoomIdToOpenAtStart = account.UserId == _restoreUserId ? account.Settings.LastRoomId : null,
            RecordIssue = issue => RecordIssue(account, issue),
        };
        chat.ApplyMessageFilters(_settings.Filters);
        chat.Presence.Start(_settings.Presence with { Mode = account.Settings.PresenceMode });
        chat.PropertyChanged += OnChatPropertyChanged;
        chat.MainPane.PropertyChanged += OnPanePropertyChanged;
        return chat;
    }

    private void SaveAccounts()
    {
        OnPropertyChanged(nameof(HasAccounts));
        _settings.Accounts = _accounts.Where(account => account.IsSaved).Select(account => account.Settings).ToList();
        SaveSettings();
    }

    private void DetachChat(AccountEntry account, ChatViewModel chat)
    {
        chat.PropertyChanged -= OnChatPropertyChanged;
        chat.MainPane.PropertyChanged -= OnPanePropertyChanged;
        account.Chat = null;
        if (_closing)
            return;
        RoomNavigation.RemoveAccount(chat);
        Dialogs.Clear(chat);
    }

    public Task CloseAsync()
    {
        _closing = true;
        Dialogs.CanShowIncoming = false;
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
        ManageAccounts ??= new ManageAccountsViewModel(Accounts, () => OpenAccountLogin(null), RecoverAccount, () =>
        {
            ManageAccounts = null;
            Login?.RequestInputFocus();
            Chat?.MainPane.RequestComposerFocus();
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
        AfterDisconnect(account);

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

        if (!IsWorkspaceVisible)
            ManageAccounts = null;
        StartLogin(account, new StartupAccount(RecoveryKeyFile: attempt?.RecoveryKeyFile));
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
        Chat?.MainPane.RequestComposerFocus();
    }

    private void RecordIssue(AccountEntry account, Models.ClientIssue issue)
    {
        var report = Troubleshooting.Record(account.UserId, issue);
        if (!_settings.ShowIssueWarnings || account.Chat is not { } chat || Dialogs.Question?.Report != null)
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
            settings.OpenRoomsAtFirstUnread, Appearance.GetFontFamilies(), CloseSettings, settings.Filters, SelectedSound, _customSound)
        {
            SeparateChatWindows = settings.SeparateChatWindows,
            OpenWindowOnNotification = settings.OpenWindowOnNotification,
            FocusWindowOnNotification = settings.FocusWindowOnNotification,
            Troubleshooting = Troubleshooting,
            ShowIssueWarnings = settings.ShowIssueWarnings,
            CheckForUpdates = settings.CheckForUpdates,
            LogDirectory = Path.GetFullPath(_localData.LogDirectory),
            DebugLogging = settings.DebugLogging,
            DebugLoggingStartsRemaining = settings.DebugLoggingStartsRemaining,
            Verbose = _localData.Verbose,
        };
    }

    [ObservableProperty]
    public partial bool UpdateAvailable { get; private set; }

    internal async Task CheckForUpdatesAsync()
    {
        if (!_settings.CheckForUpdates)
            return;
        var available = await UpdateChecker.IsUpdateAvailableAsync(_localData.Directory, _loggerFactory.CreateLogger<MainWindowViewModel>());
        UpdateAvailable = _settings.CheckForUpdates && available;
    }

    [RelayCommand]
    private void OpenLatestRelease() => _openBrowser?.Invoke(new Uri(AboutViewModel.RepositoryUrl + "/releases/latest"));

    [RelayCommand]
    private void OpenAbout() => About ??= new AboutViewModel(() =>
    {
        About = null;
        Login?.RequestInputFocus();
        Chat?.MainPane.RequestComposerFocus();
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

    internal void SetSeparateChatWindows(bool enabled)
    {
        if (SeparateChatWindows == enabled)
            return;
        _settings.SeparateChatWindows = enabled;
        RoomNavigation.SeparateChatWindows = enabled;
        foreach (var chat in Chats)
            foreach (var room in chat.Rooms)
                room.RefreshWindowActions();
        OnPropertyChanged(nameof(SeparateChatWindows));
        OnPropertyChanged(nameof(ChatContent));
    }

    private void CloseSettings(SettingsDialogResult? result)
    {
        if (result == null)
        {
            Settings = null;
            Login?.RequestInputFocus();
            Chat?.MainPane.RequestComposerFocus();
            return;
        }
        if (result.Sound.CustomAudio is { } audio && result.Sound != _customSound)
        {
            try
            {
                CustomSound.Save(_localData.Directory, audio);
                _customSound = result.Sound;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Settings!.SoundError = "Could not save the custom sound. Check the app’s data folder and try again.";
                return;
            }
        }
        var settings = _settings;
        settings.NotificationSoundId = result.Sound.Id;
        settings.Appearance = result.Appearance;
        OnPropertyChanged(nameof(ClassicNameWidth));
        if (settings.CheckForUpdates != result.CheckForUpdates)
        {
            settings.CheckForUpdates = result.CheckForUpdates;
            UpdateAvailable = false;
            _ = CheckForUpdatesAsync();
        }
        settings.Presence = settings.Presence with { IdleMinutes = result.IdleMinutes };
        settings.PlaySound = result.PlaySound;
        settings.DebugLogging = result.DebugLogging;
        SetIssueWarnings(result.ShowIssueWarnings);
        settings.OpenRoomsAtFirstUnread = result.OpenRoomsAtFirstUnread;
        settings.OpenWindowOnNotification = result.OpenWindowOnNotification;
        settings.FocusWindowOnNotification = result.FocusWindowOnNotification;
        SetSeparateChatWindows(result.SeparateChatWindows);
        if (result.Filters != null)
            settings.Filters = result.Filters;
        SaveSettings();
        Settings = null;
        Appearance.Apply(Application.Current!, result.Appearance);
        foreach (var chat in Chats)
        {
            chat.Presence.IdleMinutes = result.IdleMinutes;
            chat.OpenRoomsAtFirstUnread = result.OpenRoomsAtFirstUnread;
            if (result.Filters != null)
                chat.ApplyMessageFilters(result.Filters);
        }
        Login?.RequestInputFocus();
        Chat?.MainPane.RequestComposerFocus();
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ChatViewModel chat)
            return;
        switch (e.PropertyName)
        {
            case nameof(ChatViewModel.WindowTitle) when chat == Chat:
                OnPropertyChanged(nameof(WindowTitle));
                return;
            case nameof(ChatViewModel.UserColors) when _settings.UserColors != chat.UserColors:
                _settings.UserColors = chat.UserColors;
                foreach (var other in Chats)
                    other.UserColors = chat.UserColors;
                break;
            case nameof(ChatViewModel.SecurityScreen):
                RefreshWorkspace();
                if (chat == Chat && chat.SecurityScreen != null)
                {
                    ShowSecurity(chat);
                    if (SecurityScreen != chat.SecurityScreen)
                        RoomNavigation.RemoveAccount(chat);
                }
                return;
            case nameof(ChatViewModel.SidebarEntries):
                RefreshNavigation();
                return;
            default:
                return;
        }
        SaveSettings();
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ConversationPaneViewModel pane)
            return;
        switch (e.PropertyName)
        {
            case nameof(ConversationPaneViewModel.IsMemberListOpen) when _settings.IsMemberListOpen != pane.IsMemberListOpen:
                _settings.IsMemberListOpen = pane.IsMemberListOpen;
                foreach (var other in Chats)
                    other.MainPane.IsMemberListOpen = pane.IsMemberListOpen;
                break;
            case nameof(ConversationPaneViewModel.MemberSort) when _settings.MemberSort != pane.MemberSort:
                _settings.MemberSort = pane.MemberSort;
                foreach (var other in Chats)
                    other.MainPane.MemberSort = pane.MemberSort;
                break;
            case nameof(ConversationPaneViewModel.MemberListWidth) when _settings.MemberListWidth != pane.MemberListWidth:
                _settings.MemberListWidth = pane.MemberListWidth;
                foreach (var other in Chats)
                    other.MainPane.MemberListWidth = pane.MemberListWidth;
                break;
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
        if ((AccountLogin ?? Login) is { } login)
            login.ShowError(message);
        else if (ChatContent?.Chat is { } chat)
            chat.ReportIssue(message);
        else
            Dialogs.Ask(null, new QuestionViewModel("Something went wrong", exception.Message, [QuestionChoice.Cancel("Close")]), incoming: true);
    }

    private void OnSessionEnded(AccountEntry account, MatrixClient client, string? error)
    {
        if (account.Chat is not { } chat || chat.Client != client)
            return;
        if (error != null)
            CreateAttempt(account).ShowError(error);
        DetachChat(account, chat);
        if (error == null)
            _accounts.Remove(account);
        AfterDisconnect(account);
    }

    private void AfterDisconnect(AccountEntry account)
    {
        if (!HasAccounts)
        {
            ManageAccounts = null;
            _settings.LastUserId = account.UserId;
            _settings.LastHomeserver = account.Settings.Homeserver;
            CreateAttempt(null);
        }
        else if (_accounts.All(a => a.UserId != _settings.LastUserId))
            _settings.LastUserId = _accounts[0].UserId;
        SaveAccounts();
        RefreshWorkspace();
        if (AllAccountsDisconnected)
            OpenManageAccounts();
    }
}
