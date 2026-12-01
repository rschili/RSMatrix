using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The raw JSON of a message, as the server sent it.</summary>
public sealed partial class MessageSourceViewModel(string eventId, string source, Action close)
{
    public string EventId { get; } = eventId;

    public string Source { get; } = source;

    [RelayCommand]
    private void Close() => close();
}
