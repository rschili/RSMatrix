using System.Reflection;
using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The app's version, where to find its code and where to report problems.</summary>
public sealed partial class AboutViewModel(Action close)
{
    public const string RepositoryUrl = "https://github.com/rschili/RSMatrix";
    public const string IssuesUrl = RepositoryUrl + "/issues";

    public string VersionText { get; } = FormatVersion(
        typeof(AboutViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>Turns "2.0.0+b4cba43a…", as the build stamps it, into "2.0.0 (b4cba43)".</summary>
    internal static string FormatVersion(string? informationalVersion)
    {
        if (string.IsNullOrEmpty(informationalVersion))
            return "unknown";
        var parts = informationalVersion.Split('+', 2);
        return parts.Length == 2 && parts[1].Length > 0 ? $"{parts[0]} ({parts[1][..Math.Min(7, parts[1].Length)]})" : parts[0];
    }

    [RelayCommand]
    private void Close() => close();
}
