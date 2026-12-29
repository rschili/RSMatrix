using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>Dialog for creating a room or space, optionally inside another space.</summary>
public sealed partial class CreateRoomViewModel(MatrixClient client, CancellationToken cancellationToken,
    Action<string> onCreated, Action close, bool isSpace = false, Room? parent = null, Room? root = null) : ObservableObject
{
    private readonly Room? _restrictedSpace = isSpace ? null : root ?? parent;
    private JoinRule _joinRule = !isSpace && (root ?? parent) != null ? JoinRule.Restricted : JoinRule.Invite;

    public bool IsSpace { get; } = isSpace;
    public bool HasParentSpace => parent != null;
    public bool HasSpaceMembersOption => _restrictedSpace != null;

    public string DialogTitle => IsSpace
        ? (HasParentSpace ? "Create a subspace" : "Create a space")
        : "Create a room";

    public string ParentSpaceNote => IsSpace
        ? $"Inside {parent?.DisplayName}"
        : $"In space: {parent?.DisplayName}";

    public string NamePlaceholder => IsSpace ? "e.g. Engineering" : "e.g. Design";
    public string AddressLabel => IsSpace ? "Space address" : "Room address";
    public string CreateButtonText => IsSpace ? "Create space" : "Create room";
    public string SpaceMembersLabel => $"Space members (anyone in {_restrictedSpace?.DisplayName} can join)";

    public string AccountId => client.CurrentUser.UserId.Full;
    public string ServerDomain => client.CurrentUser.UserId.Domain.ToString();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Topic { get; set; } = "";

    public bool IsPrivate
    {
        get => _joinRule == JoinRule.Invite;
        set
        {
            if (value)
                SetAccess(JoinRule.Invite);
        }
    }

    public bool IsSpaceMembers
    {
        get => _joinRule == JoinRule.Restricted;
        set
        {
            if (value && HasSpaceMembersOption)
                SetAccess(JoinRule.Restricted);
        }
    }

    public bool IsKnock
    {
        get => _joinRule == JoinRule.Knock;
        set
        {
            if (value)
                SetAccess(JoinRule.Knock);
        }
    }

    public bool IsPublic
    {
        get => _joinRule == JoinRule.Public;
        set
        {
            if (value)
                SetAccess(JoinRule.Public);
        }
    }

    public bool ShowEncryptionOption => !IsSpace && !IsPublic;
    public bool ShowAddressOptions => IsPublic || IsKnock;

    [ObservableProperty]
    public partial bool IsEncrypted { get; set; }

    private void SetAccess(JoinRule rule)
    {
        if (_joinRule == rule)
            return;
        _joinRule = rule;
        OnPropertyChanged(nameof(IsPrivate));
        OnPropertyChanged(nameof(IsSpaceMembers));
        OnPropertyChanged(nameof(IsKnock));
        OnPropertyChanged(nameof(IsPublic));
        OnPropertyChanged(nameof(ShowEncryptionOption));
        OnPropertyChanged(nameof(ShowAddressOptions));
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
        var alias = ShowAddressOptions && !string.IsNullOrWhiteSpace(AliasLocalpart) ? AliasLocalpart.Trim() : null;
        if (alias != null && alias.IndexOfAny(['#', ':']) >= 0)
        {
            ErrorText = "Enter only the address name, without # or server.";
            return;
        }

        List<MatrixId> invites = [];
        var users = (InviteUsersText ?? "").Split([',', ';', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var user in users.Distinct(StringComparer.Ordinal))
        {
            if (!UserId.TryParse(user, out var id) || id == null)
            {
                ErrorText = "Enter full Matrix IDs like @alice:example.org.";
                return;
            }
            invites.Add(id);
        }

        IsCreating = true;
        try
        {
            var name = Name.Trim();
            var topic = Topic?.Trim();
            var listed = ShowAddressOptions && ListInDirectory;
            var room = IsSpace
                ? await client.CreateSpaceAsync(name, topic, invites, alias, _joinRule, listInDirectory: listed,
                    cancellationToken: cancellationToken)
                : await client.CreateRoomAsync(name, topic, invites, alias, _joinRule, encrypted: !IsPublic && IsEncrypted,
                    listInDirectory: listed, allowedRoomIds: IsSpaceMembers ? [_restrictedSpace!.RoomId] : null,
                    cancellationToken: cancellationToken);
            if (parent != null)
                await parent.AddChildAsync(room.RoomId, cancellationToken: cancellationToken);
            close();
            onCreated(room.RoomId.Full);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (MatrixResponseException ex) when (ex.ErrorCode == "M_ROOM_IN_USE")
        {
            ErrorText = "That room address is already taken.";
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
    private void Cancel() => close();
}
