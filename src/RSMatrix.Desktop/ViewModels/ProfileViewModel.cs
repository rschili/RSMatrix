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
    private bool _removePicture;

    public ProfileViewModel(IChatSession session, CancellationToken cancellationToken, Action onSaved,
        Action? openChangePassword = null)
    {
        _session = session;
        _saved = session.CurrentUser;
        _cancellationToken = cancellationToken;
        _onSaved = onSaved;
        _openChangePassword = openChangePassword;
        DisplayName = _saved.DisplayName;
    }

    public string UserId => _saved.UserId;

    public bool CanChangePassword => _session.CanChangePassword && _openChangePassword != null;

    [RelayCommand]
    private void ChangePassword() => _openChangePassword?.Invoke();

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
