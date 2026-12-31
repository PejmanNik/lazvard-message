namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Delivers each message to any of the receivers, and each message has its own lock
/// </summary>
public sealed class SharedMessageQueue : MessageQueue, ISharedMessageQueue
{
    private readonly SortedSet<BrokerMessage> availableItems = new(BrokerMessage.SequenceNumberComparer);
    // has at least one count for each available item
    private readonly SemaphoreSlim semaphore = new(0);
    private readonly ExpirationList lockedItems;

    /// <inheritdoc/>
    public SharedMessageQueue(
        string name,
        MessageEntityConfig config,
        CancellationToken stopToken,
        IMessageQueue? deadletterQueue,
        ILoggerFactory loggerFactory,
        TimeProvider? timeProvider = null)
        : base(name, config, stopToken, deadletterQueue, loggerFactory, timeProvider)
    {
        lockedItems = new ExpirationList(OnLockExpiration, this.timeProvider, stopToken);
    }

    public override bool RequiresSession => false;

    public async ValueTask<AmqpMessage> DequeueAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            await semaphore.WaitAsync(cancellationToken);

            lock (syncLock)
            {
                // it can be locked or removed in the meantime
                if (availableItems.Min is { } item)
                {
                    availableItems.Remove(item);
                    return item.Message;
                }
            }
        }
    }

    public bool TryReEnqueue(AmqpMessage message)
    {
        lock (syncLock)
        {
            if (!TryGetUnlocked(message, out var item))
            {
                return false;
            }

            MakeAvailable(item);
            return true;
        }
    }

    private protected override void OnRemoved(BrokerMessage item) => availableItems.Remove(item);

    private protected override void MakeAvailable(BrokerMessage item)
    {
        if (availableItems.Add(item)) semaphore.Release();
    }

    private protected override bool CanLock(BrokerMessage item, string linkName) => true;

    private protected override DateTime GetLockExpiry(BrokerMessage item) => NewLockExpiry;

    private protected override void OnLocked(BrokerMessage item)
    {
        availableItems.Remove(item);
        lockedItems.TryAdd(item);
    }

    public override bool IsLocked(Guid lockToken, string linkName) => lockedItems.TryGet(lockToken, linkName).IsSuccess;

    private protected override Result<BrokerMessage> TryRemoveLock(Guid lockToken, string linkName) =>
        lockedItems.TryRemove(lockToken, linkName);

    public override Result<DateTime> TryRenewLocks(ReadOnlySpan<Guid> lockTokens, string linkName)
    {
        lock (syncLock)
        {
            foreach (var lockToken in lockTokens)
            {
                if (!IsLocked(lockToken, linkName)) return Result.Fail();
            }

            var lockedUntil = NewLockExpiry;
            foreach (var lockToken in lockTokens)
            {
                var item = lockedItems.TryRemove(lockToken, linkName);
                // expired after the check
                if (!item.IsSuccess) return Result.Fail();

                lockedItems.TryAdd(item.Value.RenewLock(lockedUntil));
            }

            return lockTokens.IsEmpty ? Result.Fail() : lockedUntil;
        }
    }

    private void OnLockExpiration(BrokerMessage item)
    {
        try
        {
            lock (syncLock)
            {
                Log.LockExpired(logger, item.SequenceNumber, name, item.LockToken);
                ReleaseMessage(item, isDeliveryCounted: true);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "can not release the expired message {MessageSeqNo} in subscription {Subscription}",
                item.SequenceNumber, name);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        semaphore.Dispose();
    }
}
