namespace RSMatrix.Desktop.ViewModels;

/// <summary>A question over the chat, like "Delete message?". The choices show left to right; Esc picks the first one.</summary>
/// <param name="Quote">Shown in a box below the title, like the message to delete.</param>
public sealed record QuestionViewModel(string Title, string Text, IReadOnlyList<QuestionChoice> Choices, string? Quote = null)
{
    public bool HasQuote => Quote != null;
}

/// <param name="Pick">Runs once the question is closed.</param>
/// <param name="IsAccent">The choice Enter picks, drawn as the main button.</param>
public sealed record QuestionChoice(string Text, Func<Task> Pick, bool IsAccent = false)
{
    public static QuestionChoice Cancel(string text = "Cancel") => new(text, () => Task.CompletedTask);
}
