using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>The sign-in and account creation screen. Enter submits the active form.</summary>
public partial class LoginView : UserControl
{
    private LoginViewModel? _viewModel;

    public LoginView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as LoginViewModel;
        if (_viewModel != null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FocusActiveInput();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoginViewModel.Step))
            FocusActiveInput();
    }

    private void FocusActiveInput()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel == null)
                return;
            if (_viewModel.IsServerStep)
                ServerBox.Focus();
            else if (_viewModel.IsOAuthStep)
                BrowserSignInButton.Focus();
            else if (_viewModel.IsPasswordStep)
            {
                if (string.IsNullOrEmpty(UserIdBox.Text))
                    UserIdBox.Focus();
                else
                    PasswordBox.Focus();
            }
            else if (_viewModel.IsRegisterStep)
            {
                RegisterUsernameBox.Focus();
            }
        });
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Enter || _viewModel == null)
            return;
        if (_viewModel.IsServerStep && _viewModel.ContinueCommand.CanExecute(null))
        {
            _viewModel.ContinueCommand.Execute(null);
            e.Handled = true;
        }
        else if (_viewModel.IsOAuthStep && !_viewModel.IsWaitingForBrowser && _viewModel.SignInWithBrowserCommand.CanExecute(null))
        {
            _viewModel.SignInWithBrowserCommand.Execute(null);
            e.Handled = true;
        }
        else if (_viewModel.IsPasswordStep && _viewModel.SignInCommand.CanExecute(null))
        {
            _viewModel.SignInCommand.Execute(null);
            e.Handled = true;
        }
        else if (_viewModel.IsRegisterStep && _viewModel.RegisterCommand.CanExecute(null))
        {
            _viewModel.RegisterCommand.Execute(null);
            e.Handled = true;
        }
    }
}
