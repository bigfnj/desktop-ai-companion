internal static class WorkerTestWait
{
    internal static async Task UntilAsync(Func<bool> condition, string failure, int seconds,
        int pollMilliseconds, Func<string>? describe = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!condition())
        {
            try { await Task.Delay(pollMilliseconds, deadline.Token); }
            catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
            {
                if (condition()) return;
                string message = describe is null ? failure : failure + ": " + describe();
                throw new InvalidOperationException(message, error);
            }
        }
    }
}
