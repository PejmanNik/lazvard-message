namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// The logs that are written for every message, they don't allocate anything when the level is disabled
/// </summary>
internal static partial class Log
{
    [LoggerMessage(LogLevel.Trace, "write message {MessageSeqNo} to subscription {Subscription} channel")]
    public static partial void MessageWritten(ILogger logger, long messageSeqNo, string subscription);

    [LoggerMessage(LogLevel.Trace, "schedule message {MessageSeqNo} for {DueTime} in subscription {Subscription}")]
    public static partial void MessageScheduled(ILogger logger, long messageSeqNo, DateTime dueTime, string subscription);

    [LoggerMessage(LogLevel.Trace, "scheduled message {ScheduledSeqNo} is enqueued as message {MessageSeqNo} in subscription {Subscription}")]
    public static partial void ScheduledMessageEnqueued(ILogger logger, long scheduledSeqNo, long messageSeqNo, string subscription);

    [LoggerMessage(LogLevel.Trace, "waiting to receive a message in subscription {Subscription}")]
    public static partial void WaitingForMessage(ILogger logger, string subscription);

    [LoggerMessage(LogLevel.Trace, "no consumers to deliver the message {MessageSeqNo} in subscription {Subscription}, waiting...")]
    public static partial void WaitingForConsumer(ILogger logger, long messageSeqNo, string subscription);

    [LoggerMessage(LogLevel.Trace, "message {MessageSeqNo} in subscription {Subscription} is not available anymore")]
    public static partial void MessageNotAvailable(ILogger logger, long messageSeqNo, string subscription);

    [LoggerMessage(LogLevel.Trace, "add lock {LockId} until {LockedUntil} for message {MessageSeqNo} in subscription {Subscription}")]
    public static partial void MessageLocked(ILogger logger, Guid lockId, DateTime lockedUntil, long messageSeqNo, string subscription);

    [LoggerMessage(LogLevel.Trace, "message {MessageSeqNo} in subscription {Subscription} with lock {LockId} expired and requeued")]
    public static partial void LockExpired(ILogger logger, long messageSeqNo, string subscription, Guid lockId);

    [LoggerMessage(LogLevel.Trace, "message {MessageSeqNo} in subscription {Subscription} reached its time to live and is removed, dead-lettered: {IsDeadlettered}")]
    public static partial void MessageExpired(ILogger logger, long messageSeqNo, string subscription, bool isDeadlettered);

    [LoggerMessage(LogLevel.Trace, "increase delivery count to {DeliveryCount} for message {MessageSeqNo} in subscription {Subscription}")]
    public static partial void DeliveryCountIncreased(ILogger logger, uint? deliveryCount, long messageSeqNo, string subscription);

    [LoggerMessage(LogLevel.Trace, "process delivery tag in disposition {DeliveryTag} with status {State}")]
    public static partial void ProcessingDisposition(ILogger logger, Guid deliveryTag, string? state);

    [LoggerMessage(LogLevel.Trace, "process delivery tag in disposition {DeliveryTag} was {Status}")]
    public static partial void DispositionProcessed(ILogger logger, Guid deliveryTag, string status);

    [LoggerMessage(LogLevel.Trace, "process credit {Credit} for link {Link}")]
    public static partial void CreditReceived(ILogger logger, uint credit, string link);

    [LoggerMessage(LogLevel.Trace, "delivering message {MessageSeqNo} to {Link} was {Result}")]
    public static partial void MessageDelivered(ILogger logger, long messageSeqNo, string link, DeliveryResult result);

    [LoggerMessage(LogLevel.Trace, "lock session {SessionId} until {LockedUntil} for link {Link} in subscription {Subscription}")]
    public static partial void SessionLocked(ILogger logger, string sessionId, DateTime lockedUntil, string link, string subscription);

    [LoggerMessage(LogLevel.Trace, "the lock of session {SessionId} for link {Link} in subscription {Subscription} expired")]
    public static partial void SessionLockExpired(ILogger logger, string sessionId, string link, string subscription);
}
