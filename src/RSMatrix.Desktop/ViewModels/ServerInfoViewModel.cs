using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Controls;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The homeserver the app is connected to, its Matrix versions, and optional support contacts.</summary>
public sealed partial class ServerInfoViewModel : ObservableObject
{
    private readonly Action _close;

    public ServerInfoViewModel(ChatViewModel chat, Action close)
    {
        Chat = chat;
        _close = close;
        var server = chat.Client.Homeserver;
        Address = server.AbsoluteUri.TrimEnd('/');
        HostName = server.Host;
        ServerSpecVersion = chat.Client.ServerSpecVersions.LastOrDefault() ?? "Unknown";
        UploadLimitText = chat.Client.MaxUploadSize is { } limit ? FileRowView.FormatSize(limit) : "Not given";
        _ = LoadSupportAsync();
    }

    /// <summary>For the connection state.</summary>
    public ChatViewModel Chat { get; }

    public string HostName { get; }

    public string Address { get; }

    public string UploadLimitText { get; }

    public string ServerSpecVersion { get; }

    public string MinimumSpecVersion => MatrixClient.MinimumSpecVersion;

    public string ReferenceSpecVersion => MatrixClient.TargetSpecVersion;

    public bool IsServerTooOld => Chat.Client.MeetsMinimumSpecVersion == false;

    public bool IsServerVersionUnknown => Chat.Client.MeetsMinimumSpecVersion == null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSupport), nameof(HasSupportContacts))]
    public partial IReadOnlyList<ServerSupportContactViewModel> SupportContacts { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSupport), nameof(HasSupportPage), nameof(SupportPageText))]
    public partial Uri? SupportPage { get; private set; }

    public string? SupportPageText => SupportPage?.AbsoluteUri;

    public bool HasSupportContacts => SupportContacts.Count > 0;

    public bool HasSupportPage => SupportPage != null;

    public bool HasSupport => HasSupportContacts || HasSupportPage;

    internal async Task LoadSupportAsync()
    {
        try
        {
            var support = await Chat.Client.GetServerSupportAsync(Chat.Lifetime);
            if (support == null)
                return;
            SupportPage = support.SupportPage;
            SupportContacts = support.Contacts.Select(c => new ServerSupportContactViewModel(c)).ToList();
        }
        catch (Exception)
        {
            // Support discovery is optional and may live on a separate host; leave the section hidden when unavailable.
        }
    }

    [RelayCommand]
    private void Close() => _close();
}

public sealed class ServerSupportContactViewModel(ServerContact contact)
{
    public string RoleLabel => contact.Role switch
    {
        ServerContact.AdminRole => "Administrator",
        ServerContact.SecurityRole => "Security",
        _ => contact.Role,
    };

    public string? UserId => contact.UserId?.Full;
    public bool HasUserId => contact.UserId != null;

    public string? EmailAddress => contact.EmailAddress;
    public bool HasEmailAddress => !string.IsNullOrEmpty(contact.EmailAddress);
}
