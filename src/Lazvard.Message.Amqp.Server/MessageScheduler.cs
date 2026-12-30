namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Keeps the scheduled items and reports each of them when it's due, in the order of the due time and the sequence number.
/// It shares the lock of its owner, which should be held to call any of the methods, and it's held while reporting the items
/// </summary>
internal sealed class MessageScheduler<T> : IDisposable
{
    private readonly Dictionary<long, (DateTime DueTime, T Item)> items = [];
    private readonly SortedSet<(DateTime DueTime, long SequenceNumber)> order = [];
    private readonly Lock syncLock;
    private readonly Func<T, long> enqueue;
    private readonly TimeProvider timeProvider;
    private readonly CancellationToken stopToken;
    private readonly ILogger logger;
    private readonly string name;
    private readonly ITimer timer;

    /// <param name="enqueue">Make the due item available, and return its new sequence number</param>
    public MessageScheduler(
        string name,
        Lock syncLock,
        Func<T, long> enqueue,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationToken stopToken)
    {
        this.name = name;
        this.syncLock = syncLock;
        this.enqueue = enqueue;
        this.timeProvider = timeProvider;
        this.logger = logger;
        this.stopToken = stopToken;

        timer = timeProvider.CreateTimer(_ => EnqueueDueItems(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        stopToken.Register(timer.Dispose);
    }

    public void Add(long sequenceNumber, DateTime dueTime, T item)
    {
        items.Add(sequenceNumber, (dueTime, item));
        order.Add((dueTime, sequenceNumber));
        if (order.Min.SequenceNumber == sequenceNumber) SetTimer();

        Log.MessageScheduled(logger, sequenceNumber, dueTime, name);
    }

    /// <summary>
    /// Remove all of the items, or none of them if any of them is not scheduled anymore
    /// </summary>
    public bool TryCancel(ReadOnlySpan<long> sequenceNumbers, Action<T>? onCanceled = null)
    {
        foreach (var sequenceNumber in sequenceNumbers)
        {
            if (!items.ContainsKey(sequenceNumber)) return false;
        }

        foreach (var sequenceNumber in sequenceNumbers)
        {
            // the same number can be repeated
            if (!items.Remove(sequenceNumber, out var scheduled)) continue;

            // the timer doesn't need to change, it ignores the canceled items
            order.Remove((scheduled.DueTime, sequenceNumber));
            onCanceled?.Invoke(scheduled.Item);
        }

        return true;
    }

    private void SetTimer()
    {
        if (stopToken.IsCancellationRequested || order.Count == 0) return;

        timer.FireAt(order.Min.DueTime, timeProvider);
    }

    private void EnqueueDueItems()
    {
        lock (syncLock)
        {
            while (order.Count > 0 && order.Min is var next && next.DueTime <= timeProvider.GetUtcDateTime())
            {
                order.Remove(next);
                items.Remove(next.SequenceNumber, out var scheduled);

                try
                {
                    Log.ScheduledMessageEnqueued(logger, next.SequenceNumber, enqueue(scheduled.Item), name);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "can not enqueue the scheduled message {MessageSeqNo} in {Name}",
                        next.SequenceNumber, name);
                }
            }

            SetTimer();
        }
    }

    public void Dispose() => timer.Dispose();
}
