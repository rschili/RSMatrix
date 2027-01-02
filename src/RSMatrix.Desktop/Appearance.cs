using Avalonia;
using Avalonia.Media;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop;

/// <summary>
/// Puts the appearance settings into the application resources. Views read them through
/// <c>DynamicResource</c>, so changes show up everywhere at once.
/// </summary>
internal static class Appearance
{
    private const string BundledInter = "fonts:Inter#Inter";
    /// <summary>
    /// The bundled Noto Color Emoji is a COLRv1 font, which Skia can't draw through DirectWrite on Windows or CoreText on
    /// macOS. Those get the system's emoji font instead.
    /// </summary>
    public static readonly string EmojiFont =
        OperatingSystem.IsWindows() ? "Segoe UI Emoji"
        : OperatingSystem.IsMacOS() ? "Apple Color Emoji"
        : "avares://RSMatrix.Desktop/Assets/Fonts#Noto Color Emoji";

    /// <summary>Font sizes at the default size of 14, scaled with the chosen size.</summary>
    private static readonly (string Key, double Size)[] FontSizes =
    [
        ("ControlContentThemeFontSize", 14), // Fluent's size for windows and controls
        ("FontSizeTitle", 16),
        ("FontSizeCompact", 13),
        ("FontSizeCaption", 12),
        ("FontSizeSmall", 11),
        ("FontSizeEmoji", 17),
        ("FontSizeEmojiLarge", 28),
        ("FontSizeEmojiVerification", 32),
    ];

    public static double MessageFontSize(double textSize, int offset, double defaultSize = AppearanceSettings.DefaultFontSize)
    {
        var size = Math.Round(defaultSize * textSize / AppearanceSettings.DefaultFontSize, 1);
        // At the smallest text sizes, timestamps can already be below 9.
        return Math.Max(Math.Min(9, size), size + offset);
    }

    public static void Apply(Application application, AppearanceSettings appearance)
    {
        AppThemes.Apply(appearance);

        var resources = application.Resources;
        resources["ContentControlThemeFontFamily"] = ToFontFamily(appearance.FontFamily);
        // For lone emoji like reactions. Text fonts may have their own black ❤ or ☺, and Avalonia picks those even when
        // the emoji asks to be shown in color, so the emoji font comes first here.
        resources["EmojiFontFamily"] = new FontFamily($"{EmojiFont}, {ToFontSource(appearance.FontFamily)}");
        var scale = appearance.FontSize / AppearanceSettings.DefaultFontSize;
        foreach (var (key, size) in FontSizes)
            resources[key] = Math.Round(size * scale, 1);

        var nameSize = MessageFontSize(appearance.FontSize, appearance.SenderNameOffset);
        var timeSize = MessageFontSize(appearance.FontSize, appearance.TimestampOffset);
        resources["SenderNameSize"] = nameSize;
        resources["ClassicTimeSize"] = timeSize;
        resources["HeaderTimeSize"] = MessageFontSize(appearance.FontSize, appearance.TimestampOffset, 12);
        resources["HoverTimeSize"] = MessageFontSize(appearance.FontSize, appearance.TimestampOffset, 11);
        // Keep the two columns centered on the first line of a multiline message.
        resources["ClassicNameMargin"] = new Thickness(0, 2 + (appearance.FontSize - nameSize) / 2, 10, 0);
        resources["ClassicTimeMargin"] = new Thickness(0, 2 + (appearance.FontSize - timeSize) / 2, 12, 0);
        resources["MessageLayout"] = appearance.MessageLayout;

        resources["ShowTimestamps"] = appearance.ShowTimestamps;
        resources["ShowRoomIcons"] = appearance.ShowRoomIcons;
        resources["ShowRoomPreviews"] = appearance.ShowRoomPreviews;
        resources["SidebarWidth"] = new Avalonia.Controls.GridLength(appearance.ShowRoomPreviews ? 296 : 256);
    }

    public static FontFamily ToFontFamily(string name) => new(ToFontSource(name));

    private static string ToFontSource(string name) => name == AppearanceSettings.DefaultFontFamily ? BundledInter : name;

    /// <summary>Installed font families, with the bundled default first.</summary>
    public static IReadOnlyList<string> GetFontFamilies()
        => FontManager.Current.SystemFonts.Select(family => family.Name)
            .Where(name => name != AppearanceSettings.DefaultFontFamily)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Prepend(AppearanceSettings.DefaultFontFamily)
            .ToList();
}
