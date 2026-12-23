using Avalonia;
using Avalonia.Platform;
using Avalonia.Styling;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop;

internal static class AppThemes
{
    public static ThemeVariant WarmGrey { get; } = new(nameof(WarmGrey), ThemeVariant.Dark);
    public static ThemeVariant LightGrey { get; } = new(nameof(LightGrey), ThemeVariant.Light);

    public static AppearanceSettings Saved { get; private set; } = new();
    private static AppearanceSettings? _preview;

    private static bool _isSystemDark;

    public static void Initialize(Application application)
    {
        var platform = application.PlatformSettings;
        SetSystemTheme(platform?.GetColorValues().ThemeVariant);
        if (platform != null)
            platform.ColorValuesChanged += (_, colors) => SetSystemTheme(colors.ThemeVariant);
    }

    private static void SetSystemTheme(PlatformThemeVariant? theme)
    {
        _isSystemDark = theme == PlatformThemeVariant.Dark;
        var resources = Application.Current!.Resources;
        resources["IsSystemDark"] = _isSystemDark;
        resources["IsSystemLight"] = !_isSystemDark;
        UpdateTheme();
    }

    public static ThemeVariant Variant(AppTheme theme) => theme switch
    {
        AppTheme.Dark => ThemeVariant.Dark,
        AppTheme.WarmGrey => WarmGrey,
        AppTheme.LightGrey => LightGrey,
        _ => ThemeVariant.Light,
    };

    public static bool IsDark(AppTheme theme)
    {
        var variant = Variant(theme);
        return variant == ThemeVariant.Dark || variant.InheritVariant == ThemeVariant.Dark;
    }

    public static void Apply(AppearanceSettings settings)
    {
        Saved = settings;
        UpdateTheme();
    }

    public static void Preview(AppTheme whenSystemIsLight, AppTheme whenSystemIsDark)
    {
        _preview = Saved with { WhenSystemIsLight = whenSystemIsLight, WhenSystemIsDark = whenSystemIsDark };
        UpdateTheme();
    }

    public static void EndPreview()
    {
        _preview = null;
        UpdateTheme();
    }

    private static void UpdateTheme()
    {
        var settings = _preview ?? Saved;
        Application.Current!.RequestedThemeVariant = Variant(_isSystemDark ? settings.WhenSystemIsDark : settings.WhenSystemIsLight);
    }
}
