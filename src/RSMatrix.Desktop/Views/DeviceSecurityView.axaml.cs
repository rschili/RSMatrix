using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class DeviceSecurityView : UserControl
{
    private DeviceSecurityViewModel? _viewModel;

    public DeviceSecurityView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as DeviceSecurityViewModel;
        if (_viewModel != null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        FocusInput();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FocusInput();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeviceSecurityViewModel.Page))
            FocusInput();
    }

    private void FocusInput()
    {
        Control input = _viewModel?.Page switch
        {
            DeviceSecurityPage.Verify when _viewModel.HasRecoveryKey => RecoveryKeyBox,
            DeviceSecurityPage.Reset when !_viewModel.ManagesAccountInBrowser => PasswordBox,
            _ => this,
        };
        Dispatcher.UIThread.Post(() => input.Focus(), DispatcherPriority.Loaded);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || _viewModel is not { IsBusy: false } security)
            return;
        if (security.IsResetting)
            security.BackCommand.Execute(null);
        else if (security.IsWaitingForOtherDevice || security.IsComparingEmojis)
            security.StopWaitingCommand.Execute(null);
        else if (security.CanDefer)
            security.DeferCommand.Execute(null);
        else
            return;
        e.Handled = true;
    }
}
