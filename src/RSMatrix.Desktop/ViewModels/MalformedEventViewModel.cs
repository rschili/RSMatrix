using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Storage;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class MalformedEventViewModel(string userId, LocalData localData, Action close, Func<Task> disconnect) : ObservableObject
{
    public string UserId { get; } = userId;
    public bool IsDebugLoggingEnabled => localData.IsDebugLoggingEnabled;
    internal string LogDirectory => localData.LogDirectory;

    [ObservableProperty]
    public partial string? ErrorText { get; internal set; }

    [RelayCommand]
    private void EnableDebugLogging()
    {
        try
        {
            localData.EnableDebugLogging();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorText = $"Couldn't enable debug logging: {ex.Message}";
            return;
        }
        close();
    }

    [RelayCommand]
    private void Close() => close();

    [RelayCommand]
    private Task DisconnectAsync() => disconnect();
}
