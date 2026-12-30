using Lazvard.Message.Amqp.Server.Constants;

namespace Lazvard.Message.Amqp.Server;

public sealed partial class MessageQueue
{
    // the scheduled messages in the order that they are due, guarded by syncLock
    private readonly SortedSet<(DateTime DueTime, long SequenceNumber)> scheduledItems = [];
    private readonly ITimer scheduleTimer;
    private readonly CancellationToken stopToken;

    /// <summary>
    /// Keep the message until it's due. It can be peeked or canceled, but it doesn't belong to its session yet
    /// </summary>
    private long Schedule(AmqpMessage message, DateTime dueTime)
    {
        var storedMessage = CreateStoredMessage(message, UtcNow, AmqpMessageConstants.ScheduledState);

        lock (syncLock)
        {
            var messageSeqNo = AddMessage(storedMessage, isScheduled: true).SequenceNumber;
            scheduledItems.Add((dueTime, messageSeqNo));
            if (scheduledItems.Min.SequenceNumber == messageSeqNo) SetScheduleTimer();

            Log.MessageScheduled(logger, messageSeqNo, dueTime, name);

            return messageSeqNo;
        }
    }

    private void SetScheduleTimer()
    {
        if (stopToken.IsCancellationRequested || scheduledItems.Count == 0) return;

        scheduleTimer.Change(GetTimerDelay(scheduledItems.Min.DueTime), Timeout.InfiniteTimeSpan);
    }

    private void OnScheduleTimer()
    {
        lock (syncLock)
        {
            while (scheduledItems.Count > 0 && scheduledItems.Min is var next && next.DueTime <= UtcNow)
            {
                scheduledItems.Remove(next);
                var item = items[next.SequenceNumber];
                RemoveItem(item);

                try
                {
                    // it's like a message that is sent just now, so it gets a new sequence number
                    var messageSeqNo = EnqueueNow(item.Message);
                    Log.ScheduledMessageEnqueued(logger, next.SequenceNumber, messageSeqNo, name);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "can not enqueue the scheduled message {MessageSeqNo} in subscription {Subscription}",
                        next.SequenceNumber, name);
                }
            }

            SetScheduleTimer();
        }
    }

    public bool TryCancelScheduled(ReadOnlySpan<long> sequenceNumbers)
    {
        lock (syncLock)
        {
            foreach (var sequenceNumber in sequenceNumbers)
            {
                if (!items.TryGetValue(sequenceNumber, out var item) || !item.IsScheduled) return false;
            }

            foreach (var sequenceNumber in sequenceNumbers)
            {
                // the same number can be repeated
                if (!items.TryGetValue(sequenceNumber, out var item)) continue;

                RemoveItem(item);
                // the timer doesn't need to change, it ignores the canceled messages
                scheduledItems.Remove((item.Message.GetScheduledEnqueueTime()!.Value, sequenceNumber));
            }

            return true;
        }
    }
}
