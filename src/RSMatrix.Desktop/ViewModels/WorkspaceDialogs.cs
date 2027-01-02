using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace RSMatrix.Desktop.ViewModels;

public sealed partial class WorkspaceDialog(ChatViewModel? chat, object content) : ObservableObject
{
    public ChatViewModel? Chat { get; } = chat;
    public object Content { get; } = content;

    [ObservableProperty]
    public partial bool IsTop { get; internal set; }
}

/// <summary>Dialogs opened by the user can nest. Incoming requests wait until the window is free.</summary>
public sealed class WorkspaceDialogs
{
    private readonly List<WorkspaceDialog> _waiting = [];
    public ObservableCollection<WorkspaceDialog> OpenDialogs { get; } = [];
    public bool IsOpen => OpenDialogs.Count != 0;
    internal WorkspaceDialog? Top => OpenDialogs.LastOrDefault();
    public QuestionViewModel? Question => Top?.Content as QuestionViewModel;
    internal bool HasMultipleAccounts { get; set; }
    internal event Action? VisibilityChanged;

    internal bool CanShowIncoming
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            ShowNext();
        }
    } = true;

    internal T? Get<T>(ChatViewModel chat) where T : class
        => OpenDialogs.LastOrDefault(item => item.Chat == chat && item.Content is T)?.Content as T;

    internal QuestionViewModel? PendingIssueWarning(ChatViewModel chat)
        => _waiting.FirstOrDefault(item => item.Chat == chat && item.Content is QuestionViewModel { Report: not null })?.Content as QuestionViewModel;

    internal T? Open<T>(ChatViewModel chat, Func<Action, T> create, bool whenFree = false) where T : class
    {
        if (chat.IsDisposed)
            return null;
        T? content = null;
        content = create(() => Close(content!));
        if (!whenFree && Get<T>(chat) is { } previous)
            Remove(previous);
        Add(new(chat, content), whenFree);
        return content;
    }

    internal Task<bool> ConfirmQuitAsync()
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Answer(bool quit)
        {
            answer.SetResult(quit);
            return Task.CompletedTask;
        }

        ShowQuestion(null, new QuestionViewModel("Quit RSMatrix?", "This will close all chat windows.",
            [new("Cancel", () => Answer(false)), new("Quit", () => Answer(true), IsAccent: true, RequiresClick: true)]), whenFree: false);
        return answer.Task;
    }

    internal void Ask(ChatViewModel? chat, QuestionViewModel question, bool incoming)
        => ShowQuestion(chat, question, whenFree: incoming || Question != null);

    private void ShowQuestion(ChatViewModel? chat, QuestionViewModel question, bool whenFree)
    {
        if (chat?.IsDisposed == true)
            return;
        if (chat != null && (HasMultipleAccounts || chat.AccountSettings != null))
            question.AccountId = chat.CurrentUser.UserId;
        question.OnAnswer = choice =>
        {
            if (Question != question || !question.Choices.Contains(choice))
                return Task.CompletedTask;
            Close(question);
            return choice.Pick();
        };
        Add(new(chat, question), whenFree);
    }

    private void Add(WorkspaceDialog dialog, bool whenFree)
    {
        if (whenFree && (IsOpen || !CanShowIncoming || dialog.Chat?.SecurityScreen != null))
        {
            _waiting.Add(dialog);
            return;
        }
        if (IsOpen)
            OpenDialogs[^1].IsTop = false;
        dialog.IsTop = true;
        OpenDialogs.Add(dialog);
        if (dialog.Content is UploadViewModel upload)
            _ = upload.LoadAsync();
        VisibilityChanged?.Invoke();
        dialog.Chat?.OnDialogVisibilityChanged();
    }

    internal void Close(object content)
    {
        if (_waiting.RemoveAll(item => item.Content == content) != 0)
            return;
        if (Remove(content) is { } dialog)
            AfterClose(dialog.Chat);
    }

    private WorkspaceDialog? Remove(object content)
    {
        if (OpenDialogs.FirstOrDefault(item => item.Content == content) is not { } dialog)
            return null;
        OpenDialogs.Remove(dialog);
        (content as IDisposable)?.Dispose();
        return dialog;
    }

    internal void Clear(ChatViewModel chat)
    {
        _waiting.RemoveAll(item => item.Chat == chat);
        var dialogs = OpenDialogs.Where(item => item.Chat == chat).ToArray();
        if (dialogs.Length == 0)
            return;
        foreach (var dialog in dialogs)
        {
            Remove(dialog.Content);
            if (dialog.Content is UserVerificationViewModel user)
                _ = user.DismissAsync();
            if (dialog.Content is DeviceVerificationRequestViewModel device)
                _ = device.DismissAsync();
        }
        AfterClose(chat);
    }

    private void AfterClose(ChatViewModel? chat)
    {
        if (IsOpen)
            OpenDialogs[^1].IsTop = true;
        if (!ShowNext())
            VisibilityChanged?.Invoke();
        chat?.OnDialogVisibilityChanged();
    }

    internal bool ShowNext()
    {
        if (IsOpen || !CanShowIncoming)
            return false;
        var index = _waiting.FindIndex(item => item.Chat?.SecurityScreen == null);
        if (index < 0)
            return false;
        var next = _waiting[index];
        _waiting.RemoveAt(index);
        Add(next, whenFree: false);
        return true;
    }
}
