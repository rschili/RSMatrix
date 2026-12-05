using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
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

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel?.RecoveryKey is { } recoveryKey && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(recoveryKey);
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel?.RecoveryKey is not { } recoveryKey || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        var target = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save recovery key",
            SuggestedFileName = "matrix-recovery-key.txt",
            ShowOverwritePrompt = true,
        });
        if (target == null)
            return;
        try
        {
            await using var stream = await target.OpenWriteAsync();
            if (stream.CanSeek)
                stream.SetLength(0);
            await using var writer = new StreamWriter(stream);
            await writer.WriteLineAsync(recoveryKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _viewModel.ShowError($"The recovery key couldn't be saved: {ex.Message}");
        }
    }
}
