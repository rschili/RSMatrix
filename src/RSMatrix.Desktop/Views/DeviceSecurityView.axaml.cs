using System.ComponentModel;
using Avalonia.Controls;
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
        var input = _viewModel?.Page switch
        {
            DeviceSecurityPage.Verify when _viewModel.HasRecoveryKey => RecoveryKeyBox,
            DeviceSecurityPage.Reset => PasswordBox,
            _ => null,
        };
        if (input != null)
            Dispatcher.UIThread.Post(() => input.Focus(), DispatcherPriority.Loaded);
    }
}
