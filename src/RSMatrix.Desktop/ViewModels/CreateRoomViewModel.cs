using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Dialog for creating a private or public room with optional topic, address, directory listing and invites.</summary>
public sealed partial class CreateRoomViewModel : ObservableObject
{
    private readonly IChatSession _session;
    private readonly CancellationToken _cancellationToken;
    private readonly Action<string> _onCreated;
    private readonly Action _close;

    public CreateRoomViewModel(IChatSession session, CancellationToken cancellationToken, Action<string> onCreated, Action close)
    {
        _session = session;
        _cancellationToken = cancellationToken;
        _onCreated = onCreated;
        _close = close;
    }

    public string ServerDomain => _session.ServerDomain;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Topic { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPrivate))]
    public partial bool IsPublic { get; set; }

    public bool IsPrivate
    {
        get => !IsPublic;
        set
        {
            if (value)
                IsPublic = false;
        }
    }

    [ObservableProperty]
    public partial string AliasLocalpart { get; set; } = "";

    [ObservableProperty]
    public partial bool ListInDirectory { get; set; }

    [ObservableProperty]
    public partial string InviteUsersText { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial bool IsCreating { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    private bool CanCreate() => !IsCreating && !string.IsNullOrWhiteSpace(Name);

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync()
    {
        ErrorText = null;
        var name = Name.Trim();
        string? alias = null;
        if (IsPublic && !string.IsNullOrWhiteSpace(AliasLocalpart))
        {
            alias = AliasLocalpart.Trim();
            if (alias.IndexOfAny(['#', ':']) >= 0)
            {
                ErrorText = "Enter only the address name, without # or server.";
                return;
            }
        }

        List<string>? invites = null;
        if (!string.IsNullOrWhiteSpace(InviteUsersText))
        {
            invites = InviteUsersText.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (invites.Any(id => !id.StartsWith('@') || id.IndexOf(':') <= 1 || id.EndsWith(':')))
            {
                ErrorText = "Enter full Matrix IDs like @alice:example.org.";
                return;
            }
        }

        IsCreating = true;
        try
        {
            var request = new CreateRoomRequest(
                Name: name,
                Topic: string.IsNullOrWhiteSpace(Topic) ? null : Topic.Trim(),
                IsPublic: IsPublic,
                AliasLocalpart: alias,
                ListInDirectory: IsPublic && ListInDirectory,
                InviteUserIds: invites);
            var roomId = await _session.CreateRoomAsync(request, _cancellationToken);
            _close();
            _onCreated(roomId);
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsCreating = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _close();
}
