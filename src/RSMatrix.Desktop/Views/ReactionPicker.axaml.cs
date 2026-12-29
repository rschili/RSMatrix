using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class ReactionPicker : UserControl
{
    public ReactionPicker()
    {
        InitializeComponent();
    }

    public event Action<string>? Picked;

    private void OnEmojiClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: string key })
            Picked?.Invoke(key);
    }

    private void OnReactionChanged(object? sender, TextChangedEventArgs e)
    {
        SendButton.IsEnabled = ReactionChoices.CustomKey(ReactionBox.Text) != null;
        LengthError.IsVisible = !SendButton.IsEnabled && !string.IsNullOrWhiteSpace(ReactionBox.Text);
    }

    private void OnReactionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SendCustomReaction();
        }
    }

    private void OnSendClick(object? sender, RoutedEventArgs e) => SendCustomReaction();

    private void SendCustomReaction()
    {
        if (ReactionChoices.CustomKey(ReactionBox.Text) is { } key)
            Picked?.Invoke(key);
    }
}
