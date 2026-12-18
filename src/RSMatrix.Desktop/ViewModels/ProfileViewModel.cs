using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Desktop.Content;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The Profile page of Account settings, where the user changes their name and picture. Nothing changes before Save.</summary>
public sealed partial class ProfileViewModel : ObservableObject
{
    /// <summary>Pictures are scaled to fit into a square of this size; avatars show much smaller.</summary>
    internal const int PictureSize = 512;

    private readonly IChatSession _session;
    private readonly ChatUser _saved;
    private readonly CancellationToken _cancellationToken;
    private readonly Action _onSaved;
    private readonly Action? _openChangePassword;
    private readonly Action? _openAddEmail;
    private readonly Action? _openDeactivateAccount;
    private readonly Action<QuestionViewModel>? _ask;
    private readonly Action<Uri>? _openBrowser;
    private bool _removePicture;

    public ProfileViewModel(IChatSession session, CancellationToken cancellationToken, Action onSaved,
        Action? openChangePassword = null, Action? openAddEmail = null, Action? openDeactivateAccount = null,
        Action<QuestionViewModel>? ask = null, Action<Uri>? openBrowser = null)
    {
        _session = session;
        _saved = session.CurrentUser;
        _cancellationToken = cancellationToken;
        _onSaved = onSaved;
        _openChangePassword = openChangePassword;
        _openAddEmail = openAddEmail;
        _openDeactivateAccount = openDeactivateAccount;
        _ask = ask;
        _openBrowser = openBrowser;
        DisplayName = _saved.DisplayName;
    }

    public string UserId => _saved.UserId;

    public bool UsesOAuth => _session.UsesOAuth;

    public Uri? OAuthAccountUrl => UsesOAuth
        ? _session.GetAccountManagementUrl(ChatAccountManagementAction.Profile) ?? _session.GetAccountManagementUrl()
        : null;

    public Uri? OAuthDeactivateUrl => UsesOAuth
        ? _session.GetAccountManagementUrl(ChatAccountManagementAction.AccountDeactivate)
        : null;

    public bool CanManageAccountInBrowser => OAuthAccountUrl != null && _openBrowser != null;

    public bool CanDeactivateInBrowser => OAuthDeactivateUrl != null && _openBrowser != null;

    public bool HasOAuthAccountManagement => CanManageAccountInBrowser || CanDeactivateInBrowser;

    [RelayCommand]
    private void ManageAccountInBrowser()
    {
        if (OAuthAccountUrl is { } url)
            _openBrowser?.Invoke(url);
    }

    [RelayCommand]
    private void DeactivateInBrowser()
    {
        if (OAuthDeactivateUrl is { } url)
            _openBrowser?.Invoke(url);
    }

    public bool CanChangePassword => !UsesOAuth && _session.CanChangePassword && _openChangePassword != null;

    [RelayCommand]
    private void ChangePassword() => _openChangePassword?.Invoke();

    public bool CanChangeContactAddresses => !UsesOAuth && _session.CanChangeContactAddresses;

    public bool CanAddEmail => CanChangeContactAddresses && _openAddEmail != null;

    [RelayCommand]
    private void AddEmail() => _openAddEmail?.Invoke();

    public bool CanDeactivateAccount => !UsesOAuth && _openDeactivateAccount != null;

    [RelayCommand]
    private void DeactivateAccount() => _openDeactivateAccount?.Invoke();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoContactAddresses))]
    public partial IReadOnlyList<ContactAddressRowViewModel> ContactAddresses { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoContactAddresses))]
    public partial bool IsLoadingContacts { get; private set; }

    [ObservableProperty]
    public partial string? ContactsErrorText { get; private set; }

    public bool HasNoContactAddresses => !IsLoadingContacts && ContactAddresses.Count == 0 && ContactsErrorText == null;

    internal async Task LoadContactAddressesAsync()
    {
        if (!CanChangeContactAddresses)
            return;
        IsLoadingContacts = true;
        ContactsErrorText = null;
        try
        {
            var addresses = await _session.GetContactAddressesAsync(_cancellationToken);
            ContactAddresses = addresses.Select(a => new ContactAddressRowViewModel(a, AskToRemoveContact)).ToList();
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ContactsErrorText = $"Couldn't load contact addresses: {ex.Message}";
        }
        finally
        {
            IsLoadingContacts = false;
        }
    }

    private void AskToRemoveContact(ContactAddressRowViewModel row)
    {
        if (_ask == null)
        {
            _ = RemoveContactAsync(row.Contact);
            return;
        }
        _ask(new QuestionViewModel($"Remove {row.Contact.Address}?",
            "This contact address will no longer be associated with your account on this server.",
            [QuestionChoice.Cancel(), new("Remove", () => RemoveContactAsync(row.Contact), IsAccent: true)]));
    }

    private async Task RemoveContactAsync(ChatContactAddress contact)
    {
        ContactsErrorText = null;
        try
        {
            await _session.RemoveContactAddressAsync(contact, _cancellationToken);
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ContactsErrorText = $"Couldn't remove {contact.Address}: {ex.Message}";
            return;
        }
        await LoadContactAddressesAsync();
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string DisplayName { get; set; }

    /// <summary>The picture the profile has now. Null while a new one is chosen or after Remove.</summary>
    public string? AvatarUrl => _removePicture || NewPicture != null ? null : _saved.AvatarUrl;

    /// <summary>The picture chosen in the dialog, already scaled down.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvatarUrl), nameof(HasPicture))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial EncodedImage? NewPicture { get; private set; }

    public bool HasPicture => NewPicture != null || AvatarUrl != null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsSaving { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    private string? ChangedName => DisplayName.Trim() is { Length: > 0 } name && name != _saved.DisplayName ? name : null;

    private bool IsPictureRemoved => _removePicture && _saved.AvatarUrl != null;

    /// <summary>Scales the picture the user picked.</summary>
    internal async Task ChoosePictureAsync(byte[] content)
    {
        ErrorText = null;
        try
        {
            NewPicture = await Task.Run(() => ImageShrinker.Shrink(content, PictureSize, PictureSize));
            _removePicture = false;
        }
        catch (InvalidDataException)
        {
            ErrorText = "That file isn't a picture.";
        }
    }

    internal void ReportError(string message) => ErrorText = message;

    [RelayCommand]
    private void RemovePicture()
    {
        _removePicture = true;
        NewPicture = null;
        OnPropertyChanged(nameof(AvatarUrl));
        OnPropertyChanged(nameof(HasPicture));
        SaveCommand.NotifyCanExecuteChanged();
    }

    private bool CanSave() => !IsSaving && !string.IsNullOrWhiteSpace(DisplayName) && (ChangedName != null || NewPicture != null || IsPictureRemoved);

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        IsSaving = true;
        ErrorText = null;
        try
        {
            if (ChangedName is { } name)
                await _session.SetDisplayNameAsync(name, _cancellationToken);
            if (NewPicture is { } picture)
                await _session.SetAvatarAsync(picture, _cancellationToken);
            else if (IsPictureRemoved)
                await _session.RemoveAvatarAsync(_cancellationToken);
            _onSaved();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorText = $"Couldn't save: {ex.Message}";
        }
        finally
        {
            IsSaving = false;
        }
    }
}

/// <summary>One attached email address or phone number on the Profile page.</summary>
public sealed partial class ContactAddressRowViewModel(ChatContactAddress contact, Action<ContactAddressRowViewModel> remove)
{
    public ChatContactAddress Contact => contact;

    public string Address => contact.Address;

    public string? KindLabel => contact.Kind switch
    {
        ChatContactKind.Phone => "Phone",
        ChatContactKind.Other => "Other",
        _ => null,
    };

    public bool HasKindLabel => KindLabel != null;

    [RelayCommand]
    private void Remove() => remove(this);
}
