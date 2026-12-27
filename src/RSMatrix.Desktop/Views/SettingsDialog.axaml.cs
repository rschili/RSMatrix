using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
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

    private async void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel settings || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        try
        {
            var folder = Directory.CreateDirectory(settings.LogDirectory);
            LogFolderError.IsVisible = !await topLevel.Launcher.LaunchDirectoryInfoAsync(folder);
        }
        catch (Exception)
        {
            LogFolderError.IsVisible = true;
        }
    }

    private void OnFilterInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not SettingsViewModel settings || !settings.AddFilterRuleCommand.CanExecute(null))
            return;
        settings.AddFilterRuleCommand.Execute(null);
        e.Handled = true;
    }
}
