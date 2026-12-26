using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RSMatrix.Models;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>The Devices page of Account settings: this device and the others, to rename them or sign them out.</summary>
public sealed partial class DevicesViewModel(ChatViewModel chat) : ObservableObject
{
    private CancellationTokenSource? _resetCancellation;

    [ObservableProperty]
    public partial DeviceRowViewModel? CurrentDevice { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoOtherDevices))]
    public partial IReadOnlyList<DeviceRowViewModel> OtherDevices { get; private set; } = [];

    public bool HasNoOtherDevices => !IsLoading && CurrentDevice != null && OtherDevices.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoOtherDevices))]
    public partial bool IsLoading { get; private set; }

    /// <summary>The page where the user confirms an encryption reset, while waiting for that. Null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaitingForBrowserApproval))]
    public partial string? ApprovalUrl { get; private set; }

    public bool IsWaitingForBrowserApproval => ApprovalUrl != null;

    public bool IsKeyBackupMismatched => chat.HasKeyBackupWarning;

    internal void RefreshKeyBackupState() => OnPropertyChanged(nameof(IsKeyBackupMismatched));

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    /// <summary>Loads the list, when the page opens and after each change.</summary>
    internal async Task LoadAsync()
    {
        chat.RefreshKeyBackupState();
        IsLoading = true;
        try
        {
            var devices = await chat.Client.GetDevicesAsync(chat.Lifetime);
            var now = DateTimeOffset.Now;
            CurrentDevice = devices.Where(d => d.IsCurrent).Select(d => CreateRow(d, now)).FirstOrDefault();
            OtherDevices = devices.Where(d => !d.IsCurrent).Select(d => CreateRow(d, now)).ToList();
        }
        catch (OperationCanceledException) when (chat.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorText = $"Couldn't load the devices: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private DeviceRowViewModel CreateRow(Device device, DateTimeOffset now)
        => new(device, now, AskToRename, device.IsCurrent ? null : GetSignOut(device));

    /// <summary>Asks for the password, or opens the server's page when the server manages the account there.</summary>
    private Action<DeviceRowViewModel>? GetSignOut(Device device)
    {
        if (!chat.Client.ManagesAccountInBrowser)
            return AskToSignOut;
        return chat.Client.GetAccountManagementUrl(AccountManagementAction.DeviceDelete, device.DeviceId) is { } url
            ? _ => chat.OpenBrowser(url)
            : null;
    }

    private void AskToRename(DeviceRowViewModel row)
    {
        QuestionViewModel? question = null;
        question = new QuestionViewModel("Rename device", "The name shows in your list of devices, here and in other apps.",
            [QuestionChoice.Cancel(), new("Rename", () => RenameAsync(row, question!.InputText), IsAccent: true)],
            inputPlaceholder: row.Name) { InputText = row.Device.DisplayName ?? "" };
        chat.Ask(question);
    }

    private Task RenameAsync(DeviceRowViewModel row, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name == row.Device.DisplayName)
            return Task.CompletedTask;
        return RunAsync(() => chat.Client.RenameDeviceAsync(row.Id, name, chat.Lifetime), "Renaming");
    }

    private void AskToSignOut(DeviceRowViewModel row)
    {
        QuestionViewModel? question = null;
        question = new QuestionViewModel($"Sign out {row.Name}?",
            "It loses access to your chats until you sign in there again. Enter your password to continue.",
            [QuestionChoice.Cancel(), new("Sign out", () => SignOutAsync(row, question!.InputText), IsAccent: true)],
            inputPlaceholder: "Your account password", isPassword: true);
        chat.Ask(question);
    }

    private Task SignOutAsync(DeviceRowViewModel row, string password)
    {
        if (password.Length == 0)
        {
            ErrorText = "Enter your password to sign out a device.";
            return Task.CompletedTask;
        }
        return RunAsync(() => chat.Client.DeleteDeviceAsync(row.Id, password, chat.Lifetime), "Signing out");
    }

    [RelayCommand]
    private void AskForNewRecoveryKey()
    {
        chat.Ask(new QuestionViewModel("New recovery key?",
            "Your previous recovery key will stop working. Your encrypted messages and other verified devices aren't affected.",
            [QuestionChoice.Cancel(), new("Create key", CreateNewRecoveryKeyAsync, IsAccent: true)]));
    }

    private Task CreateNewRecoveryKeyAsync()
        => RunAndShowRecoveryKeyAsync(() => chat.Client.CreateRecoveryKeyAsync(chat.Lifetime), "Creating a recovery key", reloadDevices: false);

    [RelayCommand]
    private void AskToResetEncryption()
    {
        const string warning = "Only reset if you can't verify from another device and you've lost your recovery key. Your older encrypted messages will be lost, the people you chat with will see a notice that your encryption changed, and devices where you're still signed in need to be verified again.";
        if (chat.Client.ManagesAccountInBrowser)
        {
            chat.Ask(new QuestionViewModel("Reset encryption?",
                "Confirm in your browser to replace your encryption keys.",
                [QuestionChoice.Cancel(), new("Reset encryption", ResetEncryptionInBrowserAsync, IsAccent: true, RequiresClick: true)],
                warning: warning));
            return;
        }
        QuestionViewModel? question = null;
        question = new QuestionViewModel("Reset encryption?",
            "Enter your password to replace your encryption keys.",
            [QuestionChoice.Cancel(), new("Reset encryption", () => ResetEncryptionAsync(question!.InputText), IsAccent: true, RequiresClick: true)],
            inputPlaceholder: "Your account password", isPassword: true,
            warning: warning);
        chat.Ask(question);
    }

    [RelayCommand]
    internal void CancelEncryptionReset() => _resetCancellation?.Cancel();

    private async Task ResetEncryptionInBrowserAsync()
    {
        ErrorText = null;
        IsLoading = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(chat.Lifetime);
        _resetCancellation = cts;
        string recoveryKey;
        try
        {
            var reset = await chat.Client.StartEncryptionResetAsync(cts.Token);
            if (reset.ApprovalUrl != null)
            {
                if (!chat.CanOpenBrowser)
                {
                    ErrorText = "Browser approval isn't available in this environment.";
                    return;
                }
                ApprovalUrl = reset.ApprovalUrl.AbsoluteUri;
                chat.OpenBrowser(reset.ApprovalUrl);
            }
            recoveryKey = await chat.KeepRecoveryKeyAsync(await reset.CompleteAsync(cts.Token));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ErrorText = $"Resetting encryption failed: {ex.Message}";
            return;
        }
        finally
        {
            if (ReferenceEquals(_resetCancellation, cts))
                _resetCancellation = null;
            ApprovalUrl = null;
            IsLoading = false;
        }
        await LoadAsync();
        chat.ShowRecoveryKey(recoveryKey);
    }

    private Task ResetEncryptionAsync(string password)
    {
        if (password.Length == 0)
        {
            ErrorText = "Enter your password to reset encryption.";
            return Task.CompletedTask;
        }
        return RunAndShowRecoveryKeyAsync(() => chat.Client.ResetEncryptionAsync(password, chat.Lifetime), "Resetting encryption", reloadDevices: true);
    }

    private async Task RunAndShowRecoveryKeyAsync(Func<Task<string>> action, string what, bool reloadDevices)
    {
        ErrorText = null;
        IsLoading = true;
        string recoveryKey;
        try
        {
            recoveryKey = await chat.KeepRecoveryKeyAsync(await action());
        }
        catch (OperationCanceledException) when (chat.Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ErrorText = $"{what} failed: {ex.Message}";
            return;
        }
        finally
        {
            IsLoading = false;
        }
        chat.RefreshKeyBackupState();
        if (reloadDevices)
            await LoadAsync();
        chat.ShowRecoveryKey(recoveryKey);
    }

    private async Task RunAsync(Func<Task> action, string what)
    {
        ErrorText = null;
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (chat.Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            ErrorText = $"{what} failed: {ex.Message}";
            return;
        }
        await LoadAsync();
    }
}

/// <summary>A device in the list, with its state on one line below the name.</summary>
public sealed partial class DeviceRowViewModel(Device device, DateTimeOffset now, Action<DeviceRowViewModel> rename,
    Action<DeviceRowViewModel>? signOut) : ObservableObject
{
    /// <summary>Devices unused for this long are probably forgotten.</summary>
    internal static readonly TimeSpan InactiveAfter = TimeSpan.FromDays(90);

    public Device Device => device;

    public string Name => device.DisplayName ?? device.DeviceId;

    public string Id => device.DeviceId;

    public string Details => string.Join(" · ", new[]
    {
        device.IsVerified ? "Verified" : "Not verified",
        DescribeActivity(device, now),
        DescribeAddress(device.LastSeenIp),
    }.Where(part => !string.IsNullOrEmpty(part)));

    public bool IsInactive => !device.IsCurrent && device.LastSeen is { } lastSeen && now - lastSeen >= InactiveAfter;

    public bool CanSignOut => signOut != null;

    [RelayCommand]
    private void Rename() => rename(this);

    [RelayCommand]
    private void SignOut() => signOut?.Invoke(this);

    /// <summary>Servers that listen on IPv6 report IPv4 addresses as "::ffff:192.168.1.10"; this shows them plainly.</summary>
    internal static string? DescribeAddress(string? address)
        => IPAddress.TryParse(address, out var parsed) && parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4().ToString() : address;

    /// <summary>A rough time like "Active 2 hours ago", or null when the server doesn't know.</summary>
    internal static string? DescribeActivity(Device device, DateTimeOffset now)
    {
        if (device.IsCurrent)
            return "Active now";
        if (device.LastSeen is not { } lastSeen)
            return null;
        var age = now - lastSeen;
        var days = (int)age.TotalDays;
        return age switch
        {
            { TotalMinutes: < 5 } => "Active now",
            { TotalHours: < 1 } => $"Active {(int)age.TotalMinutes} minutes ago",
            { TotalHours: < 2 } => "Active an hour ago",
            { TotalDays: < 1 } => $"Active {(int)age.TotalHours} hours ago",
            { TotalDays: < 2 } => "Active yesterday",
            { TotalDays: < 60 } => $"Active {days} days ago",
            { TotalDays: < 365 } => $"Active {days / 30} months ago",
            { TotalDays: < 730 } => "Active a year ago",
            _ => $"Active {days / 365} years ago",
        };
    }
}
