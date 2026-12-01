using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>The sign-in screen. Enter signs in.</summary>
public partial class LoginView : UserControl
{
    public LoginView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() =>
        {
            if (string.IsNullOrEmpty(UserIdBox.Text))
                UserIdBox.Focus();
            else
                PasswordBox.Focus();
        });
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Enter || DataContext is not LoginViewModel login || !login.SignInCommand.CanExecute(null))
            return;
        login.SignInCommand.Execute(null);
        e.Handled = true;
    }
}
