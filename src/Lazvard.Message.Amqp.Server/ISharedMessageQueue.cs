namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// A queue that delivers each message to any of the receivers
/// </summary>
public interface ISharedMessageQueue : IMessageQueue
{
    /// <summary>
    /// Wait for the available message with the lowest sequence number
    /// </summary>
    ValueTask<AmqpMessage> DequeueAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Make a dequeued message available again
    /// </summary>
    bool TryReEnqueue(AmqpMessage message);
}
