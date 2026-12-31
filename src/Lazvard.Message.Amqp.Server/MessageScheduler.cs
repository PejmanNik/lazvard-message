namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Keeps the scheduled items and enqueues each of them when it's due.
/// It shares the lock of its owner, see <see cref="DueTimeList"/>
/// </summary>
internal sealed class MessageScheduler<T> : IDisposable
{
    private readonly Dictionary<long, (DateTime DueTime, T Item)> items = [];
    private readonly DueTimeList dueTimes;
    private readonly Func<T, long> enqueue;
    private readonly ILogger logger;
    private readonly string name;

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
        this.enqueue = enqueue;
        this.logger = logger;
        dueTimes = new(name, syncLock, EnqueueDueItem, timeProvider, logger, stopToken);
    }

    public void Add(long sequenceNumber, DateTime dueTime, T item)
    {
        items.Add(sequenceNumber, (dueTime, item));
        dueTimes.Add(sequenceNumber, dueTime);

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

            dueTimes.Remove(sequenceNumber, scheduled.DueTime);
            onCanceled?.Invoke(scheduled.Item);
        }

        return true;
    }

    private void EnqueueDueItem(long sequenceNumber)
    {
        if (items.Remove(sequenceNumber, out var scheduled))
        {
            Log.ScheduledMessageEnqueued(logger, sequenceNumber, enqueue(scheduled.Item), name);
        }
    }

    public void Dispose() => dueTimes.Dispose();
}
