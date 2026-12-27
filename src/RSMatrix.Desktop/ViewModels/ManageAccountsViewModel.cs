using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class ManageAccountsViewModel(IReadOnlyList<ChatViewModel> accounts, Action close)
{
    public IReadOnlyList<ChatViewModel> Accounts { get; } = accounts;

    [RelayCommand]
    private void OpenAccountSettings(ChatViewModel account)
    {
        close();
        account.OpenAccountSettingsCommand.Execute(null);
    }

    [RelayCommand]
    private void SignOut(ChatViewModel account)
    {
        close();
        account.AskToSignOutCommand.Execute(null);
    }

    [RelayCommand]
    private void Close() => close();
}
