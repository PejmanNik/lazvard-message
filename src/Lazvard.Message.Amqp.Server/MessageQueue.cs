using Lazvard.Message.Amqp.Server.Constants;
using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Azure.Amqp;
using Microsoft.Extensions.Logging;

namespace Lazvard.Message.Amqp.Server;

using MessageProperties = IEnumerable<KeyValuePair<string, object>>;

public interface IMessageQueue
{
    long Enqueue(AmqpMessage message);

    /// <summary>
    /// Wait for the available message with the lowest sequence number
    /// </summary>
    ValueTask<AmqpMessage> DequeueAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Make a dequeued message available again
    /// </summary>
    bool TryReEnqueue(AmqpMessage message);

    Result<AmqpMessage> TryLock(AmqpMessage message, string linkName);

    /// <summary>
    /// Renew all of the locks, or none of them if any of them is lost
    /// </summary>
    Result<DateTime> TryRenewLocks(IReadOnlyCollection<Guid> lockTokens, string linkName);

    bool IsLocked(Guid lockToken, string linkName);

    /// <summary>
    /// Release the lock and make the message available again,
    /// or dead-letter it when it has reached the maximum delivery count
    /// </summary>
    bool TryRelease(Guid lockToken, string linkName, MessageProperties? propertiesToModify = null);

    bool TryDefer(Guid lockToken, string linkName, MessageProperties? propertiesToModify = null);

    /// <summary>
    /// Release the lock and move the message to the dead-letter queue
    /// </summary>
    bool TryDeadletter(Guid lockToken, string linkName, MessageProperties? propertiesToModify = null);

    bool TryRemove(AmqpMessage message);

    /// <summary>
    /// Release the lock and remove the message from the queue
    /// </summary>
    bool TryRemove(Guid lockToken, string linkName);

    /// <summary>
    /// Lock all of the deferred messages, or none of them if any of them is not available
    /// </summary>
    Result<IReadOnlyList<AmqpMessage>> TryLockDeferred(IReadOnlyCollection<long> sequenceNumbers, string linkName);

    /// <summary>
    /// Remove all of the deferred messages, or none of them if any of them is not available
    /// </summary>
    Result<IReadOnlyList<AmqpMessage>> TryRemoveDeferred(IReadOnlyCollection<long> sequenceNumbers);

    /// <param name="fromSequenceNumber">The first sequence number to return, inclusive</param>
    IReadOnlyList<AmqpMessage> Peek(int maxMessages, long? fromSequenceNumber);
}

public sealed class MessageQueue : IMessageQueue, IDisposable
{
    // guards the messages and their content, the only other lock that can be
    // acquired while holding it is the dead-letter queue's one
    private readonly object syncLock = new();
    private readonly SortedDictionary<long, BrokerMessage> items = [];
    private readonly SortedSet<long> availableItems = [];
    // has at least one count for each available item
    private readonly SemaphoreSlim semaphore = new(0);
    private readonly ExpirationList lockedItems;
    private readonly ILogger<MessageQueue> logger;
    private readonly TopicSubscriptionConfig config;
    private readonly IMessageQueue? deadletterQueue;
    private long sequenceNo = 0;

    public MessageQueue(TopicSubscriptionConfig topicSubscriptionConfig, CancellationToken stopToken, IMessageQueue? deadletterQueue, ILoggerFactory loggerFactory)
    {
        config = topicSubscriptionConfig;
        logger = loggerFactory.CreateLogger<MessageQueue>();
        lockedItems = new ExpirationList(OnLockExpiration, stopToken);
        this.deadletterQueue = deadletterQueue;
    }

    private void OnLockExpiration(BrokerMessage message)
    {
        try
        {
            logger.LogTrace("message {MessageSeqNo} in subscription {Subscription} with lock {LockId} expired and requeued",
                message.TraceId, config.FullName, message.LockToken);

            lock (syncLock)
            {
                ReleaseMessage(message);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "can not release the expired message {MessageSeqNo} in subscription {Subscription}",
                message.TraceId, config.FullName);
        }
    }

    public long Enqueue(AmqpMessage message)
    {
        var clonedMessage = message.Clone(true);
        var now = DateTime.UtcNow;
        var timeToLive = GetTimeToLive(clonedMessage);

        clonedMessage.MessageAnnotations.Map[AmqpMessageConstants.EnqueuedTime] = now;
        clonedMessage.MessageAnnotations.Map[AmqpMessageConstants.MessageState] = (int)MessageState.Active;

        clonedMessage.Header.DeliveryCount ??= 0;
        clonedMessage.Properties.MessageId ??= Guid.NewGuid();
        clonedMessage.Properties.CreationTime = now;
        clonedMessage.Properties.AbsoluteExpiryTime = timeToLive < DateTime.MaxValue - now
            ? now + timeToLive
            : DateTime.MaxValue;
        // the header is in milliseconds and can't hold more than 49 days, clients use the expiry time in that case
        clonedMessage.Header.Ttl = (uint)Math.Min(timeToLive.TotalMilliseconds, uint.MaxValue);

        lock (syncLock)
        {
            var messageSeqNo = ++sequenceNo;
            clonedMessage.MessageAnnotations.Map[AmqpMessageConstants.SequenceNumber] = messageSeqNo;
            clonedMessage.MessageAnnotations.Map[AmqpMessageConstants.EnqueueSequenceNumber] = messageSeqNo;

            items.Add(messageSeqNo, new BrokerMessage(clonedMessage));
            MakeAvailable(messageSeqNo);

            return messageSeqNo;
        }
    }

    private TimeSpan GetTimeToLive(AmqpMessage message)
    {
        var timeToLive = config.TimeToLive.ToTimeSpan();

        if (message.Header.Ttl is { } messageTtl && messageTtl < timeToLive.TotalMilliseconds)
        {
            return TimeSpan.FromMilliseconds(messageTtl);
        }

        return timeToLive;
    }

    public bool TryReEnqueue(AmqpMessage message)
    {
        lock (syncLock)
        {
            var messageSeqNo = message.GetSequenceNumber();
            if (!items.TryGetValue(messageSeqNo, out var item) || item.IsLocked || item.IsDeferred)
            {
                return false;
            }

            MakeAvailable(messageSeqNo);
            return true;
        }
    }

    private void MakeAvailable(long messageSeqNo)
    {
        if (availableItems.Add(messageSeqNo))
        {
            semaphore.Release();
        }
    }

    public async ValueTask<AmqpMessage> DequeueAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            await semaphore.WaitAsync(cancellationToken);

            lock (syncLock)
            {
                // it's empty when the message was removed before being dequeued
                if (availableItems.Count > 0)
                {
                    var messageSeqNo = availableItems.Min;
                    availableItems.Remove(messageSeqNo);

                    return items[messageSeqNo].Message;
                }
            }
        }
    }

    public Result<AmqpMessage> TryLock(AmqpMessage message, string linkName)
    {
        lock (syncLock)
        {
            if (!items.TryGetValue(message.GetSequenceNumber(), out var item) || item.IsLocked || item.IsDeferred)
            {
                return Result.Fail();
            }

            return LockMessage(item, linkName);
        }
    }

    private AmqpMessage LockMessage(BrokerMessage message, string linkName)
    {
        var lockedUntil = DateTime.UtcNow + config.LockDuration;
        var lockToken = Guid.NewGuid();

        // clone it first, so a failure doesn't leave a locked message behind
        var clonedMessage = message.Message.Clone(true);
        clonedMessage.DeliveryTag = new ArraySegment<byte>(lockToken.ToByteArray());
        clonedMessage.MessageAnnotations.Map[AmqpMessageConstants.LockedUntil] = lockedUntil;
        clonedMessage.DeliveryAnnotations.Map[AmqpMessageConstants.LockToken] = lockToken;

        var lockedMessage = message.Lock(lockToken, lockedUntil, linkName);
        lockedItems.TryAdd(lockedMessage);
        availableItems.Remove(message.SequenceNumber);
        items[message.SequenceNumber] = lockedMessage;

        logger.LogTrace("add lock {LockId} until {LockedUntil} for message {MessageSeqNo} in subscription {Subscription}",
            lockToken, lockedUntil.Ticks, message.TraceId, config.FullName);

        return clonedMessage;
    }

    public bool IsLocked(Guid lockToken, string linkName)
    {
        return lockedItems.TryGet(lockToken, linkName).IsSuccess;
    }

    public Result<DateTime> TryRenewLocks(IReadOnlyCollection<Guid> lockTokens, string linkName)
    {
        lock (syncLock)
        {
            if (lockTokens.Count == 0 || !lockTokens.All(x => IsLocked(x, linkName)))
            {
                return Result.Fail();
            }

            var lockedUntil = DateTime.UtcNow + config.LockDuration;
            foreach (var lockToken in lockTokens)
            {
                var message = lockedItems.TryRemove(lockToken, linkName);
                // expired after the check
                if (!message.IsSuccess) return Result.Fail();

                var lockedMessage = message.Value.RenewLock(lockedUntil);
                lockedItems.TryAdd(lockedMessage);
                items[lockedMessage.SequenceNumber] = lockedMessage;
            }

            return lockedUntil;
        }
    }

    public bool TryDeadletter(Guid lockToken, string linkName, MessageProperties? propertiesToModify = null)
    {
        if (deadletterQueue is null)
        {
            return false;
        }

        lock (syncLock)
        {
            var message = lockedItems.TryRemove(lockToken, linkName);
            if (!message.IsSuccess) return false;

            message.Value.Message.SetApplicationProperties(propertiesToModify);
            MoveToDeadletter(message.Value, deadletterQueue);

            return true;
        }
    }

    private void MoveToDeadletter(BrokerMessage message, IMessageQueue target)
    {
        target.Enqueue(message.Message);
        items.Remove(message.SequenceNumber);
    }

    public bool TryRelease(Guid lockToken, string linkName, MessageProperties? propertiesToModify = null)
    {
        lock (syncLock)
        {
            var message = lockedItems.TryRemove(lockToken, linkName);
            if (!message.IsSuccess) return false;

            message.Value.Message.SetApplicationProperties(propertiesToModify);
            ReleaseMessage(message.Value);

            return true;
        }
    }

    private void ReleaseMessage(BrokerMessage message)
    {
        items[message.SequenceNumber] = message.Unlock();

        if (message.IsDeferred)
        {
            return;
        }

        message.Message.IncreaseDeliveryCount();
        logger.LogTrace("increase delivery count to {DeliveryCount} for message {MessageSeqNo} in subscription {Subscription}",
           message.Message.Header.DeliveryCount, message.TraceId, config.FullName);

        if (deadletterQueue is not null && message.Message.Header.DeliveryCount >= config.MaxDeliveryCount)
        {
            logger.LogWarning("message {MessageSeqNo} in subscription {Subscription} has reached the maximum delivery count {MaxDeliveryCount} and will be dead-lettered",
              message.TraceId, config.FullName, config.MaxDeliveryCount);

            message.Message.SetApplicationProperties(DeadLetterProperties.Create(
                DeadLetterProperties.MaxDeliveryCountExceeded,
                $"Message could not be consumed after {config.MaxDeliveryCount} delivery attempts."));
            MoveToDeadletter(message, deadletterQueue);

            return;
        }

        MakeAvailable(message.SequenceNumber);
    }

    public bool TryRemove(Guid lockToken, string linkName)
    {
        lock (syncLock)
        {
            var message = lockedItems.TryRemove(lockToken, linkName);
            return message.IsSuccess && items.Remove(message.Value.SequenceNumber);
        }
    }

    public bool TryRemove(AmqpMessage message)
    {
        lock (syncLock)
        {
            var messageSeqNo = message.GetSequenceNumber();
            if (!items.TryGetValue(messageSeqNo, out var item) || item.IsLocked)
            {
                return false;
            }

            availableItems.Remove(messageSeqNo);
            return items.Remove(messageSeqNo);
        }
    }

    public bool TryDefer(Guid lockToken, string linkName, MessageProperties? propertiesToModify = null)
    {
        lock (syncLock)
        {
            var message = lockedItems.TryRemove(lockToken, linkName);
            if (!message.IsSuccess) return false;

            var deferredMessage = message.Value.Defer();
            deferredMessage.Message.SetApplicationProperties(propertiesToModify);
            deferredMessage.Message.MessageAnnotations.Map[AmqpMessageConstants.MessageState] = (int)MessageState.Deferred;
            items[deferredMessage.SequenceNumber] = deferredMessage;

            return true;
        }
    }

    public Result<IReadOnlyList<AmqpMessage>> TryLockDeferred(IReadOnlyCollection<long> sequenceNumbers, string linkName)
    {
        lock (syncLock)
        {
            var messages = GetDeferredMessages(sequenceNumbers);
            if (!messages.IsSuccess) return Result.Fail();

            return messages.Value.Select(x => LockMessage(x, linkName)).ToArray();
        }
    }

    public Result<IReadOnlyList<AmqpMessage>> TryRemoveDeferred(IReadOnlyCollection<long> sequenceNumbers)
    {
        lock (syncLock)
        {
            var messages = GetDeferredMessages(sequenceNumbers);
            if (!messages.IsSuccess) return Result.Fail();

            foreach (var message in messages.Value)
            {
                items.Remove(message.SequenceNumber);
            }

            return messages.Value.Select(x => x.Message).ToArray();
        }
    }

    private Result<BrokerMessage[]> GetDeferredMessages(IReadOnlyCollection<long> sequenceNumbers)
    {
        var messages = new List<BrokerMessage>();
        foreach (var sequenceNumber in sequenceNumbers.Distinct())
        {
            if (!items.TryGetValue(sequenceNumber, out var message) || !message.IsDeferred || message.IsLocked)
            {
                return Result.Fail();
            }

            messages.Add(message);
        }

        return messages.ToArray();
    }

    public IReadOnlyList<AmqpMessage> Peek(int maxMessages, long? fromSequenceNumber)
    {
        lock (syncLock)
        {
            // clone them as the content of a message can be changed after releasing the lock
            return items
                .SkipWhile(x => x.Key < fromSequenceNumber)
                .Take(maxMessages)
                .Select(x => x.Value.Message.Clone(true))
                .ToArray();
        }
    }

    public void Dispose()
    {
        semaphore.Dispose();
    }
}
