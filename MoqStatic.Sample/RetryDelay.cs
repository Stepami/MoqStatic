namespace Demo;

public sealed class RetryDelay(CancellationTokenSource cancellation)
{
    public Task WaitAsync(int milliseconds) => Task.Delay(milliseconds, cancellation.Token);

    public void Cancel() => cancellation.Cancel();
}
