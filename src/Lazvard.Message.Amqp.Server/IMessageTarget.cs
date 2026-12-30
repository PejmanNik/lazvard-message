namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// An entity that the clients can send messages to
/// </summary>
public interface IMessageTarget
{
    /// <summary>
    /// The messages without a session id should be rejected when it's true
    /// </summary>
    bool RequiresSession { get; }

    /// <summary>
    /// Add the message, it's not available before its scheduled enqueue time
    /// </summary>
    /// <returns>The sequence number, a scheduled message gets a new one when it becomes available</returns>
    long Enqueue(AmqpMessage message);

    /// <summary>
    /// Remove all of the scheduled messages, or none of them if any of them is not scheduled anymore
    /// </summary>
    bool TryCancelScheduled(ReadOnlySpan<long> sequenceNumbers);
}
