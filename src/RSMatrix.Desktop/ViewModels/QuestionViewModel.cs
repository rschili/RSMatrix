using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RSMatrix.Desktop.ViewModels;

/// <summary>A question over the chat, like "Delete message?". The choices show left to right; Esc picks the first one.</summary>
/// <param name="quote">Shown in a box below the title, like the message to delete.</param>
/// <param name="inputPlaceholder">Shows a text field with this placeholder; the choices read <see cref="InputText"/>.</param>
/// <param name="isPassword">Hides what the user types into the text field.</param>
public sealed partial class QuestionViewModel(string title, string text, IReadOnlyList<QuestionChoice> choices, string? quote = null,
    string? inputPlaceholder = null, bool isPassword = false, string? warning = null) : ObservableObject
{
    public string? AccountId { get; internal set; }

    public IssueReport? Report { get; init; }

    public PendingRoomViewModel? PendingRoom { get; init; }

    public string Title { get; } = title;

    public string Text { get; } = text;

    public IReadOnlyList<QuestionChoice> Choices { get; } = choices;

    public string? Quote { get; } = quote;

    public bool HasQuote => Quote != null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    public partial string? Warning { get; set; } = warning;

    public bool HasWarning => Warning != null;

    public string? InputPlaceholder { get; } = inputPlaceholder;

    public bool HasInput => InputPlaceholder != null;

    public bool IsPassword { get; } = isPassword;

    [ObservableProperty]
    public partial string InputText { get; set; } = "";

    internal Func<QuestionChoice, Task>? OnAnswer { get; set; }

    /// <summary>The choice Enter picks, if any.</summary>
    public QuestionChoice? EnterChoice => Choices.FirstOrDefault(c => c is { IsAccent: true, RequiresClick: false });

    [RelayCommand]
    private Task AnswerAsync(QuestionChoice? choice)
        => choice != null && OnAnswer != null ? OnAnswer(choice) : Task.CompletedTask;
}

/// <param name="Pick">Runs once the question is closed.</param>
/// <param name="IsAccent">Drawn as the main button. Enter picks it.</param>
/// <param name="RequiresClick">For actions that can't be undone: Enter doesn't pick it.</param>
public sealed record QuestionChoice(string Text, Func<Task> Pick, bool IsAccent = false, bool RequiresClick = false)
{
    public static QuestionChoice Cancel(string text = "Cancel") => new(text, () => Task.CompletedTask);
}
