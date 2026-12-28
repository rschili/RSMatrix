using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ManageAccountsViewModel(IReadOnlyList<AccountEntry> accounts, Action<AccountEntry> select,
    Action addAccount, Action<AccountEntry> recoverAccount, Func<AccountEntry, Task> disconnectAccount, Action close)
{
    public IReadOnlyList<AccountEntry> Accounts { get; } = accounts;

    [RelayCommand]
    private void AddAccount() => addAccount();

    [RelayCommand]
    private void Recover(AccountEntry account) => recoverAccount(account);

    [RelayCommand]
    private void Switch(AccountEntry account)
    {
        if (!account.CanSwitch)
            return;
        select(account);
        close();
    }

    [RelayCommand]
    private void OpenAccountSettings(AccountEntry account)
    {
        if (account.Chat is not { SecurityScreen: null } chat)
            return;
        chat.OpenAccountSettingsCommand.Execute(null);
        close();
    }

    [RelayCommand]
    private Task DisconnectAsync(AccountEntry account) => disconnectAccount(account);

    [RelayCommand]
    private void SignOut(AccountEntry account)
    {
        if (account.Chat is not { } chat || chat.SecurityScreen is { CanSignOut: false })
            return;
        chat.AskToSignOutCommand.Execute(null);
        close();
    }

    [RelayCommand]
    private void Close() => close();
}
