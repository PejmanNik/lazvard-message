namespace Lazvard.Message.Amqp.Server.Helpers;

/// <summary>
/// A signal that is set while nobody is waiting is kept for the next waiter
/// </summary>
public sealed class AsyncAutoResetEvent
{
    private readonly object syncLock = new();
    private readonly SemaphoreSlim semaphore = new(0, 1);

    public Task WaitAsync(CancellationToken stopToken)
    {
        return semaphore.WaitAsync(stopToken);
    }

    public void Set()
    {
        lock (syncLock)
        {
            if (semaphore.CurrentCount == 0)
            {
                semaphore.Release();
            }
        }
    }
}
