using System.ComponentModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Holds the connected session, or the sign-in screen while there is none, and the settings and About dialogs.</summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    public const string DefaultWindowTitle = "Matrix";

    private readonly LocalData _localData;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Action<Uri>? _openBrowser;
    private bool _verbose;

    public MainWindowViewModel(LocalData localData, ILoggerFactory loggerFactory, Action<Uri>? openBrowser = null)
    {
        _localData = localData;
        _loggerFactory = loggerFactory;
        _openBrowser = openBrowser;
    }

    /// <summary>Whether the main window currently has focus. Tracked from startup so a resumed session doesn't mark rooms read in the background.</summary>
    public bool IsWindowActive { get; set; } = true;

    /// <summary>The connected session, or null while signed out.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial ChatViewModel? Chat { get; private set; }

    /// <summary>Resumes the stored session while the window shows that it's connecting. Null otherwise.</summary>
    [ObservableProperty]
    public partial LoginViewModel? ResumingLogin { get; private set; }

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

    /// <summary>
    /// Applies command line options: a prefilled login that signs in right away. Otherwise resumes the
    /// stored session of the last user, and asks to sign in when there is none.
    /// </summary>
    public void Start(StartupOptions options)
    {
        _verbose = options.Verbose;
        var login = CreateLogin();
        if (options.UserId != null)
            login.UserId = options.UserId;
        if (options.Homeserver != null)
        {
            login.Homeserver = options.Homeserver;
            login.Server = options.Homeserver;
        }
        else if (options.UserId != null)
        {
            login.Server = options.UserId;
        }
        login.RecoveryKeyFile = options.RecoveryKeyFile;
        if (options.Password != null)
        {
            login.ShowPasswordStep();
            login.Password = options.Password;
            Login = login;
            login.SignInCommand.Execute(null);
        }
        else if (login.HasStoredSession())
        {
            _ = ResumeAsync(login);
        }
        else
        {
            Login = login;
        }
    }

    private async Task ResumeAsync(LoginViewModel login)
    {
        ResumingLogin = login;
        await login.ResumeCommand.ExecuteAsync(null);
        ResumingLogin = null;
        if (Chat == null)
            Login = login;
    }

    private void OpenSession(MatrixClient client, string? recoveryKeyFile)
    {
        Login = null;
        var settings = _localData.LoadSettings();
        Chat = new ChatViewModel(client, OnSessionEnded, avatarCache: new AvatarCache(_localData.AvatarCacheDirectory),
            playNotificationSound: NotificationSound.Play, openBrowser: _openBrowser,
            recoveryKeyFile: recoveryKeyFile, logger: _loggerFactory.CreateLogger<ChatViewModel>())
        {
            IsWindowActive = IsWindowActive,
            PlaySound = settings.PlaySound,
            OpenRoomsAtFirstUnread = settings.OpenRoomsAtFirstUnread,
            IsMemberListOpen = settings.IsMemberListOpen,
            UserColors = settings.UserColors,
            RoomListWidth = settings.RoomListWidth,
            RoomIdToOpenAtStart = settings.LastRoomId,
        };
        Chat.ApplyMessageFilters(settings.Filters);
        Chat.Presence.Start(settings.Presence);
        _ = Chat.RunAsync();
    }

    public async Task CloseAsync()
    {
        if (Chat != null)
            await Chat.DisposeAsync();
    }

    [RelayCommand]
    private void OpenManageAccounts()
    {
        if (Chat is { } chat)
            ManageAccounts ??= new ManageAccountsViewModel([chat], () =>
            {
                ManageAccounts = null;
                Chat?.RequestComposerFocus();
            });
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var settings = _localData.LoadSettings();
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
        var settings = _localData.LoadSettings();
        settings.Appearance = result.Appearance;
        settings.Presence = settings.Presence with { IdleMinutes = result.IdleMinutes };
        settings.PlaySound = result.PlaySound;
        settings.DebugLogging = result.DebugLogging;
        settings.OpenRoomsAtFirstUnread = result.OpenRoomsAtFirstUnread;
        if (result.Filters != null)
            settings.Filters = result.Filters;
        _localData.SaveSettings(settings);
        Appearance.Apply(Application.Current!, result.Appearance);
        if (Chat != null)
        {
            Chat.Presence.IdleMinutes = result.IdleMinutes;
            Chat.PlaySound = result.PlaySound;
            Chat.OpenRoomsAtFirstUnread = result.OpenRoomsAtFirstUnread;
            if (result.Filters != null)
                Chat.ApplyMessageFilters(result.Filters);
            Chat.RequestComposerFocus();
        }
    }

    partial void OnChatChanged(ChatViewModel? oldValue, ChatViewModel? newValue)
    {
        if (oldValue != null)
        {
            oldValue.PropertyChanged -= OnChatPropertyChanged;
            oldValue.Presence.PropertyChanged -= OnPresencePropertyChanged;
        }
        if (newValue != null)
        {
            newValue.PropertyChanged += OnChatPropertyChanged;
            newValue.Presence.PropertyChanged += OnPresencePropertyChanged;
        }
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatViewModel.WindowTitle))
        {
            OnPropertyChanged(nameof(WindowTitle));
        }
        else if (e.PropertyName == nameof(ChatViewModel.UserColors) && sender is ChatViewModel updated)
        {
            var settings = _localData.LoadSettings();
            settings.UserColors = updated.UserColors;
            _localData.SaveSettings(settings);
        }
        else if (e.PropertyName == nameof(ChatViewModel.IsMemberListOpen) && sender is ChatViewModel chat)
        {
            var settings = _localData.LoadSettings();
            settings.IsMemberListOpen = chat.IsMemberListOpen;
            _localData.SaveSettings(settings);
        }
        else if (e.PropertyName == nameof(ChatViewModel.SelectedConversation) &&
                 sender is ChatViewModel { SelectedConversation.Room.RoomId: { } roomId })
        {
            var settings = _localData.LoadSettings();
            settings.LastRoomId = roomId;
            _localData.SaveSettings(settings);
        }
        else if (e.PropertyName == nameof(ChatViewModel.RoomListWidth) && sender is ChatViewModel resized)
        {
            var settings = _localData.LoadSettings();
            settings.RoomListWidth = resized.RoomListWidth;
            _localData.SaveSettings(settings);
        }
    }

    private void OnPresencePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(OwnPresenceViewModel.Mode) || sender is not OwnPresenceViewModel presence)
            return;
        var settings = _localData.LoadSettings();
        settings.Presence = settings.Presence with { Mode = presence.Mode };
        _localData.SaveSettings(settings);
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

    /// <param name="error">Why the session ended, or null when the user signed out.</param>
    private void OnSessionEnded(string? error)
    {
        ManageAccounts = null;
        Chat = null;
        Login = CreateLogin();
        if (error != null)
            Login.ShowError(error);
    }

    private LoginViewModel CreateLogin() => new(_localData, _loggerFactory, OpenSession, OpenSettings, OpenAbout, OpenForgotPassword, _openBrowser);
}
