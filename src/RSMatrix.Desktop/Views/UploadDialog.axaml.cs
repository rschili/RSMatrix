using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Shows an <see cref="UploadViewModel"/> over the chat. Enter uploads, Esc cancels.</summary>
public partial class UploadDialog : UserControl
{
    /// <summary>The preview is small; decoding wider would only cost memory.</summary>
    private const int PreviewDecodeWidth = 900;

    private UploadViewModel? _viewModel;
    private Bitmap? _preview;
    private int _previewVersion;

    public UploadDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _previewVersion++;
        Preview.Source = null;
        _preview?.Dispose();
        _preview = null;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as UploadViewModel;
        ShowPreview();
        if (_viewModel == null)
            return;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Dispatcher.UIThread.Post(() => Focus());
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UploadViewModel.PreviewContent))
            ShowPreview();
    }

    private async void ShowPreview()
    {
        var version = ++_previewVersion;
        Preview.Source = null;
        _preview?.Dispose();
        _preview = null;
        if (_viewModel?.PreviewContent is not { } content)
            return;
        Bitmap? preview;
        try
        {
            preview = await Task.Run(() => Decode(content));
        }
        catch (Exception)
        {
            // The dialog still shows the name and size.
            return;
        }
        if (version != _previewVersion)
        {
            preview.Dispose();
            return;
        }
        _preview = preview;
        Preview.Source = preview;
    }

    private static Bitmap Decode(byte[] content)
    {
        using var stream = new MemoryStream(content);
        var bitmap = new Bitmap(stream);
        if (bitmap.PixelSize.Width <= PreviewDecodeWidth)
            return bitmap;
        using (bitmap)
        {
            var height = Math.Max(1, (int)((long)bitmap.PixelSize.Height * PreviewDecodeWidth / bitmap.PixelSize.Width));
            return bitmap.CreateScaledBitmap(new Avalonia.PixelSize(PreviewDecodeWidth, height));
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_viewModel is not { } upload)
            return;
        if (e.Key == Key.Escape)
            upload.CancelCommand.Execute(null);
        else if (e.Key == Key.Enter && upload.UploadCommand.CanExecute(null))
            upload.UploadCommand.Execute(null);
        else
            return;
        e.Handled = true;
    }
}
