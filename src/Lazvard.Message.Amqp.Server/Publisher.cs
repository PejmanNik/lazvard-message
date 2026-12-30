namespace Lazvard.Message.Amqp.Server;

public sealed class Publisher
{
    private readonly ReceivingAmqpLink link;
    private readonly SubscriptionHandler subscriptionHandler;
    private readonly ILogger logger;
    private readonly ISubscription? managementSubscription;
    private readonly bool isManagement;

    public Publisher(ReceivingAmqpLink link, SubscriptionHandler subscriptionHandler, ILoggerFactory loggerFactory)
    {
        this.link = link;
        this.subscriptionHandler = subscriptionHandler;
        logger = loggerFactory.CreateLogger<Publisher>();

        var address = (link.Settings.Target as Target)?.Address;
        isManagement = address is not null && AddressParser.Parse(address).IsManagement;
        managementSubscription = isManagement ? subscriptionHandler.GetSubscription(address!) : null;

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
        if (managementSubscription is null || replyTo is null || !managementSubscription.HasAddress(replyTo))
        {
            link.RejectMessage(message, new AmqpException(AmqpErrorCode.NotAllowed,
                $"Can't find the reply link with address '{replyTo}'"));

            return;
        }

        managementSubscription.Write(message);
        link.AcceptMessage(message, true);
    }

    private void ProcessMessage(AmqpMessage message)
    {
        if (subscriptionHandler.MessageSubscriptions.Length == 0)
        {
            logger.LogWarning("There is no subscriber in the topic '{Link}'", link.Name);
            link.RejectMessage(message, new AmqpException(AmqpErrorCode.NotAllowed,
                   $"There is no subscriber in the topic to process this message"));

            return;
        }

        AmqpMessage[] messages = message.MessageFormat == AmqpConstants.AmqpBatchedMessageFormat
            ? message.Unbatch()
            : [message];

        if (subscriptionHandler.IsSessionQueue && messages.Any(x => x.Properties?.GroupId is null))
        {
            link.RejectMessage(message, new AmqpException(AmqpErrorCode.NotAllowed,
                "The SessionId was not set on a message, and it cannot be sent to the entity. " +
                "Entities that have session support enabled can only receive messages that have the SessionId set to a valid value."));

            return;
        }

        foreach (var item in messages)
        {
            Write(item);
        }

        link.AcceptMessage(message, true);
    }

    private void Write(AmqpMessage message)
    {
        foreach (var subscription in subscriptionHandler.MessageSubscriptions)
        {
            subscription.Write(message);
        }
    }
}
