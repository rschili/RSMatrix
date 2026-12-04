namespace RSMatrix.Models;

/// <summary>
/// Lets a room's new messages reach the server in the order they were sent: each waits until the earlier ones finished,
/// whether they succeeded or failed.
/// </summary>
internal sealed class SendQueue
{
    private readonly Lock _lock = new();
    private Task _last = Task.CompletedTask;

    /// <summary>Takes the next place in line. Dispose the turn once the send finished.</summary>
    public SendTurn Enter()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            var previous = _last;
            _last = done.Task;
            return new SendTurn(previous, done);
        }
    }
}

internal sealed class SendTurn(Task previous, TaskCompletionSource done) : IDisposable
{
    /// <summary>Completes once all earlier sends of the room finished.</summary>
    public Task WaitAsync(CancellationToken cancellationToken) => previous.WaitAsync(cancellationToken);

    // A turn cancelled while waiting still lets the next one go only after the earlier sends.
    public void Dispose() => previous.ContinueWith(_ => done.TrySetResult(), CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
