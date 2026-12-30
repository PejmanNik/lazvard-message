namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Sends each message to all of the subscriptions, a scheduled message stays in the topic until it's due
/// </summary>
internal sealed class Topic : IMessageTarget, IDisposable
{
    // guards the sequence number and the scheduler, the locks of the subscriptions can be acquired while holding it
    private readonly Lock syncLock = new();
    private readonly IReadOnlyList<IMessageTarget> subscriptions;
    private readonly TimeProvider timeProvider;
    private readonly MessageScheduler<AmqpMessage> scheduler;
    private long sequenceNo = 0;

    // each subscription decides about its own messages, as the others can accept them
    public bool RequiresSession => false;

    public Topic(
        string name,
        IReadOnlyList<IMessageTarget> subscriptions,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        CancellationToken stopToken)
    {
        this.subscriptions = subscriptions;
        this.timeProvider = timeProvider;
        scheduler = new(name, syncLock, EnqueueNow, timeProvider, loggerFactory.CreateLogger<Topic>(), stopToken);
    }

    public long Enqueue(AmqpMessage message)
    {
        if (subscriptions.Count == 0)
        {
            throw new AmqpException(AmqpErrorCode.NotAllowed, "There is no subscriber in the topic to process this message");
        }

        return message.GetScheduledEnqueueTime() is { } dueTime && dueTime > timeProvider.GetUtcDateTime()
            ? Schedule(message, dueTime)
            : EnqueueNow(message);
    }

    private long EnqueueNow(AmqpMessage message)
    {
        foreach (var subscription in subscriptions) subscription.Enqueue(message);

        lock (syncLock) return ++sequenceNo;
    }

    private long Schedule(AmqpMessage message, DateTime dueTime)
    {
        // the received message can't be kept, its buffer goes back to the pool
        var storedMessage = message.CreateStoredMessage();
        // it should be the same in all of the subscriptions
        storedMessage.Properties.MessageId ??= Guid.NewGuid();

        lock (syncLock)
        {
            var messageSeqNo = ++sequenceNo;
            scheduler.Add(messageSeqNo, dueTime, storedMessage);

            return messageSeqNo;
        }
    }

    public bool TryCancelScheduled(ReadOnlySpan<long> sequenceNumbers)
    {
        lock (syncLock) return scheduler.TryCancel(sequenceNumbers);
    }

    public void Dispose() => scheduler.Dispose();
}
