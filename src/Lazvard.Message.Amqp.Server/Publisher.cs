using Lazvard.Message.Amqp.Server.Constants;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Sends the messages that are received from a link to a queue or a topic
/// </summary>
public sealed class Publisher
{
    private readonly ReceivingAmqpLink link;
    private readonly IMessageTarget target;
    private readonly ILogger logger;

    public Publisher(ReceivingAmqpLink link, IMessageTarget target, ILoggerFactory loggerFactory)
    {
        this.link = link;
        this.target = target;
        logger = loggerFactory.CreateLogger<Publisher>();

        this.link.RegisterMessageListener(OnMessage);
    }

    private void OnMessage(AmqpMessage message)
    {
        try
        {
            ProcessMessage(message);
        }
        catch (AmqpException ex)
        {
            logger.LogWarning("the message received from link '{Link}' is rejected: {Reason}", link.Name, ex.Message);
            link.RejectMessage(message, ex);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "can't process the message received from link '{Link}'", link.Name);
            link.RejectMessage(message, new AmqpException(AmqpErrorCode.InternalError, ex.Message));
        }
    }

    private void ProcessMessage(AmqpMessage message)
    {
        AmqpMessage[] messages = message.MessageFormat == AmqpConstants.AmqpBatchedMessageFormat
            ? message.Unbatch()
            : [message];

        // reject the whole batch before sending any of its messages
        if (target.RequiresSession && messages.Any(x => x.Properties?.GroupId is null))
        {
            throw new AmqpException(AmqpErrorCode.NotAllowed, SessionConstants.SessionIdRequiredError);
        }

        foreach (var item in messages)
        {
            target.Enqueue(item);
        }

        link.AcceptMessage(message, true);
    }
}
