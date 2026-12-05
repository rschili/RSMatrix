using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Esc closes.</summary>
public partial class RecoveryKeyDialog : UserControl
{
    public RecoveryKeyDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || DataContext is not RecoveryKeyViewModel vm)
            return;
        vm.CloseCommand.Execute(null);
        e.Handled = true;
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is RecoveryKeyViewModel vm && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(vm.RecoveryKey);
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RecoveryKeyViewModel vm || TopLevel.GetTopLevel(this) is not { } topLevel)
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
            await writer.WriteLineAsync(vm.RecoveryKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            vm.ShowError($"The recovery key couldn't be saved: {ex.Message}");
        }
    }
}
