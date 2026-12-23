using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace RSMatrix.Desktop.Views;

/// <summary>Shows a new recovery key with buttons to copy it or save it to a file.</summary>
public partial class RecoveryKeyPanel : UserControl
{
    public static readonly StyledProperty<string?> RecoveryKeyProperty = AvaloniaProperty.Register<RecoveryKeyPanel, string?>(nameof(RecoveryKey));

    private IDisposable? _copiedTimer;

    public RecoveryKeyPanel()
    {
        InitializeComponent();
    }

    public string? RecoveryKey
    {
        get => GetValue(RecoveryKeyProperty);
        set => SetValue(RecoveryKeyProperty, value);
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (RecoveryKey is not { } recoveryKey || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        await clipboard.SetTextAsync(recoveryKey);
        CopyKeyButton.Content = "Copied";
        _copiedTimer?.Dispose();
        _copiedTimer = DispatcherTimer.RunOnce(() => CopyKeyButton.Content = "Copy", TimeSpan.FromSeconds(1.5));
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (RecoveryKey is not { } recoveryKey || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        var target = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save recovery key",
            SuggestedFileName = "matrix-recovery-key.txt",
            ShowOverwritePrompt = true,
        });
        if (target == null)
            return;
        SaveError.IsVisible = false;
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
            SaveError.Text = $"Couldn't save the recovery key: {ex.Message}";
            SaveError.IsVisible = true;
        }
    }
}
