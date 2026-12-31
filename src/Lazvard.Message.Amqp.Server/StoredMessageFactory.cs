using Lazvard.Message.Amqp.Server.Constants;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Creates the messages that a queue keeps, based on the ones that it receives
/// </summary>
internal sealed class StoredMessageFactory(MessageEntityConfig config)
{
    private readonly TimeSpan timeToLive = config.TimeToLive.ToTimeSpan();
    private readonly bool hasExpiration = config.HasExpiration;

    public AmqpMessage Create(AmqpMessage message, DateTime enqueuedTime, object state)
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
    /// The time to live starts when the message is enqueued, not when it's sent or scheduled
    /// </summary>
    /// <returns>The expiry time, or <see cref="DateTime.MaxValue"/> if the message never expires</returns>
    public DateTime SetExpiration(AmqpMessage storedMessage, DateTime enqueuedTime)
    {
        if (!hasExpiration) return DateTime.MaxValue;

        var header = storedMessage.Header;
        var messageTimeToLive = GetTimeToLive(header);
        // it's in milliseconds and can't hold more than 49 days, clients use the expiry time in that case
        header.Ttl = (uint)Math.Min(messageTimeToLive.TotalMilliseconds, uint.MaxValue);

        var expiresAt = messageTimeToLive < DateTime.MaxValue - enqueuedTime
            ? enqueuedTime + messageTimeToLive
            : DateTime.MaxValue;
        storedMessage.Properties.CreationTime = enqueuedTime;
        storedMessage.Properties.AbsoluteExpiryTime = expiresAt;

        return expiresAt;
    }

    private TimeSpan GetTimeToLive(Header header)
    {
        return header.Ttl is { } messageTtl && messageTtl < timeToLive.TotalMilliseconds
            ? TimeSpan.FromMilliseconds(messageTtl)
            : timeToLive;
    }
}
