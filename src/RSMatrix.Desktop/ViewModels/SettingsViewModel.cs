using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The settings dialog. Changes apply only when the user saves them.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly Action<SettingsDialogResult?> _onClosed;

    /// <param name="onClosed">Called with the new settings after Save, or null after Cancel.</param>
    public SettingsViewModel(AppearanceSettings appearance, int idleMinutes, bool playSound, bool openRoomsAtFirstUnread,
        IReadOnlyList<string> fontFamilies, Action<SettingsDialogResult?> onClosed, MessageFilterSettings? filters = null)
    {
        _onClosed = onClosed;
        PlaySound = playSound;
        OpenRoomsAtFirstUnread = openRoomsAtFirstUnread;
        IdleTime = IdleTimes.FirstOrDefault(t => t.Minutes == idleMinutes) ?? IdleTimes.First(t => t.Minutes == PresenceSettings.DefaultIdleMinutes);
        FontFamilies = fontFamilies.Contains(appearance.FontFamily) ? fontFamilies : [.. fontFamilies, appearance.FontFamily];
        Theme = Themes.FirstOrDefault(t => t.Value == appearance.Theme) ?? Themes[0];
        MessageLayout = appearance.MessageLayout;
        FontFamily = appearance.FontFamily;
        FontSize = appearance.FontSize;
        ShowRoomIcons = appearance.ShowRoomIcons;
        ShowRoomPreviews = appearance.ShowRoomPreviews;
        var normalizedFilters = (filters ?? new()).Normalized();
        FilterMode = normalizedFilters.Mode;
        foreach (var term in normalizedFilters.Terms)
            FilterTerms.Add(term);
        FilterTerms.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoFilterTerms));
    }

    public IReadOnlyList<ThemeOption> Themes { get; } =
    [
        new(ThemePreference.System, "Same as the system"),
        new(ThemePreference.Light, "Light"),
        new(ThemePreference.Dark, "Dark"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComfortableLayout), nameof(IsClassicLayout))]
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
    public partial ThemeOption Theme { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewFontFamily))]
    public partial string FontFamily { get; set; }

    [ObservableProperty]
    public partial double FontSize { get; set; }

    public FontFamily PreviewFontFamily => Appearance.ToFontFamily(FontFamily);

    [ObservableProperty]
    public partial bool ShowRoomIcons { get; set; }

    [ObservableProperty]
    public partial bool ShowRoomPreviews { get; set; }

    [ObservableProperty]
    public partial bool OpenRoomsAtFirstUnread { get; set; }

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
    [NotifyCanExecuteChangedFor(nameof(AddFilterTermCommand))]
    public partial string NewFilterTerm { get; set; } = "";

    public ObservableCollection<string> FilterTerms { get; } = [];

    public bool HasNoFilterTerms => FilterTerms.Count == 0;

    [RelayCommand(CanExecute = nameof(CanAddFilterTerm))]
    private void AddFilterTerm()
    {
        var term = NewFilterTerm.Trim();
        if (term.Length == 0)
            return;
        if (!FilterTerms.Any(existing => string.Equals(existing, term, StringComparison.OrdinalIgnoreCase)))
            FilterTerms.Add(term);
        NewFilterTerm = "";
    }

    private bool CanAddFilterTerm() => !string.IsNullOrWhiteSpace(NewFilterTerm);

    [RelayCommand]
    private void RemoveFilterTerm(string? term)
    {
        if (term != null)
            FilterTerms.Remove(term);
    }

    [RelayCommand]
    private void Save() => _onClosed(new SettingsDialogResult(new AppearanceSettings
    {
        Theme = Theme.Value,
        MessageLayout = MessageLayout,
        FontFamily = FontFamily,
        FontSize = FontSize,
        ShowRoomIcons = ShowRoomIcons,
        ShowRoomPreviews = ShowRoomPreviews,
    }, IdleTime.Minutes, PlaySound, OpenRoomsAtFirstUnread, new MessageFilterSettings
    {
        Mode = FilterMode,
        Terms = FilterTerms.ToList(),
    }.Normalized()));

    [RelayCommand]
    private void Cancel() => _onClosed(null);
}

public sealed record ThemeOption(ThemePreference Value, string Label);

public sealed record IdleTimeOption(int Minutes, string Label);

/// <param name="IdleMinutes">See <see cref="PresenceSettings.IdleMinutes"/>.</param>
/// <param name="PlaySound">See <see cref="AppSettings.PlaySound"/>.</param>
/// <param name="OpenRoomsAtFirstUnread">See <see cref="AppSettings.OpenRoomsAtFirstUnread"/>.</param>
/// <param name="Filters">See <see cref="AppSettings.Filters"/>.</param>
public sealed record SettingsDialogResult(AppearanceSettings Appearance, int IdleMinutes, bool PlaySound, bool OpenRoomsAtFirstUnread,
    MessageFilterSettings? Filters = null);
