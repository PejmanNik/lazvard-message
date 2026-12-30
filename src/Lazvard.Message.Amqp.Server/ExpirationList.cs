namespace Lazvard.Message.Amqp.Server;

interface IExpirationList
{
    int Count { get; }

    bool TryAdd(BrokerMessage message);
    Result<BrokerMessage> TryGet(Guid lockToken, string holderLink);
    Result<BrokerMessage> TryRemove(Guid lockToken, string holderLink);
}

/// <summary>
/// Keeps the locked messages and reports each of them once, when its lock is expired.
/// An expired message can't be read or removed, even if it is not reported yet.
/// </summary>
public class ExpirationList : IExpirationList
{
    private static readonly TimeSpan maxDelay = TimeSpan.FromDays(1);

    private readonly Lock syncLock = new();
    private readonly Dictionary<(Guid, string), BrokerMessage> items = [];
    // can have stale entries for the removed or renewed messages, they are ignored when they are due
    private readonly PriorityQueue<(Guid, string), DateTime> expirations = new();
    private readonly Action<BrokerMessage> onExpiration;
    private readonly TimeProvider timeProvider;
    private readonly ITimer timer;
    private readonly CancellationToken stopToken;

    public ExpirationList(Action<BrokerMessage> onExpiration, TimeProvider timeProvider, CancellationToken stopToken)
    {
        this.onExpiration = onExpiration;
        this.timeProvider = timeProvider;
        this.stopToken = stopToken;

        timer = timeProvider.CreateTimer(
            _ => ReportExpiredItems(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        stopToken.Register(timer.Dispose);
    }

    public int Count
    {
        get
        {
            lock (syncLock) return items.Count;
        }
    }

    public bool TryAdd(BrokerMessage message)
    {
        var key = (message.LockToken, message.LockHolderLink);

        lock (syncLock)
        {
            if (!items.TryAdd(key, message))
            {
                return false;
            }

            var isEarliest = !expirations.TryPeek(out _, out var earliest) || message.LockedUntil < earliest;
            expirations.Enqueue(key, message.LockedUntil);

            if (isEarliest)
            {
                ScheduleNextCheck();
            }

            return true;
        }
    }

    public Result<BrokerMessage> TryGet(Guid lockToken, string holderLink)
    {
        lock (syncLock)
        {
            if (items.TryGetValue((lockToken, holderLink), out var message) && !IsExpired(message))
            {
                return message;
            }

            return Result.Fail();
        }
    }

    public Result<BrokerMessage> TryRemove(Guid lockToken, string holderLink)
    {
        lock (syncLock)
        {
            var message = TryGet(lockToken, holderLink);
            if (message.IsSuccess)
            {
                items.Remove((lockToken, holderLink));
            }

            return message;
        }
    }

    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    private bool IsExpired(BrokerMessage message) => message.LockedUntil <= UtcNow;

    private void ReportExpiredItems()
    {
        var expiredItems = new List<BrokerMessage>();

        lock (syncLock)
        {
            while (expirations.TryPeek(out var key, out var expiration) && expiration <= UtcNow)
            {
                expirations.Dequeue();

                if (items.TryGetValue(key, out var message) && IsExpired(message))
                {
                    items.Remove(key);
                    expiredItems.Add(message);
                }
            }

            ScheduleNextCheck();
        }

        // the items are already removed, so nobody else can settle them
        foreach (var item in expiredItems)
        {
            onExpiration(item);
        }
    }

    private void ScheduleNextCheck()
    {
        if (stopToken.IsCancellationRequested || !expirations.TryPeek(out _, out var earliest))
        {
            return;
        }

        var delay = Math.Ceiling((earliest - UtcNow).TotalMilliseconds);
        timer.Change(
            TimeSpan.FromMilliseconds(Math.Clamp(delay, 1, maxDelay.TotalMilliseconds)),
            Timeout.InfiniteTimeSpan);
    }
}
