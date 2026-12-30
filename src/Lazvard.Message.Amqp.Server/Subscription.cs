namespace Lazvard.Message.Amqp.Server;

public sealed class Subscription : SubscriptionBase
{
    public Subscription(
        TopicSubscriptionConfig config,
        IMessageQueue messageQueue,
        ConsumerFactory consumerFactory,
        ILoggerFactory loggerFactory,
        CancellationToken stopToken)
        : base(config, messageQueue, consumerFactory, loggerFactory, stopToken)
    {
    }

    public override Task OnAttachSendingLinkAsync(SendingAmqpLink link)
    {
        if (SessionFilter.TryRead(link, out _))
        {
            throw new AmqpException(AmqpErrorCode.NotAllowed,
                $"A sessionful message receiver cannot be created on an entity that does not require sessions. Entity: '{name}'");
        }

        return base.OnAttachSendingLinkAsync(link);
    }

    // the clients are free to use the same name or identifier for more than one receiver
    protected override string GetConsumerId(SendingAmqpLink link) => Guid.NewGuid().ToString();

    /// <summary>
    /// Find the consumer with the fewest messages in order to distribute messages among all consumers equally
    /// </summary>
    private Consumer? GetNextConsumer()
    {
        Consumer? next = null;
        foreach (var consumer in Consumers)
        {
            if (consumer.HasCredit && (next is null || consumer.ReceivedMessages < next.ReceivedMessages))
            {
                next = consumer;
            }
        }

        return next;
    }

    protected override bool CanProcessMessages() => GetNextConsumer() is not null;

    protected override void ProcessIncomingMessage(AmqpMessage message)
    {
        var messageSeqNo = message.GetSequenceNumber();

        while (GetNextConsumer() is { } consumer)
        {
            var result = consumer.TryToDeliver(message);
            Log.MessageDelivered(logger, messageSeqNo, consumer.LinkName, result);

            // the last credit can be used by another message, try the next consumer
            if (result != DeliveryResult.NoCredit) return;
        }

        if (!messageQueue.TryReEnqueue(message))
        {
            Log.MessageNotAvailable(logger, messageSeqNo, name);
        }
    }
}
