using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using RSMatrix.Desktop.Content;
using RSMatrix.Desktop.ViewModels;
using Path = Avalonia.Controls.Shapes.Path;

namespace RSMatrix.Desktop.Controls;

/// <summary>
/// A video in a message: optional sender thumbnail with a play overlay and duration badge, plus a footer with the file
/// name, metadata, progress bar and play/save actions. Playing downloads and decrypts the video to a session temp folder
/// and opens it in the system's default player.
/// </summary>
public sealed class VideoView : Border
{
    private const double MaxPreviewWidth = 400;
    private const double MaxPreviewHeight = 320;

    private enum TransferKind { None, Play, Save }

    private readonly VideoBlock _video;
    private readonly StackPanel _previewContainer = new() { IsVisible = false };
    private readonly Button _previewButton = new();
    private readonly Image _thumbnail = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Path _previewPlayIcon = new() { Width = 20, Height = 20, Margin = new Thickness(2, 0, 0, 0) };
    private readonly Path _previewCancelIcon = new() { Width = 18, Height = 18, IsVisible = false };
    private readonly Button _footerPlayButton = new() { Padding = new Thickness(6), Margin = new Thickness(0, 0, 10, 0) };
    private readonly Path _footerPlayIcon = new() { Width = 16, Height = 16 };
    private readonly Path _footerCancelIcon = new() { Width = 12, Height = 12, Margin = new Thickness(2), IsVisible = false };
    private readonly TextBlock _status = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _progress = new() { Height = 4, MinWidth = 0, Margin = new Thickness(0, 5, 0, 3), IsVisible = false };
    private readonly Button _saveButton = new() { Padding = new Thickness(6), Margin = new Thickness(10, 0, 0, 0) };
    private readonly Path _saveIcon = new() { Width = 14, Height = 14 };
    private readonly Path _saveCancelIcon = new() { Width = 12, Height = 12, Margin = new Thickness(1), IsVisible = false };

    private CancellationTokenSource? _transfer;
    private TransferKind _transferKind;
    private bool _hasThumbnail;
    private bool _showingTemporaryStatus;
    private int _loadVersion;

    public VideoView(VideoBlock video)
    {
        _video = video;
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        ClipToBounds = true;
        MinWidth = 260;
        MaxWidth = MaxPreviewWidth;
        HorizontalAlignment = HorizontalAlignment.Left;
        Margin = new Thickness(0, 2);
        this.Bind(BackgroundProperty, this.GetResourceObservable("CodeBackgroundBrush"));
        this.Bind(BorderBrushProperty, this.GetResourceObservable("CodeBorderBrush"));

        BuildPreview();
        var footer = BuildFooter();

        Child = new StackPanel { Children = { _previewContainer, footer } };
        ShowIdle();
    }

    private void BuildPreview()
    {
        _previewPlayIcon.Classes.Add("icon");
        _previewPlayIcon.Bind(Path.DataProperty, this.GetResourceObservable("PlayIcon"));
        _previewPlayIcon.Bind(Path.StrokeProperty, this.GetResourceObservable("VideoOverlayForegroundBrush"));

        _previewCancelIcon.Classes.Add("icon");
        _previewCancelIcon.Bind(Path.DataProperty, this.GetResourceObservable("CloseIcon"));
        _previewCancelIcon.Bind(Path.StrokeProperty, this.GetResourceObservable("VideoOverlayForegroundBrush"));

        var playBadge = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(24),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Panel { Children = { _previewPlayIcon, _previewCancelIcon } },
        };
        playBadge.Classes.Add("videoPlayBadge");

        var overlay = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        overlay.Bind(Panel.BackgroundProperty, this.GetResourceObservable("VideoLetterboxBrush"));
        overlay.Children.Add(_thumbnail);
        overlay.Children.Add(playBadge);

        if (_video.Duration is { } duration && duration > TimeSpan.Zero)
        {
            var durationText = new TextBlock { Text = FormatDuration(duration) };
            durationText.Classes.Add("caption");
            durationText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("VideoOverlayForegroundBrush"));
            var durationBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = durationText,
            };
            durationBadge.Bind(BackgroundProperty, this.GetResourceObservable("VideoOverlayBrush"));
            overlay.Children.Add(durationBadge);
        }

        _previewButton.Classes.Add("videoPreview");
        _previewButton.Content = overlay;
        _previewButton.Click += OnPlayClick;

        var divider = new Border { Height = 1 };
        divider.Bind(BackgroundProperty, this.GetResourceObservable("CodeBorderBrush"));

        _previewContainer.Children.Add(_previewButton);
        _previewContainer.Children.Add(divider);
    }

    private Border BuildFooter()
    {
        _footerPlayIcon.Classes.Add("icon");
        _footerPlayIcon.Bind(Path.DataProperty, this.GetResourceObservable("PlayIcon"));
        _footerCancelIcon.Classes.Add("icon");
        _footerCancelIcon.Bind(Path.DataProperty, this.GetResourceObservable("CloseIcon"));
        _footerPlayButton.Classes.Add("icon");
        _footerPlayButton.Content = new Panel { Children = { _footerPlayIcon, _footerCancelIcon } };
        _footerPlayButton.Click += OnPlayClick;

        var name = new TextBlock { Text = _video.FileName, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(name, _video.FileName);
        _status.Classes.Add("caption");
        _status.Classes.Add("tertiary");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, _progress, _status } };

        _saveIcon.Classes.Add("icon");
        _saveIcon.Bind(Path.DataProperty, this.GetResourceObservable("DownloadIcon"));
        _saveCancelIcon.Classes.Add("icon");
        _saveCancelIcon.Bind(Path.DataProperty, this.GetResourceObservable("CloseIcon"));
        _saveButton.Classes.Add("icon");
        _saveButton.Content = new Panel { Children = { _saveIcon, _saveCancelIcon } };
        _saveButton.Click += OnSaveClick;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(_footerPlayButton);
        grid.Children.Add(text);
        grid.Children.Add(_saveButton);
        Grid.SetColumn(text, 1);
        Grid.SetColumn(_saveButton, 2);

        return new Border { Padding = new Thickness(10, 8, 6, 8), Child = grid };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MediaImageView.LoaderProperty)
            LoadThumbnail();
    }

    private async void LoadThumbnail()
    {
        var version = ++_loadVersion;
        if (MediaImageView.GetLoader(this) is not { } loader)
            return;
        var bitmap = await loader.LoadThumbnailAsync(_video.MxcUri);
        if (version != _loadVersion)
            return;
        if (bitmap == null)
        {
            SetThumbnail(null);
            return;
        }
        SetThumbnail(bitmap);
    }

    private void SetThumbnail(Bitmap? bitmap)
    {
        _hasThumbnail = bitmap != null;
        _thumbnail.Source = bitmap;
        if (bitmap != null)
        {
            var scale = Math.Min(1, Math.Min(MaxPreviewWidth / bitmap.Size.Width, MaxPreviewHeight / bitmap.Size.Height));
            _thumbnail.Width = Math.Round(bitmap.Size.Width * scale);
            _thumbnail.Height = Math.Round(bitmap.Size.Height * scale);
        }
        _previewContainer.IsVisible = _hasThumbnail;
        _footerPlayButton.IsVisible = !_hasThumbnail;
        if (_transferKind == TransferKind.None && !_showingTemporaryStatus)
            ShowIdle();
    }

    private async void OnPlayClick(object? sender, RoutedEventArgs e)
    {
        if (_transferKind == TransferKind.Play)
        {
            _transfer?.Cancel();
            return;
        }
        if (_transferKind != TransferKind.None)
            return;
        if (MediaImageView.GetLoader(this) is not { } loader || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        if (MediaLoader.ToTempFileName(_video.FileName, _video.MimeType) == null)
        {
            ShowIdle("Unsupported video format");
            return;
        }

        using var transfer = _transfer = new CancellationTokenSource();
        _transferKind = TransferKind.Play;
        string? failure = null;
        try
        {
            string path;
            if (loader.TryGetTempFile(_video.MxcUri, _video.FileName, _video.MimeType) is { } cached)
            {
                path = cached;
            }
            else
            {
                ShowProgress(0);
                path = await loader.DownloadToTempAsync(_video.MxcUri, _video.FileName, _video.MimeType,
                    new Progress<long>(ShowProgress), transfer.Token);
            }
            var storageFile = await topLevel.StorageProvider.TryGetFileFromPathAsync(path);
            var opened = storageFile != null && await topLevel.Launcher.LaunchFileAsync(storageFile);
            if (!opened)
                failure = "Couldn't open video";
        }
        catch (Exception ex)
        {
            failure = ex switch
            {
                OperationCanceledException => "Canceled",
                NotSupportedException => "Unsupported video format",
                _ => "Download failed",
            };
        }
        finally
        {
            _transfer = null;
            _transferKind = TransferKind.None;
        }
        ShowIdle(failure);
    }

    private async void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_transferKind == TransferKind.Save)
        {
            _transfer?.Cancel();
            return;
        }
        if (_transferKind != TransferKind.None)
            return;
        if (MediaImageView.GetLoader(this) is not { } loader || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        var target = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = FileRowView.ToSafeFileName(_video.FileName),
            ShowOverwritePrompt = true,
        });
        if (target == null)
            return;

        using var transfer = _transfer = new CancellationTokenSource();
        _transferKind = TransferKind.Save;
        ShowProgress(0);
        string? failure = null;
        try
        {
            await using (var stream = await target.OpenWriteAsync())
            {
                if (stream.CanSeek)
                    stream.SetLength(0);
                await loader.SaveAsync(_video.MxcUri, stream, new Progress<long>(ShowProgress), transfer.Token);
            }
        }
        catch (Exception ex)
        {
            failure = ex is OperationCanceledException ? "Canceled" : "Download failed";
            await TryDeleteAsync(target);
        }
        finally
        {
            _transfer = null;
            _transferKind = TransferKind.None;
        }
        ShowIdle(failure ?? "Saved");
    }

    private void ShowIdle(string? message = null)
    {
        _showingTemporaryStatus = message != null;
        _progress.IsVisible = false;
        var status = message ?? FormatMetadata(_video.Duration, _video.Size, includeDuration: !_hasThumbnail);
        _status.Text = status;
        _status.IsVisible = status != null;
        UpdateButtons();
    }

    private void ShowProgress(long written)
    {
        if (_transferKind == TransferKind.None)
            return;
        _showingTemporaryStatus = false;
        _progress.IsVisible = true;
        _progress.IsIndeterminate = _video.Size is not > 0;
        if (_video.Size is > 0 and var size)
        {
            _progress.Maximum = size;
            _progress.Value = Math.Min(written, size);
            _status.Text = $"{FileRowView.FormatSize(Math.Min(written, size))} of {FileRowView.FormatSize(size)}";
        }
        else
        {
            _status.Text = FileRowView.FormatSize(written);
        }
        _status.IsVisible = true;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var playing = _transferKind == TransferKind.Play;
        var saving = _transferKind == TransferKind.Save;

        _previewPlayIcon.IsVisible = !playing;
        _previewCancelIcon.IsVisible = playing;
        _previewButton.IsEnabled = !saving;
        ToolTip.SetTip(_previewButton, playing ? "Cancel" : "Play");

        _footerPlayIcon.IsVisible = !playing;
        _footerCancelIcon.IsVisible = playing;
        _footerPlayButton.IsEnabled = !saving;
        ToolTip.SetTip(_footerPlayButton, playing ? "Cancel" : "Play");

        _saveIcon.IsVisible = !saving;
        _saveCancelIcon.IsVisible = saving;
        _saveButton.IsEnabled = !playing;
        ToolTip.SetTip(_saveButton, saving ? "Cancel" : "Save");
    }

    private static async Task TryDeleteAsync(IStorageFile file)
    {
        try { await file.DeleteAsync(); }
        catch (Exception) { }
    }

    internal static string FormatDuration(TimeSpan duration)
    {
        var totalSeconds = Math.Max(0, (long)Math.Round(duration.TotalSeconds, MidpointRounding.AwayFromZero));
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}" : $"{minutes}:{seconds:00}";
    }

    internal static string? FormatMetadata(TimeSpan? duration, long? size, bool includeDuration)
    {
        var durationText = includeDuration && duration is { } length && length > TimeSpan.Zero ? FormatDuration(length) : null;
        var sizeText = size is { } bytes ? FileRowView.FormatSize(bytes) : null;
        return (durationText, sizeText) switch
        {
            ({ } d, { } s) => $"{d} · {s}",
            ({ } d, null) => d,
            (null, { } s) => s,
            _ => null,
        };
    }
}
