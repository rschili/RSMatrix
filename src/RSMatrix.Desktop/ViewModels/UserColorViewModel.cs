using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class UserColorViewModel : ObservableObject
{
    private readonly Action<string> _apply;
    private readonly Action _close;
    private readonly List<Color> _backgrounds = [];
    private readonly double _minimumContrast;

    public UserColorViewModel(string displayName, string? existing, AppearanceSettings appearance, Action<string> apply, Action close)
    {
        DisplayName = displayName;
        _apply = apply;
        _close = close;
        var light = ThemeOption.All.Single(t => t.Value == appearance.WhenSystemIsLight);
        var dark = ThemeOption.All.Single(t => t.Value == appearance.WhenSystemIsDark);
        Previews = light == dark ? [light] : [light, dark];
        _minimumContrast = AppThemes.IsDark(light.Value) == AppThemes.IsDark(dark.Value) ? 4.5 : 3;
        foreach (var theme in Previews)
        {
            foreach (var key in new[] { "WindowBackgroundBrush", "SidebarBackgroundBrush" })
            {
                if (Application.Current?.FindResource(AppThemes.Variant(theme.Value), key) is ISolidColorBrush brush)
                    _backgrounds.Add(brush.Color);
            }
        }
        SelectedColor = existing == null ? Swatches[4].Color : Color.Parse(existing);
    }

    public string DisplayName { get; }
    public string Title => $"Name color for {DisplayName}";
    public IReadOnlyList<ThemeOption> Previews { get; }

    // Similar luminance across hues keeps the whole row readable on both light and dark backgrounds.
    public IReadOnlyList<UserColorSwatch> Swatches { get; } =
    [
        new("#E7304B"), new("#CA5A0A"), new("#997604"), new("#3A8C2D"),
        new("#048B7D"), new("#137DDB"), new("#9061E1"), new("#D73D94"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedBrush), nameof(HasLowContrastWarning))]
    public partial Color SelectedColor { get; set; }

    public IBrush SelectedBrush => new SolidColorBrush(SelectedColor);

    public bool HasLowContrastWarning => _backgrounds.Any(background => ContrastRatio(SelectedColor, background) < _minimumContrast);

    partial void OnSelectedColorChanged(Color value)
    {
        foreach (var swatch in Swatches)
            swatch.IsSelected = swatch.Color == value;
    }

    [RelayCommand]
    private void SelectColor(UserColorSwatch swatch) => SelectedColor = swatch.Color;

    [RelayCommand]
    private void Apply()
    {
        _apply($"#{SelectedColor.R:X2}{SelectedColor.G:X2}{SelectedColor.B:X2}");
        Close();
    }

    [RelayCommand]
    public void Close() => _close();

    internal static double ContrastRatio(Color foreground, Color background)
    {
        var a = RelativeLuminance(foreground);
        var b = RelativeLuminance(background);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linearize(byte value)
        {
            var channel = value / 255.0;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);
    }
}

public sealed partial class UserColorSwatch(string hex) : ObservableObject
{
    public string Hex { get; } = hex;
    public Color Color { get; } = Color.Parse(hex);
    public IBrush Brush { get; } = Avalonia.Media.Brush.Parse(hex);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}
