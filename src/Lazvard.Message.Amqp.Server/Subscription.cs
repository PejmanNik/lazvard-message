using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Azure.Amqp;
using Microsoft.Extensions.Logging;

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

    // the clients are free to use the same name or identifier for more than one receiver
    protected override string GetConsumerId(SendingAmqpLink link) => Guid.NewGuid().ToString();

    private IEnumerable<Consumer> GetActiveConsumers()
    {
        // sorting based on received messages in order to distribute messages among all consumers equally
        return consumers.Values
            .Where(x => x.HasCredit)
            .OrderBy(x => x.ReceivedMessages);
    }

    protected override void ProcessIncomingMessage(AmqpMessage message, CancellationToken stopToken)
    {
        logger.LogTrace("process message {MessageSeqNo} in subscription {Subscription}",
            message.GetTraceId(), config.FullName);

        var delivered = false;

        var activeConsumers = GetActiveConsumers();
        foreach (var consumer in activeConsumers)
        {
            delivered = consumer.TryToDeliver(message);

            logger.LogTrace("delivering message {MessageSeqNo} in subscription {Subscription} to consumer {Link} was {Status}",
             message.GetTraceId(), config.FullName, consumer.LinkName, delivered ? "Successful" : "Failed");

            if (delivered)
                break;
        }

        // no one has a credit anymore, or the message was removed in the meantime
        if (!delivered && !messageQueue.TryReEnqueue(message))
        {
            logger.LogTrace("message {MessageSeqNo} in subscription {Subscription} is not available anymore",
                message.GetTraceId(), config.FullName);
        }
    }
}
