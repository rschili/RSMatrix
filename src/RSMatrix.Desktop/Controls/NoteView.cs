using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;

namespace RSMatrix.Desktop.Controls;

/// <summary>
/// A short note in a tinted box with an icon: grey with an info icon, or amber with a warning icon when
/// <see cref="IsWarning"/> is set. Errors stay plain red text.
/// </summary>
public sealed class NoteView : Border
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<NoteView, string?>(nameof(Text));
    public static readonly StyledProperty<bool> IsWarningProperty = AvaloniaProperty.Register<NoteView, bool>(nameof(IsWarning));

    private readonly Path _icon = new() { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

    public NoteView()
    {
        Classes.Add("note");
        _icon.Classes.Add("icon");
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        Grid.SetColumn(_text, 1);
        grid.Children.Add(_icon);
        grid.Children.Add(_text);
        Child = grid;
        UpdateKind();
    }

    protected override Type StyleKeyOverride => typeof(Border);

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool IsWarning
    {
        get => GetValue(IsWarningProperty);
        set => SetValue(IsWarningProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
            _text.Text = Text;
        else if (change.Property == IsWarningProperty)
            UpdateKind();
    }

    private void UpdateKind()
    {
        Classes.Set("warning", IsWarning);
        _icon.Bind(Path.DataProperty, this.GetResourceObservable(IsWarning ? "WarningIcon" : "InfoIcon"));
    }
}
