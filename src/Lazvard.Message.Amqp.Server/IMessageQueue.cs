using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server;

public interface IMessageQueue : IMessageTarget
{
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
