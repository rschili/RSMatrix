using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Chat;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>A room in the sidebar that the user knocked on and is waiting to join.</summary>
public sealed partial class KnockedRoomViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;

    public KnockedRoomViewModel(ChatViewModel chat, ChatKnockedRoom info)
    {
        _chat = chat;
        RoomId = info.RoomId;
        Name = info.DisplayName;
        Topic = info.Topic;
        AvatarUrl = info.AvatarUrl;
        CanonicalAlias = info.CanonicalAlias;
        IsEncrypted = info.IsEncrypted;
        IsSpace = info.IsSpace;
    }

    public string RoomId { get; }

    [ObservableProperty]
    public partial string Name { get; private set; }

    [ObservableProperty]
    public partial string? Topic { get; private set; }

    [ObservableProperty]
    public partial string? AvatarUrl { get; private set; }

    [ObservableProperty]
    public partial string? CanonicalAlias { get; private set; }

    [ObservableProperty]
    public partial bool IsEncrypted { get; private set; }

    [ObservableProperty]
    public partial bool IsSpace { get; private set; }

    internal void Update(ChatKnockedRoom info)
    {
        Name = info.DisplayName;
        Topic = info.Topic;
        AvatarUrl = info.AvatarUrl;
        CanonicalAlias = info.CanonicalAlias;
        IsEncrypted = info.IsEncrypted;
        IsSpace = info.IsSpace;
    }

    [RelayCommand]
    private void AskToCancelRequest() => _chat.AskToCancelKnock(this);
}
