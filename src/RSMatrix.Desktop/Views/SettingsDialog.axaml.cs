using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Esc cancels.</summary>
public partial class SettingsDialog : UserControl
{
    public SettingsDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape || DataContext is not SettingsViewModel settings)
            return;
        settings.CancelCommand.Execute(null);
        e.Handled = true;
    }

    private void OnFilterInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not SettingsViewModel settings || !settings.AddFilterRuleCommand.CanExecute(null))
            return;
        settings.AddFilterRuleCommand.Execute(null);
        e.Handled = true;
    }
}
