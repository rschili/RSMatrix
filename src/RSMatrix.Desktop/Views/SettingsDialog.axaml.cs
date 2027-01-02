using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RSMatrix.Desktop.Storage;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Esc cancels.</summary>
public partial class SettingsDialog : UserControl
{
    private SettingsViewModel? _attachedSettings;

    public SettingsDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is SettingsViewModel settings)
        {
            _attachedSettings = settings;
            settings.PropertyChanged += OnSettingsPropertyChanged;
            PreviewTheme(settings);
        }
        Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_attachedSettings is { } settings)
            settings.PropertyChanged -= OnSettingsPropertyChanged;
        _attachedSettings = null;
        AppThemes.EndPreview();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is SettingsViewModel settings
            && (e.PropertyName is nameof(SettingsViewModel.WhenSystemIsLight) or nameof(SettingsViewModel.WhenSystemIsDark)))
            PreviewTheme(settings);
    }

    private static void PreviewTheme(SettingsViewModel settings)
        => AppThemes.Preview(settings.WhenSystemIsLight.Value, settings.WhenSystemIsDark.Value);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || DataContext is not SettingsViewModel settings)
            return;
        settings.CancelCommand.Execute(null);
        e.Handled = true;
    }

    private async void OnChooseSoundClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel settings || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a notification sound",
                FileTypeFilter = [new FilePickerFileType("WAV audio")
                {
                    Patterns = ["*.wav", "*.WAV"], AppleUniformTypeIdentifiers = ["com.microsoft.waveform-audio"],
                }],
            });
            if (files.Count == 0)
                return;
            using var file = files[0];
            await using var stream = await file.OpenReadAsync();
            settings.SelectCustomSound(await CustomSound.ImportAsync(stream));
        }
        catch (InvalidDataException)
        {
            settings.SoundError = CustomSound.Requirements;
        }
        catch (Exception)
        {
            settings.SoundError = "Could not read the sound file. Try another file.";
        }
    }

    private async void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel settings || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        LogFolderError.IsVisible = !await App.TryOpenLogFolderAsync(topLevel, settings.LogDirectory);
    }

    private void OnFilterInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not SettingsViewModel settings || !settings.AddFilterRuleCommand.CanExecute(null))
            return;
        settings.AddFilterRuleCommand.Execute(null);
        e.Handled = true;
    }
}
