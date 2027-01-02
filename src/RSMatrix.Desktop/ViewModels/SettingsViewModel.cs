using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The settings dialog. Theme changes preview while it is open.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly Action<SettingsDialogResult?> _onClosed;

    /// <param name="onClosed">Called with the new settings after Save, or null after Cancel.</param>
    public SettingsViewModel(AppearanceSettings appearance, int idleMinutes, bool playSound, bool openRoomsAtFirstUnread,
        IReadOnlyList<string> fontFamilies, Action<SettingsDialogResult?> onClosed, MessageFilterSettings? filters = null,
        SoundOption? sound = null, SoundOption? customSound = null)
    {
        _onClosed = onClosed;
        PlaySound = playSound;
        if (customSound != null)
            Sounds.Add(customSound);
        Sound = sound ?? SoundOption.Default;
        OpenRoomsAtFirstUnread = openRoomsAtFirstUnread;
        IdleTime = IdleTimes.FirstOrDefault(t => t.Minutes == idleMinutes) ?? IdleTimes.First(t => t.Minutes == PresenceSettings.DefaultIdleMinutes);
        FontFamilies = fontFamilies.Contains(appearance.FontFamily) ? fontFamilies : [.. fontFamilies, appearance.FontFamily];
        WhenSystemIsLight = Themes.Single(t => t.Value == appearance.WhenSystemIsLight);
        WhenSystemIsDark = Themes.Single(t => t.Value == appearance.WhenSystemIsDark);
        MessageLayout = appearance.MessageLayout;
        FontFamily = appearance.FontFamily;
        FontSize = appearance.FontSize;
        SenderNameOffset = appearance.SenderNameOffset;
        TimestampOffset = appearance.TimestampOffset;
        ShowTimestamps = appearance.ShowTimestamps;
        ShowRoomIcons = appearance.ShowRoomIcons;
        ShowRoomPreviews = appearance.ShowRoomPreviews;
        var normalizedFilters = (filters ?? new()).Normalized();
        FilterMode = normalizedFilters.Mode;
        foreach (var rule in normalizedFilters.Rules)
            FilterRules.Add(rule);
        FilterRules.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoFilterRules));
    }

    public IReadOnlyList<ThemeOption> Themes => ThemeOption.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComfortableLayout), nameof(IsClassicLayout), nameof(PreviewTimestampSize))]
    public partial MessageLayout MessageLayout { get; set; }

    // For radio buttons: checking one selects its layout, unchecking does nothing.
    public bool IsComfortableLayout
    {
        get => MessageLayout == MessageLayout.Comfortable;
        set
        {
            if (value)
                MessageLayout = MessageLayout.Comfortable;
        }
    }

    public bool IsClassicLayout
    {
        get => MessageLayout == MessageLayout.Classic;
        set
        {
            if (value)
                MessageLayout = MessageLayout.Classic;
        }
    }

    public IReadOnlyList<string> FontFamilies { get; }

    public IReadOnlyList<double> FontSizes => AppearanceSettings.FontSizes;

    [ObservableProperty]
    public partial ThemeOption WhenSystemIsLight { get; set; }

    [ObservableProperty]
    public partial ThemeOption WhenSystemIsDark { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewFontFamily))]
    public partial string FontFamily { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewSenderNameSize), nameof(PreviewTimestampSize))]
    public partial double FontSize { get; set; }

    public IReadOnlyList<int> FontOffsets => AppearanceSettings.FontOffsets;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewSenderNameSize))]
    public partial int SenderNameOffset { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewTimestampSize))]
    public partial int TimestampOffset { get; set; }

    [ObservableProperty]
    public partial bool ShowTimestamps { get; set; }

    public double PreviewSenderNameSize => Appearance.MessageFontSize(FontSize, SenderNameOffset);
    public double PreviewTimestampSize => Appearance.MessageFontSize(FontSize, TimestampOffset, IsClassicLayout ? AppearanceSettings.DefaultFontSize : 12);

    public FontFamily PreviewFontFamily => Appearance.ToFontFamily(FontFamily);

    [ObservableProperty]
    public partial bool ShowRoomIcons { get; set; }

    [ObservableProperty]
    public partial bool ShowRoomPreviews { get; set; }

    [ObservableProperty]
    public partial bool OpenRoomsAtFirstUnread { get; set; }

    [ObservableProperty]
    public partial bool SeparateChatWindows { get; set; }

    [ObservableProperty]
    public partial bool OpenWindowOnNotification { get; set; }

    [ObservableProperty]
    public partial bool FocusWindowOnNotification { get; set; }

    public IReadOnlyList<IdleTimeOption> IdleTimes { get; } = PresenceSettings.IdleMinuteChoices
        .Select(minutes => new IdleTimeOption(minutes, minutes switch
        {
            0 => "Never",
            1 => "1 minute",
            60 => "1 hour",
            _ => $"{minutes} minutes",
        }))
        .ToList();

    [ObservableProperty]
    public partial IdleTimeOption IdleTime { get; set; }

    [ObservableProperty]
    public partial bool PlaySound { get; set; }

    public ObservableCollection<SoundOption> Sounds { get; } = new(SoundOption.BuiltIn);

    [ObservableProperty]
    public partial SoundOption Sound { get; set; }

    partial void OnSoundChanged(SoundOption value) => SoundError = null;

    [ObservableProperty]
    public partial string? SoundError { get; internal set; }

    internal void SelectCustomSound(byte[] audio)
    {
        if (Sounds[^1].CustomAudio != null)
            Sounds.RemoveAt(Sounds.Count - 1);
        var custom = new SoundOption(audio);
        Sounds.Add(custom);
        Sound = custom;
    }

    [RelayCommand]
    private async Task PreviewSoundAsync()
    {
        SoundError = null;
        var sound = Sound;
        if (!await NotificationSound.PlayAsync(sound) && Sound == sound)
            SoundError = "Could not play the sound. Check your audio output.";
    }

    [ObservableProperty]
    public partial bool CheckForUpdates { get; set; } = true;

    public Troubleshooting Troubleshooting { get; init; } = new();

    [ObservableProperty]
    public partial bool ShowIssueWarnings { get; set; }

    public string LogDirectory { get; init; } = "";

    public bool Verbose { get; init; }

    public int? DebugLoggingStartsRemaining { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DebugLoggingDuration))]
    public partial bool DebugLogging { get; set; }

    public string DebugLoggingDuration => (DebugLogging, DebugLoggingStartsRemaining) switch
    {
        (false, not null) when Verbose => "Debug logging will turn off the next time you start RSMatrix.",
        (false, not null) => "Debug logging will turn off when you save changes.",
        (true, 0) => "Debug logging turns off when you close RSMatrix.",
        (true, 1) => "Debug logging stays on for this run and the next time you start RSMatrix.",
        _ => "When enabled, debug logging stays on for this run and the next two times you start RSMatrix.",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCollapseFilterMode), nameof(IsHideFilterMode), nameof(IsOffFilterMode))]
    public partial MessageFilterMode FilterMode { get; set; }

    public bool IsCollapseFilterMode
    {
        get => FilterMode == MessageFilterMode.Collapse;
        set { if (value) FilterMode = MessageFilterMode.Collapse; }
    }

    public bool IsHideFilterMode
    {
        get => FilterMode == MessageFilterMode.Hide;
        set { if (value) FilterMode = MessageFilterMode.Hide; }
    }

    public bool IsOffFilterMode
    {
        get => FilterMode == MessageFilterMode.Off;
        set { if (value) FilterMode = MessageFilterMode.Off; }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddFilterRuleCommand))]
    public partial string NewFilterTerm { get; set; } = "";

    partial void OnNewFilterTermChanged(string value) => FilterError = null;

    [ObservableProperty]
    public partial string NewFilterUserId { get; set; } = "";

    partial void OnNewFilterUserIdChanged(string value) => FilterError = null;

    [ObservableProperty]
    public partial string? FilterError { get; private set; }

    public ObservableCollection<MessageFilterRule> FilterRules { get; } = [];

    public bool HasNoFilterRules => FilterRules.Count == 0;

    [RelayCommand(CanExecute = nameof(CanAddFilterRule))]
    private void AddFilterRule()
    {
        var term = NewFilterTerm.Trim();
        if (term.Length == 0)
            return;
        if (!MessageFilterSettings.TryNormalizeUserId(NewFilterUserId, out var userId))
        {
            FilterError = "Enter a full Matrix ID, like @alice:example.org.";
            return;
        }
        FilterError = null;
        if (!FilterRules.Any(existing =>
                string.Equals(existing.Term, term, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.UserId, userId, StringComparison.Ordinal)))
            FilterRules.Add(new MessageFilterRule(term, userId));
        NewFilterTerm = "";
        NewFilterUserId = "";
    }

    private bool CanAddFilterRule() => !string.IsNullOrWhiteSpace(NewFilterTerm);

    [RelayCommand]
    private void RemoveFilterRule(MessageFilterRule? rule)
    {
        if (rule != null)
            FilterRules.Remove(rule);
    }

    [RelayCommand]
    private void Save() => _onClosed(new SettingsDialogResult(new AppearanceSettings
    {
        WhenSystemIsLight = WhenSystemIsLight.Value,
        WhenSystemIsDark = WhenSystemIsDark.Value,
        MessageLayout = MessageLayout,
        FontFamily = FontFamily,
        FontSize = FontSize,
        SenderNameOffset = SenderNameOffset,
        TimestampOffset = TimestampOffset,
        ShowTimestamps = ShowTimestamps,
        ShowRoomIcons = ShowRoomIcons,
        ShowRoomPreviews = ShowRoomPreviews,
    }, IdleTime.Minutes, PlaySound, OpenRoomsAtFirstUnread, new MessageFilterSettings
    {
        Mode = FilterMode,
        Rules = FilterRules.ToList(),
    }.Normalized(), DebugLogging, ShowIssueWarnings, CheckForUpdates, SeparateChatWindows,
        OpenWindowOnNotification, FocusWindowOnNotification) { Sound = Sound });

    [RelayCommand]
    private void Cancel() => _onClosed(null);
}

public sealed record ThemeOption(AppTheme Value, string Label)
{
    public static IReadOnlyList<ThemeOption> All { get; } =
    [
        new(AppTheme.Dark, "Dark"),
        new(AppTheme.WarmGrey, "Warm Grey"),
        new(AppTheme.LightGrey, "Light Grey"),
        new(AppTheme.Light, "Light"),
    ];

    // A distinct variant makes the scope refresh resources even when previewing the current theme.
    public ThemeVariant PreviewVariant { get; } = new($"{Value}Preview", AppThemes.Variant(Value));
}

public sealed record IdleTimeOption(int Minutes, string Label);

/// <param name="IdleMinutes">See <see cref="PresenceSettings.IdleMinutes"/>.</param>
/// <param name="PlaySound">See <see cref="AppSettings.PlaySound"/>.</param>
/// <param name="OpenRoomsAtFirstUnread">See <see cref="AppSettings.OpenRoomsAtFirstUnread"/>.</param>
/// <param name="Filters">See <see cref="AppSettings.Filters"/>.</param>
/// <param name="DebugLogging">The saved preference, independent of <c>--verbose</c>.</param>
/// <param name="ShowIssueWarnings">See <see cref="AppSettings.ShowIssueWarnings"/>.</param>
/// <param name="CheckForUpdates">See <see cref="AppSettings.CheckForUpdates"/>.</param>
/// <param name="SeparateChatWindows">See <see cref="AppSettings.SeparateChatWindows"/>.</param>
public sealed record SettingsDialogResult(AppearanceSettings Appearance, int IdleMinutes, bool PlaySound, bool OpenRoomsAtFirstUnread,
    MessageFilterSettings? Filters = null, bool DebugLogging = false, bool ShowIssueWarnings = false, bool CheckForUpdates = true,
    bool SeparateChatWindows = false, bool OpenWindowOnNotification = false, bool FocusWindowOnNotification = false)
{
    public SoundOption Sound { get; init; } = SoundOption.Default;
}
