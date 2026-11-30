using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Path = Avalonia.Controls.Shapes.Path;

namespace RSMatrix.Desktop.Controls;

/// <summary>A small icon button that copies <see cref="Text"/> and shows a check mark for a moment.</summary>
public sealed class CopyButton : Button
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<CopyButton, string?>(nameof(Text));

    private readonly Path _icon = new() { Width = 14, Height = 14 };
    private IDisposable? _resetTimer;

    public CopyButton()
    {
        Classes.Add("icon");
        Padding = new Thickness(5);
        _icon.Classes.Add("icon");
        _icon.Bind(Path.DataProperty, this.GetResourceObservable("CopyIcon"));
        Content = _icon;
    }

    protected override Type StyleKeyOverride => typeof(Button);

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override async void OnClick()
    {
        base.OnClick();
        if (Text is not { } text || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        await clipboard.SetTextAsync(text);
        _icon.Bind(Path.DataProperty, this.GetResourceObservable("CheckIcon"));
        _resetTimer?.Dispose();
        _resetTimer = DispatcherTimer.RunOnce(
            () => _icon.Bind(Path.DataProperty, this.GetResourceObservable("CopyIcon")), TimeSpan.FromSeconds(1.5));
    }
}
