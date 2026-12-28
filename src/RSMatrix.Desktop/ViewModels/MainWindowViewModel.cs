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
    private bool _verbose;
    private bool _closing;

    public bool HasAccounts => _accounts.Count > 0;
    public bool AllAccountsDisconnected => HasAccounts && SelectedAccount == null;
    public IReadOnlyList<AccountEntry> Accounts => _accounts;
    internal AccountEntry? SelectedAccount
    {
        get;
        private set
        {
            if (field == value)
                return;
            if (field != null)
                field.IsSelected = false;
            field = value;
            if (field != null)
                field.IsSelected = true;
            OnPropertyChanged(nameof(AllAccountsDisconnected));
        }
    }

    internal Func<MatrixLogin, CancellationToken, Task<MatrixClient>>? ConnectLegacy { get; init; }
    private IEnumerable<ChatViewModel> Chats => _accounts.Select(account => account.Chat).OfType<ChatViewModel>();

    public MainWindowViewModel(LocalData localData, ILoggerFactory loggerFactory, Action<Uri>? openBrowser = null)
    {
        _localData = localData;
        _settings = localData.LoadSettings();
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
            if (Chat != null)
            {
                Chat.IsWindowActive = CanSeeConversation;
                if (value)
                    Chat.Presence.ReportActivity();
            }
        }
    } = true;

    /// <summary>The connected session, or null while signed out.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial ChatViewModel? Chat { get; private set; }

    /// <summary>The account whose settings or confirmation cover the window, independent of the visible chat.</summary>
    [ObservableProperty]
    public partial ChatViewModel? AccountDialogOwner { get; private set; }

    private void UpdateAccountDialogOwner()
    {
        AccountDialogOwner = Chats.FirstOrDefault(chat => chat.AccountSettings != null || chat.AccountQuestion != null || chat.RecoveryKey != null);
        Chat?.IsWindowActive = CanSeeConversation;
    }

    private bool CanSeeConversation => IsWindowActive && AccountLogin == null && ManageAccounts == null && AccountDialogOwner == null;

    /// <summary>Automatic sign-in or resume while the window shows the connecting screen.</summary>
    [ObservableProperty]
    public partial LoginViewModel? ConnectingLogin { get; private set; }

    public string WindowTitle
    {
        get
        {
            var title = Chat?.WindowTitle ?? DefaultWindowTitle;
            return Chats.Any(chat => chat.HasMessagesWhileAway) ? $"* {title}" : title;
        }
    }

    /// <summary>The sign-in screen, set while there is no session and none is being resumed.</summary>
    [ObservableProperty]
    public partial LoginViewModel? Login { get; private set; }

    /// <summary>Sign-in opened from Manage accounts. The underlying chat or startup screen stays in place.</summary>
    [ObservableProperty]
    public partial LoginViewModel? AccountLogin { get; private set; }

    [ObservableProperty]
    public partial ManageAccountsViewModel? ManageAccounts { get; private set; }

    partial void OnManageAccountsChanged(ManageAccountsViewModel? value) => Chat?.IsWindowActive = CanSeeConversation;

    [ObservableProperty]
    public partial SettingsViewModel? Settings { get; private set; }

    [ObservableProperty]
    public partial AboutViewModel? About { get; private set; }

    [ObservableProperty]
    public partial ForgotPasswordViewModel? ForgotPassword { get; private set; }

    public void Start(StartupOptions options)
    {
        _verbose = options.Verbose;
        try
        {
            foreach (var saved in _localData.LoadOrMigrateAccounts(_settings))
                _accounts.Add(new AccountEntry(saved));
        }
        catch (Exception ex)
        {
            Login = CreateLogin(null);
            Login.ShowError(ex.Message);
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
                _accounts.Add(new AccountEntry(new AccountSettings(id)) { IsSaved = false });
        }
        var preferred = first.UserId == null ? _settings.LastUserId : LoginViewModel.NormalizeUserId(first.UserId);
        var connecting = _accounts.Where(a => !a.Settings.StayDisconnected || requested.ContainsKey(a.UserId)).ToList();
        SelectedAccount = connecting.FirstOrDefault(a => a.UserId == preferred) ?? connecting.FirstOrDefault();
        OnPropertyChanged(nameof(HasAccounts));
        if (AllAccountsDisconnected)
        {
            OnPropertyChanged(nameof(AllAccountsDisconnected));
            OpenManageAccounts();
            return;
        }
        if (!HasAccounts)
        {
            StartLogin(null, first);
            return;
        }

        // Start the others first so even a synchronous failure of the preferred login has a fallback.
        foreach (var account in connecting.OrderBy(a => a.IsSelected))
        {
            var startup = requested.GetValueOrDefault(account.UserId);
            if (account.IsSelected && first.UserId == null)
                startup = first;
            StartLogin(account, startup ?? new StartupAccount());
        }
    }

    private void StartLogin(AccountEntry? account, StartupAccount options)
    {
        if (account?.Settings.StayDisconnected == true)
        {
            account.Settings.StayDisconnected = false;
            SaveAccounts();
        }
        var login = CreateLogin(account, options.Homeserver);
        login.RecoveryKeyFile = options.RecoveryKeyFile;
        if (options.Password != null || account is { IsSaved: true } || (account != null && HasStoredSession(login)))
            _ = ConnectAutomaticallyAsync(account, login, options.Password);
        else if (account == SelectedAccount)
            Login = login;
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

    private LoginViewModel CreateLogin(AccountEntry? owner, string? homeserver = null, bool additional = false)
    {
        var logs = new AccountLoggerFactory(_loggerFactory, ++_nextLogNumber);
        var login = new LoginViewModel(_localData, logs, (attempt, client) => OpenSession(owner, attempt, client, logs),
            OpenSettings, OpenAbout, OpenForgotPassword, _openBrowser, connectLegacy: ConnectLegacy)
        {
            Dismiss = additional ? CloseAccountLogin : null,
            IsDialog = additional && Chat is { SecurityScreen: null },
            IsConnected = id => _accounts.Any(a => a.UserId == id && a.Chat != null),
        };
        if (additional)
            return login;
        login.Prefill(owner?.UserId ?? _settings.LastUserId, homeserver ?? (owner == null ? _settings.LastHomeserver : owner.Settings.Homeserver));
        if (homeserver != null)
            login.Server = homeserver;
        if (owner != null)
            owner.Attempt = login;
        return login;
    }

    private async Task ConnectAutomaticallyAsync(AccountEntry? owner, LoginViewModel login, string? password)
    {
        if (owner == SelectedAccount)
            ConnectingLogin = login;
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

        if (_closing || ConnectingLogin != login)
            return;
        ConnectingLogin = null;
        if (login.ErrorText == null || !TrySelectAvailableAccount())
            Login = login;
    }

    private void OpenSession(AccountEntry? owner, LoginViewModel login, MatrixClient client, ILoggerFactory logs)
    {
        var additional = login == AccountLogin;
        var currentAttempt = owner == null ? ConnectingLogin ?? Login : owner.Attempt;
        if (_closing || (!additional && currentAttempt != login))
        {
            _ = client.DisposeAsync();
            return;
        }

        // Only the spelling confirmed by the server identifies the SDK store.
        var userId = client.CurrentUser.UserId.Full;
        var account = _accounts.FirstOrDefault(entry => entry.UserId == userId);
        if (account?.Chat != null)
            throw new InvalidOperationException("This account is already connected.");
        if (account == null)
        {
            account = new AccountEntry(new AccountSettings(userId));
            if (owner is { IsSaved: false })
                _accounts[_accounts.IndexOf(owner)] = account;
            else
                _accounts.Add(account);
        }
        else if (owner is { IsSaved: false } && owner != account)
        {
            _accounts.Remove(owner);
        }
        account.IsSaved = true;
        account.Settings.StayDisconnected = false;
        account.Settings.Homeserver = login.ExplicitServerUrl;
        var select = additional || owner == SelectedAccount;
        SaveAccounts(select ? account : null);
        var chat = CreateChat(account, client, login.RecoveryKeyFile, logs);
        if (owner is { IsSaved: true } && owner != account)
            CreateLogin(owner);
        account.Attempt = null;
        account.Chat = chat;
        RefreshNavigation();
        if (additional)
            AccountLogin = null;
        if (select)
            ShowAccount(account);
        _ = chat.RunAsync();
    }

    private bool TrySelectAvailableAccount()
    {
        var next = _accounts.FirstOrDefault(a => a.Chat != null)
            ?? _accounts.FirstOrDefault(a => a.Attempt?.IsConnecting == true);
        if (next == null)
            return false;
        SelectAccount(next);
        return true;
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
            _localData.SaveSettings(_settings);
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
            _localData.SaveSettings(_settings);
        }
    }

    internal void OpenEntry(SidebarEntry entry, ThreadViewModel? thread = null)
    {
        if (!Navigation.Contains(entry))
            return;
        // Choose the destination before activating the account so its previous room stays unread.
        entry.Chat.SelectEntry(entry, thread);
        if (entry.Chat == Chat)
            entry.Chat.RequestComposerFocus();
        else
            ActivateChat(entry.Chat);
    }

    internal void ActivateChat(ChatViewModel chat)
    {
        if (chat != Chat && _accounts.FirstOrDefault(a => a.Chat == chat) is { } account)
            SelectAccount(account);
        chat.Presence.ReportActivity();
    }

    private void SelectAccount(AccountEntry account)
    {
        SaveAccounts(account);
        ShowAccount(account);
    }

    private void ShowAccount(AccountEntry account)
    {
        Chat?.SetSelected(false, IsWindowActive);
        SelectedAccount = account;
        Login = null;
        ConnectingLogin = account.Chat == null ? account.Attempt : null;
        Chat = account.Chat;
        Chat?.SetSelected(true, CanSeeConversation);
        Chat?.RequestComposerFocus();
    }

    private ChatViewModel CreateChat(AccountEntry account, MatrixClient client, string? recoveryKeyFile, ILoggerFactory logs)
    {
        var chat = new ChatViewModel(client, error => OnSessionEnded(account, client, error),
            avatarCache: new AvatarCache(_localData.AvatarCacheDirectory),
            playNotificationSound: _playNotificationSound, openBrowser: _openBrowser,
            recoveryKeyFile: recoveryKeyFile, logger: logs.CreateLogger<ChatViewModel>(), isSelected: false,
            collapsedGroups: account.Settings.CollapsedGroups)
        {
            PlaySound = _settings.PlaySound,
            OpenRoomsAtFirstUnread = _settings.OpenRoomsAtFirstUnread,
            IsMemberListOpen = _settings.IsMemberListOpen,
            UserColors = _settings.UserColors,
            ShowSpacesAtTopLevel = account.Settings.ShowSpacesAtTopLevel,
            RoomIdToOpenAtStart = account.Settings.LastRoomId,
        };
        chat.ApplyMessageFilters(_settings.Filters);
        chat.Presence.Start(_settings.Presence with { Mode = account.Settings.PresenceMode });
        chat.PropertyChanged += OnChatPropertyChanged;
        chat.Presence.PropertyChanged += OnPresencePropertyChanged;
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
        _localData.SaveSettings(_settings);
    }

    private void DetachChat(AccountEntry account, ChatViewModel chat)
    {
        chat.PropertyChanged -= OnChatPropertyChanged;
        chat.Presence.PropertyChanged -= OnPresencePropertyChanged;
        account.Chat = null;
        RefreshNavigation();
        if (Chat == chat)
            Chat = null;
        else if (chat.HasMessagesWhileAway)
            OnPropertyChanged(nameof(WindowTitle));
        if (AccountDialogOwner == chat)
            UpdateAccountDialogOwner();
    }

    public Task CloseAsync()
    {
        _closing = true;
        var pending = _accounts.Select(a => a.Disconnecting).OfType<Task>().ToList();
        foreach (var attempt in _accounts.Select(a => a.Attempt).Append(Login).Append(AccountLogin).Append(ConnectingLogin).OfType<LoginViewModel>().Distinct())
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
        ManageAccounts ??= new ManageAccountsViewModel(Accounts, SelectAccount, () => OpenAccountLogin(null), RecoverAccount, DisconnectAccountAsync, () =>
        {
            ManageAccounts = null;
            Login?.RequestInputFocus();
            Chat?.RequestComposerFocus();
        });
    }

    private async Task DisconnectAccountAsync(AccountEntry account)
    {
        if (account.Chat is not { } chat || chat.SecurityScreen is { CanSignOut: false })
            return;
        account.Settings.StayDisconnected = true;
        account.DisconnectedState = ConnectionState.Stopped;
        DetachChat(account, chat);
        if (SelectedAccount == account)
            SelectAfterDisconnect(account);
        else
            SaveAccounts();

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
        {
            ManageAccounts = null;
            SelectedAccount = account;
            Login = null;
        }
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
        Chat?.IsWindowActive = false;
    }

    private void CloseAccountLogin()
    {
        AccountLogin = null;
        Chat?.IsWindowActive = CanSeeConversation;
        Login?.RequestInputFocus();
        Chat?.RequestComposerFocus();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var settings = _settings;
        Settings ??= new SettingsViewModel(settings.Appearance, settings.Presence.IdleMinutes, settings.PlaySound,
            settings.OpenRoomsAtFirstUnread, Appearance.GetFontFamilies(), CloseSettings, settings.Filters)
        {
            LogDirectory = Path.GetFullPath(_localData.LogDirectory),
            DebugLogging = settings.DebugLogging,
            Verbose = _verbose,
        };
    }

    [RelayCommand]
    private void OpenAbout() => About ??= new AboutViewModel(() =>
    {
        About = null;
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
        Settings = null;
        if (result == null)
        {
            Chat?.RequestComposerFocus();
            return;
        }
        var settings = _settings;
        settings.Appearance = result.Appearance;
        settings.Presence = settings.Presence with { IdleMinutes = result.IdleMinutes };
        settings.PlaySound = result.PlaySound;
        settings.DebugLogging = result.DebugLogging;
        settings.OpenRoomsAtFirstUnread = result.OpenRoomsAtFirstUnread;
        if (result.Filters != null)
            settings.Filters = result.Filters;
        _localData.SaveSettings(settings);
        Appearance.Apply(Application.Current!, result.Appearance);
        foreach (var chat in Chats)
        {
            chat.Presence.IdleMinutes = result.IdleMinutes;
            chat.PlaySound = result.PlaySound;
            chat.OpenRoomsAtFirstUnread = result.OpenRoomsAtFirstUnread;
            if (result.Filters != null)
                chat.ApplyMessageFilters(result.Filters);
        }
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
            case nameof(ChatViewModel.SelectedConversation) when chat.SelectedConversation?.Room.RoomId is { } roomId:
                _accounts.Single(account => account.Chat == chat).Settings.LastRoomId = roomId;
                break;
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
            case nameof(ChatViewModel.SidebarEntries):
            case nameof(ChatViewModel.SecurityScreen):
                RefreshNavigation();
                return;
            case nameof(ChatViewModel.CollapsedGroups):
                _accounts.Single(account => account.Chat == chat).Settings.CollapsedGroups = chat.CollapsedGroups;
                break;
            case nameof(ChatViewModel.ShowSpacesAtTopLevel):
                _accounts.Single(account => account.Chat == chat).Settings.ShowSpacesAtTopLevel = chat.ShowSpacesAtTopLevel;
                break;
            default:
                return;
        }
        _localData.SaveSettings(_settings);
    }

    private void OnPresencePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(OwnPresenceViewModel.Mode) || sender is not OwnPresenceViewModel presence)
            return;
        _accounts.Single(account => account.Chat?.Presence == presence).Settings.PresenceMode = presence.Mode;
        _localData.SaveSettings(_settings);
    }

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
        {
            account.DisconnectedState = chat.ConnectionState;
            CreateLogin(account).ShowError(error);
        }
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
        if (TrySelectAvailableAccount())
            return;
        SelectedAccount = account.Attempt != null ? account : _accounts.FirstOrDefault(a => !a.Settings.StayDisconnected);
        _settings.LastUserId = SelectedAccount?.UserId ?? account.UserId;
        _settings.LastHomeserver = HasAccounts ? null : account.Settings.Homeserver;
        SaveAccounts();
        if (AllAccountsDisconnected)
            OpenManageAccounts();
        else
            Login = SelectedAccount?.Attempt ?? CreateLogin(SelectedAccount);
    }
}
