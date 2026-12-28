using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

public partial class MalformedEventDialog : UserControl
{
    public MalformedEventDialog() => InitializeComponent();

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || DataContext is not MalformedEventViewModel warning)
            return;
        warning.CloseCommand.Execute(null);
        e.Handled = true;
    }

    private async void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MalformedEventViewModel warning || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;
        bool opened;
        try
        {
            var folder = Directory.CreateDirectory(warning.LogDirectory);
            opened = await topLevel.Launcher.LaunchDirectoryInfoAsync(folder);
        }
        catch (Exception)
        {
            opened = false;
        }
        if (opened)
            warning.CloseCommand.Execute(null);
        else
            warning.ErrorText = "Couldn't open the log folder.";
    }
}
