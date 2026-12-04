internal static class WorkerTestWait
{
    internal static async Task WithinAsync(Task task, string label, int seconds)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { await task.WaitAsync(deadline.Token); }
        catch (OperationCanceledException error) when (error.CancellationToken == deadline.Token)
        {
            throw new InvalidOperationException(label, error);
        }
    }

    internal static async Task<T> WithinAsync<T>(Task<T> task, string label, int seconds)
    {
        await WithinAsync((Task)task, label, seconds);
        return await task;
    }

    internal static async Task UntilAsync(Func<bool> condition, string failure, int seconds,
        int pollMilliseconds, Func<string>? describe = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        if (await PollTimeoutAsync(condition, deadline.Token, pollMilliseconds) is { } error)
        {
            string message = describe is null ? failure : failure + ": " + describe();
            throw new InvalidOperationException(message, error);
        }
    }

    internal static async Task<bool> MetAsync(Func<bool> condition, CancellationToken deadline, int pollMilliseconds) =>
        await PollTimeoutAsync(condition, deadline, pollMilliseconds) is null;

    private static async Task<OperationCanceledException?> PollTimeoutAsync(Func<bool> condition,
        CancellationToken deadline, int pollMilliseconds)
    {
        while (!condition())
        {
            try { await Task.Delay(pollMilliseconds, deadline); }
            catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
            {
                return condition() ? null : error;
            }
        }
        return null;
    }
}
