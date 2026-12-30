using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Extensions.Logging;

namespace Lazvard.Message.Amqp.Server;

public sealed class Publisher
{
    private readonly ReceivingAmqpLink link;
    private readonly SubscriptionHandler subscriptionHandler;
    private readonly ILogger logger;
    private readonly Address? address;
    private readonly bool isManagement;

    public Publisher(ReceivingAmqpLink link, SubscriptionHandler subscriptionHandler, ILoggerFactory loggerFactory)
    {
        this.link = link;
        this.subscriptionHandler = subscriptionHandler;
        logger = loggerFactory.CreateLogger<Publisher>();

        address = (link.Settings.Target as Target)?.Address;
        isManagement = address is not null && AddressParser.Parse(address).IsManagement;

        this.link.RegisterMessageListener(OnMessage);
    }

    private void OnMessage(AmqpMessage message)
    {
        try
        {
            if (isManagement)
            {
                ProcessManagementRequest(message);
            }
            else
            {
                ProcessMessage(message);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "can't process the message received from link '{Link}'", link.Name);
            link.RejectMessage(message, new AmqpException(AmqpErrorCode.InternalError, ex.Message));
        }
    }

    private void ProcessManagementRequest(AmqpMessage message)
    {
        var replyTo = message.Properties?.ReplyTo;
        var subscription = subscriptionHandler.GetSubscription(address!);

        if (subscription is null || replyTo is null || !subscription.HasAddress(replyTo))
        {
            link.RejectMessage(message, new AmqpException(AmqpErrorCode.NotAllowed,
                $"Can't find the reply link with address '{replyTo}'"));

            return;
        }

        subscription.Write(message);
        link.AcceptMessage(message, true);
    }

    private void ProcessMessage(AmqpMessage message)
    {
        var subscriptions = subscriptionHandler.GetMessageSubscription().ToArray();
        if (subscriptions.Length == 0)
        {
            logger.LogWarning("There is no subscriber in the topic '{Link}'", link.Name);
            link.RejectMessage(message, new AmqpException(AmqpErrorCode.NotAllowed,
                   $"There is no subscriber in the topic to process this message"));

            return;
        }

        // unpack everything before writing, a batch should be accepted or rejected as a whole
        var messages = message.Unbatch();
        foreach (var item in messages)
        {
            foreach (var subscription in subscriptions)
            {
                subscription.Write(item);
            }
        }

        link.AcceptMessage(message, true);
    }
}
