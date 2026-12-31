namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Keeps sequence numbers and reports each of them once when it's due, in the order of the due time and the sequence number.
/// It shares the lock of its owner, which should be held to call any of the methods, and it's held while reporting them
/// </summary>
internal sealed class DueTimeList : IDisposable
{
    private readonly SortedSet<(DateTime DueTime, long SequenceNumber)> items = [];
    private readonly Lock syncLock;
    private readonly Action<long> onDue;
    private readonly TimeProvider timeProvider;
    private readonly CancellationToken stopToken;
    private readonly ILogger logger;
    private readonly string name;
    private readonly ITimer timer;

    public DueTimeList(
        string name,
        Lock syncLock,
        Action<long> onDue,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationToken stopToken)
    {
        this.name = name;
        this.syncLock = syncLock;
        this.onDue = onDue;
        this.timeProvider = timeProvider;
        this.logger = logger;
        this.stopToken = stopToken;

        timer = timeProvider.CreateTimer(_ => ReportDueItems(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        stopToken.Register(timer.Dispose);
    }

    public void Add(long sequenceNumber, DateTime dueTime)
    {
        items.Add((dueTime, sequenceNumber));
        if (items.Min.SequenceNumber == sequenceNumber) SetTimer();
    }

    public void Remove(long sequenceNumber, DateTime dueTime)
    {
        // the timer doesn't need to change, it's set again when there is nothing to report
        items.Remove((dueTime, sequenceNumber));
    }

    private void SetTimer()
    {
        if (stopToken.IsCancellationRequested || items.Count == 0) return;

        timer.FireAt(items.Min.DueTime, timeProvider);
    }

    private void ReportDueItems()
    {
        lock (syncLock)
        {
            while (items.Count > 0 && items.Min is var next && next.DueTime <= timeProvider.GetUtcDateTime())
            {
                items.Remove(next);

                try
                {
                    onDue(next.SequenceNumber);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "can not process the due message {MessageSeqNo} in {Name}", next.SequenceNumber, name);
                }
            }

            SetTimer();
        }
    }

    public void Dispose() => timer.Dispose();
}
