using CommunityToolkit.Mvvm.ComponentModel;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>An option in a role or permission dropdown, pairing a Matrix power level with its readable label.</summary>
public sealed record PowerLevelOption(long Level, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One room member row on the Permissions page, with a role dropdown or fixed Creator label.</summary>
public sealed partial class MemberRoleRowViewModel : ObservableObject
{
    private readonly Action<MemberRoleRowViewModel, PowerLevelOption> _onSelect;
    private PowerLevelOption _savedOption;
    private PowerLevelOption _selectedOption;
    private bool _suppressSelection;

    public MemberRoleRowViewModel(ChatUser user, bool isInvited, bool isSelf, bool isCreator,
        IReadOnlyList<PowerLevelOption> options, PowerLevelOption currentOption, bool canChange,
        Action<MemberRoleRowViewModel, PowerLevelOption> onSelect)
    {
        User = user;
        IsInvited = isInvited;
        IsSelf = isSelf;
        IsCreator = isCreator;
        Options = options;
        _savedOption = currentOption;
        _selectedOption = currentOption;
        CanChange = canChange;
        _onSelect = onSelect;
    }

    public ChatUser User { get; }
    public bool IsInvited { get; }
    public bool IsSelf { get; }
    public bool IsCreator { get; }
    public IReadOnlyList<PowerLevelOption> Options { get; }
    public bool CanChange { get; }
    public long SavedLevel => _savedOption.Level;

    public string? TagText => (IsSelf, IsInvited) switch
    {
        (true, _) => "You",
        (_, true) => "Invited",
        _ => null,
    };

    public bool HasTag => TagText != null;

    public PowerLevelOption SelectedOption
    {
        get => _selectedOption;
        set
        {
            if (_suppressSelection || value == null || value.Level == _selectedOption.Level)
                return;
            _selectedOption = value;
            OnPropertyChanged();
            _onSelect(this, value);
        }
    }

    internal void Revert()
    {
        _suppressSelection = true;
        try
        {
            _selectedOption = _savedOption;
            OnPropertyChanged(nameof(SelectedOption));
        }
        finally
        {
            _suppressSelection = false;
        }
    }
}

/// <summary>One action row on the Permissions page (e.g. "Send messages", "Ban people").</summary>
public sealed partial class PermissionRowViewModel : ObservableObject
{
    private readonly Action<PermissionRowViewModel, PowerLevelOption> _onSelect;
    private readonly Func<ChatPowerLevels, long, ChatPowerLevels> _apply;
    private PowerLevelOption _savedOption;
    private PowerLevelOption _selectedOption;
    private bool _suppressSelection;

    public PermissionRowViewModel(string title, IReadOnlyList<PowerLevelOption> options, PowerLevelOption currentOption,
        bool canChange, Func<ChatPowerLevels, long, ChatPowerLevels> apply,
        Action<PermissionRowViewModel, PowerLevelOption> onSelect)
    {
        Title = title;
        Options = options;
        _savedOption = currentOption;
        _selectedOption = currentOption;
        CanChange = canChange;
        _apply = apply;
        _onSelect = onSelect;
    }

    public string Title { get; }
    public IReadOnlyList<PowerLevelOption> Options { get; }
    public bool CanChange { get; }
    public long SavedLevel => _savedOption.Level;

    public PowerLevelOption SelectedOption
    {
        get => _selectedOption;
        set
        {
            if (_suppressSelection || value == null || value.Level == _selectedOption.Level)
                return;
            _selectedOption = value;
            OnPropertyChanged();
            _onSelect(this, value);
        }
    }

    internal ChatPowerLevels Apply(ChatPowerLevels current, long newLevel) => _apply(current, newLevel);

    internal void Revert()
    {
        _suppressSelection = true;
        try
        {
            _selectedOption = _savedOption;
            OnPropertyChanged(nameof(SelectedOption));
        }
        finally
        {
            _suppressSelection = false;
        }
    }
}

/// <summary>The Permissions page in Room settings: member roles and who can perform each room or space action.</summary>
public sealed partial class RoomPermissionsViewModel : ObservableObject
{
    private const long MemberLevel = 0;
    private const long ModeratorLevel = 50;
    private const long AdminLevel = 100;

    private readonly ChatViewModel _chat;
    private readonly RoomViewModel _room;
    private readonly bool _isSpace;
    private IReadOnlyList<ChatMember> _members = [];
    private ChatPowerLevels _powerLevels = new();

    public RoomPermissionsViewModel(ChatViewModel chat, RoomViewModel room, bool isSpace)
    {
        _chat = chat;
        _room = room;
        _isSpace = isSpace;
    }

    public bool CanEdit => _room.Permissions.ChangePowerLevels;
    public bool ShowMessagesSection => !_isSpace;
    public string DetailsSectionTitle => _isSpace ? "Space details" : "Room details";
    public string ReadOnlyNote => _isSpace
        ? "Your role in this space doesn't allow changing permissions."
        : "Your role in this room doesn't allow changing permissions.";

    [ObservableProperty]
    public partial bool IsSaving { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<MemberRoleRowViewModel> Members { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<PermissionRowViewModel> MessagePermissions { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<PermissionRowViewModel> MemberPermissions { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<PermissionRowViewModel> DetailPermissions { get; private set; } = [];

    internal void Load(IReadOnlyList<ChatMember> members)
    {
        _members = members;
        Refresh();
    }

    internal void Refresh()
    {
        _powerLevels = _chat.Session.GetPowerLevels(_room.RoomId);
        OnPropertyChanged(nameof(CanEdit));
        Rebuild();
    }

    private void Rebuild()
    {
        var ownId = _chat.CurrentUser.UserId;
        var ownLevel = _powerLevels.GetLevel(ownId);
        var canEdit = _room.Permissions.ChangePowerLevels;

        Members = _members
            .OrderByDescending(m => _powerLevels.Creators.Contains(m.User.UserId))
            .ThenByDescending(m => _powerLevels.GetLevel(m.User.UserId))
            .ThenBy(m => m.IsInvited)
            .ThenBy(m => m.User.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(m => BuildMemberRow(m, ownId, ownLevel, canEdit))
            .ToList();

        var sendMessagesLevel = _powerLevels.GetEventLevel(_room.IsEncrypted ? "m.room.encrypted" : "m.room.message", isState: false);
        MessagePermissions = _isSpace
            ? []
            : [
                BuildPermissionRow("Send messages", sendMessagesLevel, ownLevel, canEdit, SetSendMessages),
                BuildPermissionRow("Delete messages", _powerLevels.Redact, ownLevel, canEdit, (pl, level) => pl with { Redact = level }),
                BuildPermissionRow("Pin messages", _powerLevels.GetEventLevel("m.room.pinned_events", isState: true), ownLevel, canEdit,
                    (pl, level) => WithEventLevel(pl, "m.room.pinned_events", level)),
                BuildPermissionRow("Notify @room", _powerLevels.RoomNotification, ownLevel, canEdit, (pl, level) => pl with { RoomNotification = level }),
            ];

        MemberPermissions =
        [
            BuildPermissionRow("Invite people", _powerLevels.Invite, ownLevel, canEdit, (pl, level) => pl with { Invite = level }),
            BuildPermissionRow("Remove people", _powerLevels.Kick, ownLevel, canEdit, (pl, level) => pl with { Kick = level }),
            BuildPermissionRow("Ban people", _powerLevels.Ban, ownLevel, canEdit, (pl, level) => pl with { Ban = level }),
        ];

        var details = new List<PermissionRowViewModel>();
        if (_isSpace)
        {
            details.Add(BuildPermissionRow("Manage rooms", _powerLevels.GetEventLevel("m.space.child", isState: true), ownLevel, canEdit,
                (pl, level) => WithEventLevel(pl, "m.space.child", level)));
        }
        details.Add(BuildPermissionRow("Change name", _powerLevels.GetEventLevel("m.room.name", isState: true), ownLevel, canEdit,
            (pl, level) => WithEventLevel(pl, "m.room.name", level)));
        details.Add(BuildPermissionRow("Change topic", _powerLevels.GetEventLevel("m.room.topic", isState: true), ownLevel, canEdit,
            (pl, level) => WithEventLevel(pl, "m.room.topic", level)));
        details.Add(BuildPermissionRow("Change picture", _powerLevels.GetEventLevel("m.room.avatar", isState: true), ownLevel, canEdit,
            (pl, level) => WithEventLevel(pl, "m.room.avatar", level)));
        DetailPermissions = details;
    }

    private MemberRoleRowViewModel BuildMemberRow(ChatMember member, string ownId, long ownLevel, bool canEdit)
    {
        var userId = member.User.UserId;
        var isCreator = _powerLevels.Creators.Contains(userId);
        var isSelf = string.Equals(userId, ownId, StringComparison.Ordinal);
        var level = isCreator ? long.MaxValue : _powerLevels.GetLevel(userId);
        var canChange = !isCreator && canEdit && (isSelf ? level > MemberLevel : level < ownLevel);
        var maxSelectable = isSelf ? level : ownLevel;
        var (options, current) = BuildOptions(level, maxSelectable);
        return new MemberRoleRowViewModel(member.User, member.IsInvited, isSelf, isCreator, options, current, canChange, OnMemberRoleSelected);
    }

    private PermissionRowViewModel BuildPermissionRow(string title, long currentLevel, long ownLevel, bool canEdit,
        Func<ChatPowerLevels, long, ChatPowerLevels> apply)
    {
        var canChange = canEdit && currentLevel <= ownLevel;
        var (options, current) = BuildOptions(currentLevel, ownLevel);
        return new PermissionRowViewModel(title, options, current, canChange, apply, OnPermissionSelected);
    }

    private void OnMemberRoleSelected(MemberRoleRowViewModel row, PowerLevelOption option)
    {
        var ownLevel = _powerLevels.GetLevel(_chat.CurrentUser.UserId);
        if (row.IsSelf)
        {
            var adminThreshold = _powerLevels.GetEventLevel("m.room.power_levels", isState: true);
            var otherAdminExists = _members.Any(m => !m.IsInvited
                && !string.Equals(m.User.UserId, row.User.UserId, StringComparison.Ordinal)
                && _powerLevels.GetLevel(m.User.UserId) >= adminThreshold);
            var place = _isSpace ? "space" : "room";
            var warning = option.Level < adminThreshold && !otherAdminExists
                ? $"You are the only admin in this {place}. Nobody will be able to change permissions after this."
                : null;
            _chat.Ask(new QuestionViewModel(
                "Demote yourself?",
                $"You are changing your role to {option.Label}. You won't be able to undo this yourself.",
                [
                    new QuestionChoice("Cancel", () => { row.Revert(); return Task.CompletedTask; }),
                    new QuestionChoice("Demote", () => ApplyMemberRoleAsync(row, option.Level), IsAccent: true),
                ],
                warning: warning));
            return;
        }

        if (option.Level >= ownLevel)
        {
            var title = option.Level == AdminLevel
                ? $"Make {row.User.DisplayName} an admin?"
                : $"Promote {row.User.DisplayName}?";
            _chat.Ask(new QuestionViewModel(
                title,
                $"You won't be able to demote {row.User.DisplayName} later because they will have the same level as you.",
                [
                    new QuestionChoice("Cancel", () => { row.Revert(); return Task.CompletedTask; }),
                    new QuestionChoice("Confirm", () => ApplyMemberRoleAsync(row, option.Level), IsAccent: true),
                ]));
            return;
        }

        _ = ApplyMemberRoleAsync(row, option.Level);
    }

    internal async Task ApplyMemberRoleAsync(MemberRoleRowViewModel row, long newLevel)
    {
        var users = new Dictionary<string, long>(_powerLevels.Users, StringComparer.Ordinal);
        if (newLevel == _powerLevels.UsersDefault)
            users.Remove(row.User.UserId);
        else
            users[row.User.UserId] = newLevel;
        await SaveAsync(_powerLevels with { Users = users }, row.Revert);
    }

    private void OnPermissionSelected(PermissionRowViewModel row, PowerLevelOption option)
        => _ = ApplyPermissionAsync(row, option.Level);

    internal async Task ApplyPermissionAsync(PermissionRowViewModel row, long newLevel)
        => await SaveAsync(row.Apply(_powerLevels, newLevel), row.Revert);

    private async Task SaveAsync(ChatPowerLevels updated, Action revert)
    {
        if (IsSaving)
        {
            revert();
            return;
        }
        IsSaving = true;
        ErrorText = null;
        try
        {
            await _chat.Session.SetPowerLevelsAsync(_room.RoomId, updated, _chat.Lifetime);
            _powerLevels = updated;
            Rebuild();
        }
        catch (OperationCanceledException) when (_chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Saving permissions failed: {ex.Message}";
            revert();
        }
        finally
        {
            IsSaving = false;
        }
    }

    private static ChatPowerLevels SetSendMessages(ChatPowerLevels powerLevels, long level)
    {
        var updated = powerLevels with { EventsDefault = level };
        if (powerLevels.Events.ContainsKey("m.room.message") || powerLevels.Events.ContainsKey("m.room.encrypted"))
        {
            var events = new Dictionary<string, long>(powerLevels.Events, StringComparer.Ordinal);
            if (events.ContainsKey("m.room.message"))
                events["m.room.message"] = level;
            if (events.ContainsKey("m.room.encrypted"))
                events["m.room.encrypted"] = level;
            updated = updated with { Events = events };
        }
        return updated;
    }

    private static ChatPowerLevels WithEventLevel(ChatPowerLevels powerLevels, string eventType, long level)
    {
        var events = new Dictionary<string, long>(powerLevels.Events, StringComparer.Ordinal)
        {
            [eventType] = level,
        };
        return powerLevels with { Events = events };
    }

    private static (IReadOnlyList<PowerLevelOption> Options, PowerLevelOption Current) BuildOptions(long currentLevel, long maxSelectable)
    {
        var options = new List<PowerLevelOption> { new(MemberLevel, "Member") };
        if (maxSelectable >= ModeratorLevel)
            options.Add(new(ModeratorLevel, "Moderator"));
        if (maxSelectable >= AdminLevel)
            options.Add(new(AdminLevel, "Admin"));

        var current = options.FirstOrDefault(o => o.Level == currentLevel);
        if (current == null)
        {
            current = new PowerLevelOption(currentLevel, LabelFor(currentLevel));
            var index = options.FindIndex(o => o.Level > currentLevel);
            if (index < 0)
                options.Add(current);
            else
                options.Insert(index, current);
        }
        return (options, current);
    }

    private static string LabelFor(long level) => level switch
    {
        MemberLevel => "Member",
        ModeratorLevel => "Moderator",
        AdminLevel => "Admin",
        _ => $"Custom ({level})",
    };
}
