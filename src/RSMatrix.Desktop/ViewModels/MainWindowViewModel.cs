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
    private readonly List<AccountEntry> _accounts = [];
    private bool _verbose;
    private bool _closing;

    internal IReadOnlyList<AccountEntry> Accounts => _accounts;
    internal AccountEntry? SelectedAccount { get; private set; }
    internal Func<MatrixLogin, CancellationToken, Task<MatrixClient>>? ConnectLegacy { get; init; }
    private IEnumerable<ChatViewModel> Chats => _accounts.Select(account => account.Chat).OfType<ChatViewModel>();

    public MainWindowViewModel(LocalData localData, ILoggerFactory loggerFactory, Action<Uri>? openBrowser = null)
    {
        _localData = localData;
        _settings = localData.LoadSettings();
        _loggerFactory = loggerFactory;
        _openBrowser = openBrowser;
    }

    /// <summary>Whether the main window currently has focus. Tracked from startup so a resumed session doesn't mark rooms read in the background.</summary>
    public bool IsWindowActive { get; set; } = true;

    /// <summary>The connected session, or null while signed out.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial ChatViewModel? Chat { get; private set; }

    /// <summary>Automatic sign-in or resume while the window shows the connecting screen.</summary>
    [ObservableProperty]
    public partial LoginViewModel? ConnectingLogin { get; private set; }

    public string WindowTitle => Chat?.WindowTitle ?? DefaultWindowTitle;

    /// <summary>The sign-in screen, set while there is no session and none is being resumed.</summary>
    [ObservableProperty]
    public partial LoginViewModel? Login { get; private set; }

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
        _verbose = options.Verbose;
        try
        {
            foreach (var saved in _localData.LoadOrMigrateAccounts(_settings))
                _accounts.Add(new AccountEntry(saved));
        }
        catch (Exception ex)
        {
            Login = CreateLogin(null, _settings.LastUserId, _settings.LastHomeserver);
            Login.ShowError(ex.Message);
            return;
        }

        var userId = options.UserId == null ? _settings.LastUserId : LoginViewModel.NormalizeUserId(options.UserId);
        SelectedAccount = _accounts.Find(account => account.UserId == userId);
        if (options.UserId == null)
            SelectedAccount ??= _accounts.FirstOrDefault();
        var homeserver = options.Homeserver ?? (SelectedAccount == null && userId == _settings.LastUserId ? _settings.LastHomeserver : null);
        var login = CreateLogin(SelectedAccount, userId, homeserver);
        if (options.Homeserver != null)
            login.Server = options.Homeserver;
        login.RecoveryKeyFile = options.RecoveryKeyFile;
        if (options.Password != null || SelectedAccount != null || (options.UserId != null && HasStoredSession(login)))
            _ = ConnectAutomaticallyAsync(login, options.Password);
        else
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

    private LoginViewModel CreateLogin(AccountEntry? owner, string? userId = null, string? homeserver = null)
    {
        var login = new LoginViewModel(_localData, _loggerFactory, (attempt, client) => OpenSession(owner, attempt, client),
            OpenSettings, OpenAbout, OpenForgotPassword, _openBrowser, connectLegacy: ConnectLegacy);
        login.Prefill(owner?.UserId ?? userId, homeserver ?? owner?.Settings.Homeserver);
        if (owner != null)
            owner.Attempt = login;
        return login;
    }

    private async Task ConnectAutomaticallyAsync(LoginViewModel login, string? password = null)
    {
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
        Login = login;
    }

    private void OpenSession(AccountEntry? owner, LoginViewModel login, MatrixClient client)
    {
        var currentAttempt = owner?.Attempt ?? ConnectingLogin ?? Login;
        if (_closing || owner != SelectedAccount || currentAttempt != login)
        {
            _ = client.DisposeAsync();
            return;
        }

        // Only the spelling confirmed by the server identifies the SDK store.
        var userId = client.CurrentUser.UserId.Full;
        var account = _accounts.Find(entry => entry.UserId == userId);
        if (account == null)
        {
            account = new AccountEntry(new AccountSettings(userId));
            _accounts.Add(account);
        }
        account.Settings.Homeserver = login.ExplicitServerUrl;
        _settings.LastUserId = userId;
        _settings.LastHomeserver = null;
        SaveAccounts();

        var chat = CreateChat(account, client, login.RecoveryKeyFile);
        if (owner != null)
            owner.Attempt = null;
        account.Chat = chat;
        SelectedAccount = account;
        Login = ConnectingLogin = null;
        Chat = chat;
        _ = chat.RunAsync();
    }

    private ChatViewModel CreateChat(AccountEntry account, MatrixClient client, string? recoveryKeyFile)
    {
        var chat = new ChatViewModel(client, error => OnSessionEnded(account, client, error),
            avatarCache: new AvatarCache(_localData.AvatarCacheDirectory),
            playNotificationSound: NotificationSound.Play, openBrowser: _openBrowser,
            recoveryKeyFile: recoveryKeyFile, logger: _loggerFactory.CreateLogger<ChatViewModel>())
        {
            IsWindowActive = IsWindowActive,
            PlaySound = _settings.PlaySound,
            OpenRoomsAtFirstUnread = _settings.OpenRoomsAtFirstUnread,
            IsMemberListOpen = _settings.IsMemberListOpen,
            UserColors = _settings.UserColors,
            RoomListWidth = _settings.RoomListWidth,
            RoomIdToOpenAtStart = account.Settings.LastRoomId,
        };
        chat.ApplyMessageFilters(_settings.Filters);
        chat.Presence.Start(_settings.Presence with { Mode = account.Settings.PresenceMode });
        chat.PropertyChanged += OnChatPropertyChanged;
        chat.Presence.PropertyChanged += OnPresencePropertyChanged;
        return chat;
    }

    private void SaveAccounts()
    {
        _settings.Accounts = _accounts.Select(account => account.Settings).ToList();
        _localData.SaveSettings(_settings);
    }

    private void DetachChat(AccountEntry account, ChatViewModel chat)
    {
        chat.PropertyChanged -= OnChatPropertyChanged;
        chat.Presence.PropertyChanged -= OnPresencePropertyChanged;
        account.Chat = null;
        if (Chat == chat)
            Chat = null;
    }

    public async Task CloseAsync()
    {
        _closing = true;
        Login?.CancelCommand.Execute(null);
        ConnectingLogin?.CancelCommand.Execute(null);
        foreach (var account in _accounts)
        {
            if (account.Chat is not { } chat)
                continue;
            DetachChat(account, chat);
            await chat.DisposeAsync();
        }
    }

    [RelayCommand]
    private void OpenManageAccounts()
    {
        if (Chat != null)
            ManageAccounts ??= new ManageAccountsViewModel(Chats.ToList(), () =>
            {
                ManageAccounts = null;
                Chat?.RequestComposerFocus();
            });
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
        ForgotPasswordViewModel? dialog = null;
        dialog = new ForgotPasswordViewModel(
            initialServer,
            (server, email, ct) => MatrixClient.StartPasswordResetAsync(server, email, _loggerFactory.CreateLogger<MatrixClient>(), ct),
            () => Login?.OnPasswordReset(),
            () =>
            {
                if (ForgotPassword == dialog)
                    ForgotPassword = null;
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
            case nameof(ChatViewModel.RoomListWidth) when _settings.RoomListWidth != chat.RoomListWidth:
                _settings.RoomListWidth = chat.RoomListWidth;
                foreach (var other in Chats)
                    other.RoomListWidth = chat.RoomListWidth;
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
        if (error != null)
        {
            account.DisconnectedState = chat.ConnectionState;
            var login = CreateLogin(account);
            login.ShowError(error);
            if (SelectedAccount == account)
            {
                ManageAccounts = null;
                Login = login;
            }
            return;
        }

        _accounts.Remove(account);
        if (SelectedAccount != account)
        {
            SaveAccounts();
            return;
        }

        ManageAccounts = null;
        SelectedAccount = _accounts.FirstOrDefault();
        _settings.LastUserId = SelectedAccount?.UserId ?? account.UserId;
        _settings.LastHomeserver = SelectedAccount == null ? account.Settings.Homeserver : null;
        SaveAccounts();
        if (SelectedAccount == null)
            Login = CreateLogin(null, account.UserId, account.Settings.Homeserver);
        else if (SelectedAccount.Chat != null)
            Chat = SelectedAccount.Chat;
        else
            _ = ConnectAutomaticallyAsync(CreateLogin(SelectedAccount));
    }
}
