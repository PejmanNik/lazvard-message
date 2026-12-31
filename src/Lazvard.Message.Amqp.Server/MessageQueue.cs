using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;
using System.Diagnostics.CodeAnalysis;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Moves the messages between their states, from when they are enqueued until they are removed.
/// The derived classes decide which messages are available and who can lock them
/// </summary>
public abstract class MessageQueue : IMessageQueue, IDisposable
{
    // guards the messages and their state, it's shared with the derived class, the scheduler and the expirations.
    // The only other locks that can be acquired while holding it are the locked items' one and the ones of the dead-letter queue
    private protected readonly Lock syncLock = new();
    private protected readonly MessageStore messages = new();
    private readonly MessageScheduler<BrokerMessage> scheduler;
    private readonly DueTimeList expirations;
    private readonly StoredMessageFactory messageFactory;
    private protected readonly TimeProvider timeProvider;
    private protected readonly ILogger logger;
    private protected readonly IMessageQueue? deadletterQueue;
    private protected readonly string name;
    private readonly TimeSpan lockDuration;
    private readonly int maxDeliveryCount;
    private readonly bool isDeadletteringExpired;

    /// <param name="timeProvider">The source of the current time and the timers, the default is the system clock</param>
    private protected MessageQueue(
        string name,
        MessageEntityConfig config,
        CancellationToken stopToken,
        IMessageQueue? deadletterQueue,
        ILoggerFactory loggerFactory,
        TimeProvider? timeProvider)
    {
        if (config.RequiresSession != RequiresSession)
        {
            throw new ArgumentException(
                $"{GetType().Name} can't be used for '{name}', {nameof(config.RequiresSession)} is {config.RequiresSession}.",
                nameof(config));
        }

        this.name = name;
        this.deadletterQueue = deadletterQueue;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        logger = loggerFactory.CreateLogger<MessageQueue>();
        lockDuration = config.LockDuration.ToTimeSpan();
        maxDeliveryCount = config.MaxDeliveryCount;
        isDeadletteringExpired = config.DeadLetteringOnMessageExpiration;
        messageFactory = new(config);
        scheduler = new(name, syncLock, EnqueueScheduled, this.timeProvider, logger, stopToken);
        expirations = new(name, syncLock, OnMessageExpiration, this.timeProvider, logger, stopToken);
    }

    public abstract bool RequiresSession { get; }

    private protected DateTime UtcNow => timeProvider.GetUtcDateTime();

    private protected DateTime NewLockExpiry => UtcNow + lockDuration;

    // syncLock should be held to call any of these methods

    /// <summary>
    /// A new message is added, but it's not available yet. It's not called for the scheduled messages
    /// </summary>
    private protected virtual void OnAdded(BrokerMessage item) { }

    /// <summary>
    /// A message that is not locked is removed, or its lock is already removed. The message can be a scheduled one
    /// </summary>
    private protected abstract void OnRemoved(BrokerMessage item);

    /// <summary>
    /// Let the receivers know about the message, unless it's already available
    /// </summary>
    private protected abstract void MakeAvailable(BrokerMessage item);

    private protected abstract bool CanLock(BrokerMessage item, string linkName);

    /// <summary>
    /// The time that the lock expires, if the message is locked now
    /// </summary>
    private protected abstract DateTime GetLockExpiry(BrokerMessage item);

    /// <summary>
    /// Keep a message that is just locked, it's not available anymore
    /// </summary>
    private protected abstract void OnLocked(BrokerMessage item);

    /// <summary>
    /// Remove the lock, but the message is still marked as locked
    /// </summary>
    private protected abstract Result<BrokerMessage> TryRemoveLock(Guid lockToken, string linkName);

    public long Enqueue(AmqpMessage message)
    {
        return message.GetScheduledEnqueueTime() is { } dueTime && dueTime > UtcNow
            ? Schedule(message, dueTime)
            : EnqueueNow(message);
    }

    private long EnqueueNow(AmqpMessage message)
    {
        var now = UtcNow;
        var storedMessage = messageFactory.Create(message, now, AmqpMessageConstants.ActiveState);
        var expiresAt = messageFactory.SetExpiration(storedMessage, now);

        lock (syncLock) return AddActive(storedMessage, expiresAt);
    }

    /// <summary>
    /// Add the stored message and make it available. syncLock should be held to call it
    /// </summary>
    private protected virtual long AddActive(AmqpMessage storedMessage, DateTime expiresAt)
    {
        var item = messages.Add(storedMessage, expiresAt);
        OnAdded(item);
        if (expiresAt < DateTime.MaxValue) expirations.Add(item.SequenceNumber, expiresAt);
        MakeAvailable(item);
        Log.MessageWritten(logger, item.SequenceNumber, name);

        return item.SequenceNumber;
    }

    /// <summary>
    /// Keep the message until it's due. It can be peeked or canceled, but it doesn't belong to its session yet
    /// </summary>
    private long Schedule(AmqpMessage message, DateTime dueTime)
    {
        var storedMessage = messageFactory.Create(message, UtcNow, AmqpMessageConstants.ScheduledState);

        lock (syncLock)
        {
            var item = messages.Add(storedMessage, DateTime.MaxValue, isScheduled: true);
            scheduler.Add(item.SequenceNumber, dueTime, item);

            return item.SequenceNumber;
        }
    }

    private long EnqueueScheduled(BrokerMessage item)
    {
        RemoveItem(item);
        // it's like a message that is sent just now, so it gets a new sequence number
        return EnqueueNow(item.Message);
    }

    public bool TryCancelScheduled(ReadOnlySpan<long> sequenceNumbers)
    {
        lock (syncLock) return scheduler.TryCancel(sequenceNumbers, RemoveItem);
    }

    private void OnMessageExpiration(long sequenceNumber)
    {
        // a locked message can still be settled, it expires when it's released. A deferred message never expires
        if (messages.TryGet(sequenceNumber, out var item) && !item.IsLocked && !item.IsDeferred)
        {
            ExpireMessage(item);
        }
    }

    private void ExpireMessage(BrokerMessage item)
    {
        var target = isDeadletteringExpired ? deadletterQueue : null;
        Log.MessageExpired(logger, item.SequenceNumber, name, target is not null);

        if (target is null)
        {
            RemoveItem(item);
            return;
        }

        MoveToDeadletter(item, target, DeadLetterProperties.Expired, "The message expired and was dead lettered.");
    }

    private void RemoveItem(BrokerMessage item)
    {
        messages.Remove(item);
        expirations.Remove(item.SequenceNumber, item.ExpiresAt);
        OnRemoved(item);
    }

    private protected bool TryGetUnlocked(AmqpMessage message, [NotNullWhen(true)] out BrokerMessage? item)
    {
        return messages.TryGet(message.GetSequenceNumber(), out item)
            && !item.IsLocked && !item.IsDeferred && !item.IsScheduled;
    }

    public Result<AmqpMessage> TryLock(AmqpMessage message, string linkName)
    {
        lock (syncLock)
        {
            return TryGetUnlocked(message, out var item) && CanLock(item, linkName)
                ? LockMessage(item, linkName)
                : Result.Fail();
        }
    }

    private AmqpMessage LockMessage(BrokerMessage item, string linkName)
    {
        var lockedUntil = GetLockExpiry(item);
        var lockToken = Guid.NewGuid();

        // create it first, so a failure doesn't leave a locked message behind
        var copy = item.Message.CreateLockedCopy(lockToken, lockedUntil);

        item.Lock(lockToken, lockedUntil, linkName);
        OnLocked(item);
        Log.MessageLocked(logger, lockToken, lockedUntil, item.SequenceNumber, name);

        return copy;
    }

    public abstract bool IsLocked(Guid lockToken, string linkName);

    public abstract Result<DateTime> TryRenewLocks(ReadOnlySpan<Guid> lockTokens, string linkName);

    public bool TryDeadletter(Guid lockToken, string linkName, AmqpMap? propertiesToModify = null)
    {
        if (deadletterQueue is null)
        {
            return false;
        }

        lock (syncLock)
        {
            var item = TryRemoveLock(lockToken, linkName);
            if (!item.IsSuccess) return false;

            item.Value.Message.SetApplicationProperties(propertiesToModify);
            MoveToDeadletter(item.Value, deadletterQueue);

            return true;
        }
    }

    private void MoveToDeadletter(BrokerMessage item, IMessageQueue target)
    {
        target.Enqueue(item.Message);
        RemoveItem(item);
    }

    private void MoveToDeadletter(BrokerMessage item, IMessageQueue target, string reason, string description)
    {
        EnqueueToDeadletter(item.Message, target, reason, description);
        RemoveItem(item);
    }

    private protected static long EnqueueToDeadletter(AmqpMessage message, IMessageQueue target, string reason, string description)
    {
        message.SetApplicationProperties(DeadLetterProperties.AddTo(null, reason, description));
        return target.Enqueue(message);
    }

    public bool TryRelease(Guid lockToken, string linkName, AmqpMap? propertiesToModify = null)
    {
        lock (syncLock)
        {
            var item = TryRemoveLock(lockToken, linkName);
            if (!item.IsSuccess) return false;

            item.Value.Message.SetApplicationProperties(propertiesToModify);
            ReleaseMessage(item.Value, isDeliveryCounted: true);

            return true;
        }
    }

    /// <summary>
    /// Make a message available again after its lock is removed. syncLock should be held to call it
    /// </summary>
    private protected void ReleaseMessage(BrokerMessage item, bool isDeliveryCounted)
    {
        item.Unlock();

        if (item.IsDeferred)
        {
            return;
        }

        if (isDeliveryCounted)
        {
            item.Message.IncreaseDeliveryCount();
            Log.DeliveryCountIncreased(logger, item.Message.Header.DeliveryCount, item.SequenceNumber, name);
        }

        if (isDeliveryCounted && deadletterQueue is not null && item.Message.Header.DeliveryCount >= maxDeliveryCount)
        {
            logger.LogWarning("message {MessageSeqNo} in subscription {Subscription} has reached the maximum delivery count {MaxDeliveryCount} and will be dead-lettered",
              item.SequenceNumber, name, maxDeliveryCount);

            MoveToDeadletter(item, deadletterQueue, DeadLetterProperties.MaxDeliveryCountExceeded,
                $"Message could not be consumed after {maxDeliveryCount} delivery attempts.");

            return;
        }

        // it's protected from the expiration only as long as it's locked
        if (item.ExpiresAt <= UtcNow) ExpireMessage(item);
        else MakeAvailable(item);
    }

    public bool TryRemove(Guid lockToken, string linkName)
    {
        lock (syncLock)
        {
            var item = TryRemoveLock(lockToken, linkName);
            if (!item.IsSuccess) return false;

            RemoveItem(item.Value);
            return true;
        }
    }

    public bool TryRemove(AmqpMessage message)
    {
        lock (syncLock)
        {
            if (!TryGetUnlocked(message, out var item))
            {
                return false;
            }

            RemoveItem(item);
            return true;
        }
    }

    public bool TryDefer(Guid lockToken, string linkName, AmqpMap? propertiesToModify = null)
    {
        lock (syncLock)
        {
            var item = TryRemoveLock(lockToken, linkName);
            if (!item.IsSuccess) return false;

            item.Value.Defer();
            item.Value.Message.SetApplicationProperties(propertiesToModify);
            item.Value.Message.SetMessageState(AmqpMessageConstants.DeferredState);

            return true;
        }
    }

    public Result<IReadOnlyList<AmqpMessage>> TryLockDeferred(ReadOnlySpan<long> sequenceNumbers, string linkName)
    {
        lock (syncLock)
        {
            if (!AreDeferred(sequenceNumbers, linkName)) return Result.Fail();

            var result = new AmqpMessage[sequenceNumbers.Length];
            for (var i = 0; i < result.Length; i++)
            {
                result[i] = LockMessage(messages[sequenceNumbers[i]], linkName);
            }

            return result;
        }
    }

    public Result<IReadOnlyList<AmqpMessage>> TryRemoveDeferred(ReadOnlySpan<long> sequenceNumbers, string linkName = "")
    {
        lock (syncLock)
        {
            if (!AreDeferred(sequenceNumbers, linkName)) return Result.Fail();

            var result = new AmqpMessage[sequenceNumbers.Length];
            for (var i = 0; i < result.Length; i++)
            {
                var item = messages[sequenceNumbers[i]];
                result[i] = item.Message.CreateCopy();
                RemoveItem(item);
            }

            return result;
        }
    }

    private bool AreDeferred(ReadOnlySpan<long> sequenceNumbers, string linkName)
    {
        for (var i = 0; i < sequenceNumbers.Length; i++)
        {
            if (!messages.TryGet(sequenceNumbers[i], out var item)
                || !item.IsDeferred
                || item.IsLocked
                || !CanLock(item, linkName)
                // the same message can't be received twice
                || sequenceNumbers[..i].Contains(sequenceNumbers[i]))
            {
                return false;
            }
        }

        return true;
    }

    public IReadOnlyList<AmqpMessage> Peek(int maxMessages, long? fromSequenceNumber, string? sessionId = null)
    {
        lock (syncLock)
        {
            // copy them as the stored message can be changed after releasing the lock
            return messages.GetFrom(fromSequenceNumber ?? 0)
                .Where(x => sessionId is null || sessionId == x.Message.Properties.GroupId)
                .Take(maxMessages)
                .Select(x => x.Message.CreateCopy())
                .ToArray();
        }
    }

    public virtual void Dispose()
    {
        scheduler.Dispose();
        expirations.Dispose();
    }
}
