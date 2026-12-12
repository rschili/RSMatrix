using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Room settings dialog. Esc closes.</summary>
public partial class RoomSettingsDialog : UserControl
{
    private RoomSettingsViewModel? _viewModel;

    public RoomSettingsDialog()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as RoomSettingsViewModel;
        ShowNewPicture();
        if (_viewModel != null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RoomSettingsViewModel.NewPicture))
            ShowNewPicture();
    }

    private void ShowNewPicture()
    {
        var old = RoomAvatar.Picture;
        RoomAvatar.Picture = null;
        old?.Dispose();
        if (_viewModel?.NewPicture is not { } picture)
            return;
        using var content = new MemoryStream(picture.Content, writable: false);
        RoomAvatar.Picture = new Bitmap(content);
    }

    private async void OnChoosePictureClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { CanChangeAvatar: true } settings || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a picture",
            FileTypeFilter = [FilePickerFileTypes.ImageAll],
        });
        if (files.Count == 0)
            return;
        byte[] content;
        try
        {
            await using var stream = await files[0].OpenReadAsync();
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            content = memory.ToArray();
        }
        catch (Exception ex)
        {
            settings.ReportGeneralError($"Couldn't read the file: {ex.Message}");
            return;
        }
        await settings.ChoosePictureAsync(content);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || DataContext is not RoomSettingsViewModel settings)
            return;
        settings.CloseCommand.Execute(null);
        e.Handled = true;
    }
}
