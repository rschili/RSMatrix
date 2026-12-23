using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using RSMatrix.Desktop.ViewModels;

namespace RSMatrix.Desktop.Views;

/// <summary>Shows a <see cref="QuestionViewModel"/>. Enter picks its <see cref="QuestionViewModel.EnterChoice"/>, Esc the first choice.</summary>
public partial class QuestionDialog : UserControl
{
    public QuestionDialog()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FocusDialog();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is QuestionViewModel)
            FocusDialog();
    }

    private void FocusDialog()
        => Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is QuestionViewModel { HasInput: true })
                Input.Focus();
            else
                Focus();
        });

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is not QuestionViewModel question)
            return;
        var choice = e.Key switch
        {
            Key.Escape => question.Choices[0],
            Key.Enter => question.EnterChoice,
            _ => null,
        };
        if (choice == null)
            return;
        question.AnswerCommand.Execute(choice);
        e.Handled = true;
    }
}
