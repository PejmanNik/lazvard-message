namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// The state of a message in a queue. It's not thread-safe, the queue that owns it is responsible for the synchronization
/// </summary>
public sealed class BrokerMessage
{
    public AmqpMessage Message { get; }
    public long SequenceNumber { get; }
    public bool IsDeferred { get; private set; }
    public bool IsLocked { get; private set; }
    public DateTime LockedUntil { get; private set; }
    public Guid LockToken { get; private set; }
    public string LockHolderLink { get; private set; } = "";

    // the queue keeps the messages in a linked list, so it doesn't need to allocate a node for each of them
    internal BrokerMessage? Previous { get; set; }
    internal BrokerMessage? Next { get; set; }
    // a scheduled message is replaced with a new one when it's due
    internal bool IsScheduled { get; init; }
    internal DateTime ExpiresAt { get; init; } = DateTime.MaxValue;
    internal static IComparer<BrokerMessage> SequenceNumberComparer { get; } =
        Comparer<BrokerMessage>.Create((x, y) => x.SequenceNumber.CompareTo(y.SequenceNumber));
    // only the queues that require session set it
    internal MessageSession? Session { get; set; }

    public BrokerMessage(AmqpMessage message, long sequenceNumber = 0)
    {
        Message = message;
        SequenceNumber = sequenceNumber;
    }

    public BrokerMessage Defer()
    {
        AssertIsLocked(true);
        Unlock();
        IsDeferred = true;

        return this;
    }

    public BrokerMessage Lock(Guid lockToken, DateTime lockedUntil, string lockHolderLink)
    {
        AssertIsLocked(false);
        IsLocked = true;
        LockedUntil = lockedUntil;
        LockToken = lockToken;
        LockHolderLink = lockHolderLink;

        return this;
    }

    public BrokerMessage RenewLock(DateTime lockedUntil)
    {
        AssertIsLocked(true);
        LockedUntil = lockedUntil;

        return this;
    }

    public BrokerMessage Unlock()
    {
        IsLocked = false;
        LockedUntil = default;
        LockToken = default;
        LockHolderLink = "";

        return this;
    }

    private void AssertIsLocked(bool isLocked)
    {
        if (IsLocked != isLocked)
        {
            throw new InvalidOperationException($"The message {SequenceNumber} status is invalid.");
        }
    }
}
