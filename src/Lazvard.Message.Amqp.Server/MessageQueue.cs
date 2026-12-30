using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;
using System.Diagnostics.CodeAnalysis;

namespace Lazvard.Message.Amqp.Server;

public interface IMessageQueue
{
    /// <summary>
    /// Add the message to the queue, it's not available before its scheduled enqueue time
    /// </summary>
    /// <returns>The sequence number, a scheduled message gets a new one when it becomes available</returns>
    long Enqueue(AmqpMessage message);

    /// <summary>
    /// Remove all of the scheduled messages, or none of them if any of them is not scheduled anymore
    /// </summary>
    bool TryCancelScheduled(ReadOnlySpan<long> sequenceNumbers);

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
    Result<DateTime> TryRenewLocks(ReadOnlySpan<Guid> lockTokens, string linkName);

    bool IsLocked(Guid lockToken, string linkName);

    /// <summary>
    /// Release the lock and make the message available again,
    /// or dead-letter it when it has reached the maximum delivery count
    /// </summary>
    bool TryRelease(Guid lockToken, string linkName, AmqpMap? propertiesToModify = null);

    bool TryDefer(Guid lockToken, string linkName, AmqpMap? propertiesToModify = null);

    /// <summary>
    /// Release the lock and move the message to the dead-letter queue
    /// </summary>
    bool TryDeadletter(Guid lockToken, string linkName, AmqpMap? propertiesToModify = null);

    bool TryRemove(AmqpMessage message);

    /// <summary>
    /// Release the lock and remove the message from the queue
    /// </summary>
    bool TryRemove(Guid lockToken, string linkName);

    /// <summary>
    /// Lock all of the deferred messages, or none of them if any of them is not available
    /// </summary>
    Result<IReadOnlyList<AmqpMessage>> TryLockDeferred(ReadOnlySpan<long> sequenceNumbers, string linkName);

    /// <summary>
    /// Remove all of the deferred messages, or none of them if any of them is not available
    /// </summary>
    /// <param name="linkName">The link that holds the session, it's only required for the session messages</param>
    Result<IReadOnlyList<AmqpMessage>> TryRemoveDeferred(ReadOnlySpan<long> sequenceNumbers, string linkName = "");

    /// <param name="fromSequenceNumber">The first sequence number to return, inclusive</param>
    /// <param name="sessionId">Only return the messages of this session</param>
    IReadOnlyList<AmqpMessage> Peek(int maxMessages, long? fromSequenceNumber, string? sessionId = null);
}

public sealed partial class MessageQueue : ISessionMessageQueue, IDisposable
{
    // guards the messages and their state, the only other locks that can be acquired while holding it
    // are lockedItems' one and the ones of the dead-letter queue and the queues that forwardTo writes to
    private readonly Lock syncLock = new();
    private readonly Dictionary<long, BrokerMessage> items = [];
    // all of the messages in the order of the sequence number
    private BrokerMessage? firstItem;
    private BrokerMessage? lastItem;
    // can have stale entries for the messages that are not available anymore, they are ignored when they are dequeued
    private readonly PriorityQueue<BrokerMessage, long> availableItems = new();
    // has at least one count for each available item
    private readonly SemaphoreSlim semaphore = new(0);
    private readonly ExpirationList lockedItems;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<MessageQueue> logger;
    private readonly IMessageQueue? deadletterQueue;
    private readonly Action<AmqpMessage>? forwardTo;
    private readonly string name;
    private readonly int maxDeliveryCount;
    private readonly TimeSpan lockDuration;
    private readonly TimeSpan timeToLive;
    private long sequenceNo = 0;

    /// <param name="timeProvider">The source of the current time and the timers, the default is the system clock</param>
    /// <param name="forwardTo">
    /// Receives the messages when they are due, instead of making them available in this queue
    /// </param>
    public MessageQueue(
        TopicSubscriptionConfig topicSubscriptionConfig,
        CancellationToken stopToken,
        IMessageQueue? deadletterQueue,
        ILoggerFactory loggerFactory,
        TimeProvider? timeProvider = null,
        Action<AmqpMessage>? forwardTo = null)
    {
        name = topicSubscriptionConfig.FullName;
        maxDeliveryCount = topicSubscriptionConfig.MaxDeliveryCount;
        lockDuration = topicSubscriptionConfig.LockDuration.ToTimeSpan();
        timeToLive = topicSubscriptionConfig.TimeToLive.ToTimeSpan();
        logger = loggerFactory.CreateLogger<MessageQueue>();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        lockedItems = new ExpirationList(OnLockExpiration, this.timeProvider, stopToken);
        this.deadletterQueue = deadletterQueue;
        this.forwardTo = forwardTo;
        this.stopToken = stopToken;
        scheduleTimer = this.timeProvider.CreateTimer(
            _ => OnScheduleTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        stopToken.Register(scheduleTimer.Dispose);
        RequiresSession = topicSubscriptionConfig.RequiresSession;
    }

    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    private void OnLockExpiration(BrokerMessage message)
    {
        try
        {
            lock (syncLock)
            {
                Log.LockExpired(logger, message.SequenceNumber, name, message.LockToken);
                ReleaseMessage(message);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "can not release the expired message {MessageSeqNo} in subscription {Subscription}",
                message.SequenceNumber, name);
        }
    }

    public long Enqueue(AmqpMessage message)
    {
        return message.GetScheduledEnqueueTime() is { } dueTime && dueTime > UtcNow
            ? Schedule(message, dueTime)
            : EnqueueNow(message);
    }

    private long EnqueueNow(AmqpMessage message)
    {
        if (forwardTo is not null)
        {
            forwardTo(message);
            lock (syncLock) return ++sequenceNo;
        }

        var now = UtcNow;
        var storedMessage = CreateStoredMessage(message, now, AmqpMessageConstants.ActiveState);

        var header = storedMessage.Header;
        var messageTimeToLive = GetTimeToLive(header);
        // it's in milliseconds and can't hold more than 49 days, clients use the expiry time in that case
        header.Ttl = (uint)Math.Min(messageTimeToLive.TotalMilliseconds, uint.MaxValue);

        var properties = storedMessage.Properties;
        properties.CreationTime = now;
        properties.AbsoluteExpiryTime = messageTimeToLive < DateTime.MaxValue - now
            ? now + messageTimeToLive
            : DateTime.MaxValue;

        lock (syncLock)
        {
            if (RequiresSession && properties.GroupId is null)
            {
                return DeadletterWithoutSession(storedMessage);
            }

            var item = AddMessage(storedMessage);
            MakeAvailable(item);

            return item.SequenceNumber;
        }
    }

    private static AmqpMessage CreateStoredMessage(AmqpMessage message, DateTime enqueuedTime, object state)
    {
        var storedMessage = message.CreateStoredMessage();
        storedMessage.Header.DeliveryCount ??= 0;
        storedMessage.Properties.MessageId ??= Guid.NewGuid();

        var annotations = storedMessage.MessageAnnotations.Map;
        annotations[AmqpMessageConstants.EnqueuedTime] = enqueuedTime;
        annotations[AmqpMessageConstants.MessageState] = state;

        return storedMessage;
    }

    /// <summary>
    /// Add the stored message to the end of the queue with a new sequence number
    /// </summary>
    private BrokerMessage AddMessage(AmqpMessage storedMessage, bool isScheduled = false)
    {
        var messageSeqNo = ++sequenceNo;
        object boxedSeqNo = messageSeqNo;
        var annotations = storedMessage.MessageAnnotations.Map;
        annotations[AmqpMessageConstants.SequenceNumber] = boxedSeqNo;
        annotations[AmqpMessageConstants.EnqueueSequenceNumber] = boxedSeqNo;

        var item = new BrokerMessage(storedMessage, messageSeqNo) { IsScheduled = isScheduled };
        AddItem(item);

        return item;
    }

    private TimeSpan GetTimeToLive(Header header)
    {
        return header.Ttl is { } messageTtl && messageTtl < timeToLive.TotalMilliseconds
            ? TimeSpan.FromMilliseconds(messageTtl)
            : timeToLive;
    }

    private void AddItem(BrokerMessage item)
    {
        items.Add(item.SequenceNumber, item);
        if (RequiresSession && !item.IsScheduled) AddToSession(item);

        item.Previous = lastItem;
        if (lastItem is null) firstItem = item;
        else lastItem.Next = item;
        lastItem = item;
    }

    private void RemoveItem(BrokerMessage item)
    {
        items.Remove(item.SequenceNumber);
        item.IsAvailable = false;

        if (item.Previous is null) firstItem = item.Next;
        else item.Previous.Next = item.Next;

        if (item.Next is null) lastItem = item.Previous;
        else item.Next.Previous = item.Previous;

        item.Previous = item.Next = null;
        if (item.Session is not null) RemoveFromSession(item);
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

    private bool TryGetUnlocked(AmqpMessage message, [NotNullWhen(true)] out BrokerMessage? item)
    {
        return items.TryGetValue(message.GetSequenceNumber(), out item)
            && !item.IsLocked && !item.IsDeferred && !item.IsScheduled;
    }

    private void MakeAvailable(BrokerMessage item)
    {
        if (!item.IsAvailable)
        {
            item.IsAvailable = true;

            if (item.Session is not null)
            {
                MakeAvailableInSession(item, item.Session);
                return;
            }

            availableItems.Enqueue(item, item.SequenceNumber);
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
                while (availableItems.TryDequeue(out var item, out _))
                {
                    if (item.IsAvailable)
                    {
                        item.IsAvailable = false;
                        return item.Message;
                    }
                }
            }
        }
    }

    public Result<AmqpMessage> TryLock(AmqpMessage message, string linkName)
    {
        lock (syncLock)
        {
            return TryGetUnlocked(message, out var item) && CanLock(item, linkName) ? LockMessage(item, linkName) : Result.Fail();
        }
    }

    private AmqpMessage LockMessage(BrokerMessage item, string linkName)
    {
        var lockedUntil = item.Session?.Lock?.LockedUntil ?? UtcNow + lockDuration;
        var lockToken = Guid.NewGuid();

        // create it first, so a failure doesn't leave a locked message behind
        var copy = item.Message.CreateLockedCopy(lockToken, lockedUntil);

        item.IsAvailable = false;

        item.Lock(lockToken, lockedUntil, linkName);
        if (item.Session is not null) item.Session.AddLocked(item);
        else lockedItems.TryAdd(item);

        Log.MessageLocked(logger, lockToken, lockedUntil, item.SequenceNumber, name);

        return copy;
    }

    public bool IsLocked(Guid lockToken, string linkName)
    {
        if (!RequiresSession) return lockedItems.TryGet(lockToken, linkName).IsSuccess;

        lock (syncLock)
        {
            return GetSession(linkName)?.LockedItems.ContainsKey(lockToken) == true;
        }
    }

    /// <summary>
    /// Remove the lock, but the message is still marked as locked
    /// </summary>
    private Result<BrokerMessage> TryRemoveLock(Guid lockToken, string linkName)
    {
        if (!RequiresSession) return lockedItems.TryRemove(lockToken, linkName);

        return GetSession(linkName)?.LockedItems.Remove(lockToken, out var item) == true ? item : Result.Fail();
    }

    public Result<DateTime> TryRenewLocks(ReadOnlySpan<Guid> lockTokens, string linkName)
    {
        // the lock of the session should be renewed instead
        if (RequiresSession) return Result.Fail();

        lock (syncLock)
        {
            foreach (var lockToken in lockTokens)
            {
                if (!IsLocked(lockToken, linkName)) return Result.Fail();
            }

            var lockedUntil = UtcNow + lockDuration;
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

    public bool TryRelease(Guid lockToken, string linkName, AmqpMap? propertiesToModify = null)
    {
        lock (syncLock)
        {
            var item = TryRemoveLock(lockToken, linkName);
            if (!item.IsSuccess) return false;

            item.Value.Message.SetApplicationProperties(propertiesToModify);
            ReleaseMessage(item.Value);

            return true;
        }
    }

    private void ReleaseMessage(BrokerMessage item, bool isDeliveryCounted = true)
    {
        item.Unlock();

        if (item.IsDeferred)
        {
            return;
        }

        if (!isDeliveryCounted)
        {
            MakeAvailable(item);
            return;
        }

        item.Message.IncreaseDeliveryCount();
        Log.DeliveryCountIncreased(logger, item.Message.Header.DeliveryCount, item.SequenceNumber, name);

        if (deadletterQueue is not null && item.Message.Header.DeliveryCount >= maxDeliveryCount)
        {
            logger.LogWarning("message {MessageSeqNo} in subscription {Subscription} has reached the maximum delivery count {MaxDeliveryCount} and will be dead-lettered",
              item.SequenceNumber, name, maxDeliveryCount);

            item.Message.SetApplicationProperties(DeadLetterProperties.AddTo(
                null,
                DeadLetterProperties.MaxDeliveryCountExceeded,
                $"Message could not be consumed after {maxDeliveryCount} delivery attempts."));
            MoveToDeadletter(item, deadletterQueue);

            return;
        }

        MakeAvailable(item);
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

            var messages = new AmqpMessage[sequenceNumbers.Length];
            for (var i = 0; i < messages.Length; i++)
            {
                messages[i] = LockMessage(items[sequenceNumbers[i]], linkName);
            }

            return messages;
        }
    }

    public Result<IReadOnlyList<AmqpMessage>> TryRemoveDeferred(ReadOnlySpan<long> sequenceNumbers, string linkName = "")
    {
        lock (syncLock)
        {
            if (!AreDeferred(sequenceNumbers, linkName)) return Result.Fail();

            var messages = new AmqpMessage[sequenceNumbers.Length];
            for (var i = 0; i < messages.Length; i++)
            {
                var item = items[sequenceNumbers[i]];
                messages[i] = item.Message.CreateCopy();
                RemoveItem(item);
            }

            return messages;
        }
    }

    private bool AreDeferred(ReadOnlySpan<long> sequenceNumbers, string linkName)
    {
        for (var i = 0; i < sequenceNumbers.Length; i++)
        {
            if (!items.TryGetValue(sequenceNumbers[i], out var item)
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
            var from = fromSequenceNumber ?? 0;
            if (!items.TryGetValue(from, out var item))
            {
                item = firstItem;
                while (item is not null && item.SequenceNumber < from) item = item.Next;
            }

            // copy them as the stored message can be changed after releasing the lock
            var messages = new List<AmqpMessage>(Math.Clamp(maxMessages, 0, items.Count));
            for (; item is not null && messages.Count < maxMessages; item = item.Next)
            {
                if (sessionId is null || sessionId == item.Message.Properties.GroupId)
                {
                    messages.Add(item.Message.CreateCopy());
                }
            }

            return messages;
        }
    }

    public void Dispose()
    {
        scheduleTimer.Dispose();
        semaphore.Dispose();
    }
}
