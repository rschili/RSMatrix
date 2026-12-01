using CommunityToolkit.Mvvm.Input;
using RSMatrix.Desktop.Controls;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The homeserver the app is connected to and the Matrix versions it supports.</summary>
public sealed partial class ServerInfoViewModel
{
    private readonly Action _close;

    public ServerInfoViewModel(ChatViewModel chat, Action close)
    {
        Chat = chat;
        _close = close;
        var server = chat.Session.Server;
        Address = server?.Address ?? $"https://{chat.Session.ServerName}";
        HostName = Uri.TryCreate(Address, UriKind.Absolute, out var uri) ? uri.Host : Address;
        // Servers with v1.x versions also list the older r0.x ones; those add nothing to read.
        var versions = server?.SpecVersions ?? [];
        var shown = versions.Any(v => v.StartsWith('v')) ? versions.Where(v => v.StartsWith('v')).ToList() : versions.ToList();
        SpecVersions = shown.Select(v => new SpecVersionViewModel(v, IsNewest: v == shown[^1])).ToList();
        UploadLimitText = chat.Session.MaxUploadSize is { } limit ? FileRowView.FormatSize(limit) : "Not given";
    }

    /// <summary>For the connection state.</summary>
    public ChatViewModel Chat { get; }

    public string HostName { get; }

    public string Address { get; }

    public IReadOnlyList<SpecVersionViewModel> SpecVersions { get; }

    public bool HasNoSpecVersions => SpecVersions.Count == 0;

    public string UploadLimitText { get; }

    public string TargetSpecVersionText => $"RSMatrix is built for Matrix {MatrixClient.TargetSpecVersion}.";

    [RelayCommand]
    private void Close() => _close();
}

public sealed record SpecVersionViewModel(string Text, bool IsNewest);
