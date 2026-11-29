using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Asks before deleting <see cref="ChatViewModel.MessageToDelete"/>. Enter deletes, Esc cancels.</summary>
public partial class DeleteMessageDialog : UserControl
{
    private ChatViewModel? _viewModel;

    public DeleteMessageDialog()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = DataContext as ChatViewModel;
        if (_viewModel != null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatViewModel.MessageToDelete) && _viewModel?.MessageToDelete != null)
            Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_viewModel is not { } chat)
            return;
        if (e.Key == Key.Escape)
            chat.CancelDeleteCommand.Execute(null);
        else if (e.Key == Key.Enter)
            chat.ConfirmDeleteCommand.Execute(null);
        else
            return;
        e.Handled = true;
    }
}
