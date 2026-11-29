using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Shows <see cref="ChatViewModel.Question"/>. Enter picks the accent choice, Esc the first one.</summary>
public partial class QuestionDialog : UserControl
{
    private ChatViewModel? _viewModel;

    public QuestionDialog()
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
        if (e.PropertyName == nameof(ChatViewModel.Question) && _viewModel?.Question != null)
            Dispatcher.UIThread.Post(() =>
            {
                if (_viewModel?.Question?.HasInput == true)
                    Input.Focus();
                else
                    Focus();
            });
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_viewModel?.Question is not { } question)
            return;
        var choice = e.Key switch
        {
            Key.Escape => question.Choices[0],
            Key.Enter => question.Choices.FirstOrDefault(c => c.IsAccent),
            _ => null,
        };
        if (choice == null)
            return;
        _viewModel.AnswerCommand.Execute(choice);
        e.Handled = true;
    }
}
