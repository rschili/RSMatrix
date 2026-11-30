using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Shows a <see cref="ProfileViewModel"/> over the chat. Enter saves, Esc cancels.</summary>
public partial class ProfileDialog : UserControl
{
    private ProfileViewModel? _viewModel;

    public ProfileDialog()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as ProfileViewModel;
        ShowNewPicture();
        if (_viewModel == null)
            return;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Dispatcher.UIThread.Post(() => NameInput.Focus());
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProfileViewModel.NewPicture))
            ShowNewPicture();
    }

    private void ShowNewPicture()
    {
        var old = Avatar.Picture;
        Avatar.Picture = null;
        old?.Dispose();
        if (_viewModel?.NewPicture is not { } picture)
            return;
        using var content = new MemoryStream(picture.Content, writable: false);
        Avatar.Picture = new Bitmap(content);
    }

    private async void OnChoosePictureClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } profile || TopLevel.GetTopLevel(this) is not { } topLevel)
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
            profile.ReportError($"Couldn't read the file: {ex.Message}");
            return;
        }
        await profile.ChoosePictureAsync(content);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_viewModel is not { } profile)
            return;
        if (e.Key == Key.Escape)
            profile.CancelCommand.Execute(null);
        else if (e.Key == Key.Enter && profile.SaveCommand.CanExecute(null))
            profile.SaveCommand.Execute(null);
        else
            return;
        e.Handled = true;
    }
}
