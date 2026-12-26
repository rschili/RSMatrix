using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>
/// Dialog for creating a room (private, restricted to a space's members, or public) or a space / subspace, with
/// optional topic, address, directory listing and invites.
/// </summary>
public sealed partial class CreateRoomViewModel : ObservableObject
{
    private readonly IChatSession _session;
    private readonly CancellationToken _cancellationToken;
    private readonly Action<string> _onCreated;
    private readonly Action _close;
    private readonly string? _parentSpaceId;
    private readonly string? _restrictedSpaceId;

    public CreateRoomViewModel(IChatSession session, CancellationToken cancellationToken, Action<string> onCreated, Action close,
        bool isSpace = false, string? parentSpaceId = null, string? parentSpaceName = null,
        string? restrictedSpaceId = null, string? restrictedSpaceName = null)
    {
        _session = session;
        _cancellationToken = cancellationToken;
        _onCreated = onCreated;
        _close = close;
        IsSpace = isSpace;
        _parentSpaceId = parentSpaceId;
        ParentSpaceName = parentSpaceName;
        _restrictedSpaceId = isSpace ? null : (restrictedSpaceId ?? parentSpaceId);
        RestrictedSpaceName = isSpace ? null : (restrictedSpaceName ?? parentSpaceName);
        if (HasSpaceMembersOption)
            _access = CreateAccessMode.SpaceMembers;
    }

    private enum CreateAccessMode { Private, SpaceMembers, Public }

    private CreateAccessMode _access = CreateAccessMode.Private;

    public bool IsSpace { get; }
    public string? ParentSpaceName { get; }
    public bool HasParentSpace => !string.IsNullOrEmpty(ParentSpaceName);
    public string? RestrictedSpaceName { get; }
    public bool HasSpaceMembersOption => !IsSpace && !string.IsNullOrEmpty(_restrictedSpaceId);

    public string DialogTitle => IsSpace
        ? (HasParentSpace ? "Create a subspace" : "Create a space")
        : "Create a room";

    public string ParentSpaceNote => IsSpace
        ? $"Inside {ParentSpaceName}"
        : $"In space: {ParentSpaceName}";

    public string NamePlaceholder => IsSpace ? "e.g. Engineering" : "e.g. Design";
    public string AddressLabel => IsSpace ? "Space address" : "Room address";
    public string CreateButtonText => IsSpace ? "Create space" : "Create room";
    public string SpaceMembersLabel => $"Space members (anyone in {RestrictedSpaceName} can join)";

    public string ServerDomain => _session.Client.CurrentUser.UserId.Domain.ToString();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Topic { get; set; } = "";

    public bool IsPrivate
    {
        get => _access == CreateAccessMode.Private;
        set
        {
            if (value)
                SetAccess(CreateAccessMode.Private);
        }
    }

    public bool IsSpaceMembers
    {
        get => _access == CreateAccessMode.SpaceMembers;
        set
        {
            if (value)
                SetAccess(CreateAccessMode.SpaceMembers);
        }
    }

    public bool IsPublic
    {
        get => _access == CreateAccessMode.Public;
        set
        {
            if (value)
                SetAccess(CreateAccessMode.Public);
            else if (_access == CreateAccessMode.Public)
                SetAccess(CreateAccessMode.Private);
        }
    }

    public bool ShowEncryptionOption => !IsSpace && !IsPublic;

    [ObservableProperty]
    public partial bool IsEncrypted { get; set; } = true;

    private void SetAccess(CreateAccessMode mode)
    {
        if (_access == mode)
            return;
        _access = mode;
        OnPropertyChanged(nameof(IsPrivate));
        OnPropertyChanged(nameof(IsSpaceMembers));
        OnPropertyChanged(nameof(IsPublic));
        OnPropertyChanged(nameof(ShowEncryptionOption));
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
            string createdId;
            if (IsSpace)
            {
                var request = new CreateSpaceRequest(
                    Name: name,
                    Topic: string.IsNullOrWhiteSpace(Topic) ? null : Topic.Trim(),
                    IsPublic: IsPublic,
                    AliasLocalpart: alias,
                    ListInDirectory: IsPublic && ListInDirectory,
                    InviteUserIds: invites,
                    ParentSpaceId: _parentSpaceId);
                createdId = await _session.CreateSpaceAsync(request, _cancellationToken);
            }
            else
            {
                var joinRule = _access == CreateAccessMode.SpaceMembers ? JoinRule.Restricted : (JoinRule?)null;
                IReadOnlyList<string>? allowed = _access == CreateAccessMode.SpaceMembers && _restrictedSpaceId != null
                    ? [_restrictedSpaceId]
                    : null;
                var request = new CreateRoomRequest(
                    Name: name,
                    Topic: string.IsNullOrWhiteSpace(Topic) ? null : Topic.Trim(),
                    IsPublic: IsPublic,
                    AliasLocalpart: alias,
                    ListInDirectory: IsPublic && ListInDirectory,
                    InviteUserIds: invites,
                    JoinRule: joinRule,
                    AllowedRoomIds: allowed,
                    ParentSpaceId: _parentSpaceId,
                    IsEncrypted: !IsPublic && IsEncrypted);
                createdId = await _session.CreateRoomAsync(request, _cancellationToken);
            }
            _close();
            _onCreated(createdId);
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
