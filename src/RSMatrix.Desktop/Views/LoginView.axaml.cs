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
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.InputFocusRequested -= FocusActiveInput;
        }
        _viewModel = DataContext as LoginViewModel;
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.InputFocusRequested += FocusActiveInput;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FocusActiveInput();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoginViewModel.IsConnecting) && _viewModel?.IsConnecting == true)
            Focus();
        if (e.PropertyName == nameof(LoginViewModel.Step) ||
            (e.PropertyName == nameof(LoginViewModel.IsConnecting) && _viewModel is { IsConnecting: false, ErrorText: not null }))
            FocusActiveInput();
    }

    private void FocusActiveInput()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel == null)
                return;
            if (_viewModel.IsBrowserAuthStep)
                Focus();
            else if (_viewModel.IsSignInStep)
                SignInInputBox.Focus();
            else if (_viewModel.IsCreateAccountStep)
                CreateAccountServerBox.Focus();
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
        if (_viewModel == null)
            return;
        if (e.Key == Key.Escape && _viewModel.ShowCancel)
        {
            _viewModel.CancelCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter)
            return;
        if (_viewModel.IsSignInStep && _viewModel.ContinueCommand.CanExecute(null))
        {
            _viewModel.ContinueCommand.Execute(null);
            e.Handled = true;
        }
        else if (_viewModel.IsCreateAccountStep && _viewModel.ContinueCreateAccountCommand.CanExecute(null))
        {
            _viewModel.ContinueCreateAccountCommand.Execute(null);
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
