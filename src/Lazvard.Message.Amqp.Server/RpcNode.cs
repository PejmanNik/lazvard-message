using System.Collections.Concurrent;

namespace Lazvard.Message.Amqp.Server;

public sealed class CbsNode : Node
{
    private readonly ILogger<CbsNode> logger;
    private readonly ConcurrentDictionary<Address, SendingAmqpLink> senders;

    public CbsNode(ILoggerFactory loggerFactory) : base(Constants.CbsConstants.CbsAddress)
    {
        logger = loggerFactory.CreateLogger<CbsNode>();
        senders = new ConcurrentDictionary<Address, SendingAmqpLink>(10, 20);
    }

    public override void OnAttachReceivingLink(ReceivingAmqpLink link)
    {
        link.RegisterMessageListener(message => OnMessage(link, message));
        link.SetTotalLinkCredit(100u, true, true);
    }

    public override Task OnAttachSendingLinkAsync(SendingAmqpLink link)
    {
        Address replyTo = link.Settings.Address(false) ?? link.Settings.LinkName;
        if (senders.TryAdd(replyTo, link))
        {
            link.SafeAddClosed(OnLinkClose);
        }
        else
        {
            link.SafeClose(new AmqpException(AmqpErrorCode.NotAllowed,
                $"A link with return target address '{replyTo}' already exists on node '{Name}'"));
        }

        return Task.CompletedTask;
    }

    void OnLinkClose(object? sender, EventArgs args)
    {
        if (sender is SendingAmqpLink link)
        {
            var replyTo = link.Settings.Address(false) ?? link.Settings.LinkName;
            senders.TryRemove(replyTo, out _);
        }
    }

    void OnMessage(ReceivingAmqpLink link, AmqpMessage message)
    {
        var replayTo = message.Properties?.ReplyTo;
        if (replayTo == null || !senders.TryGetValue(replayTo, out var sender))
        {
            logger.LogError("can't find the replayTo link with address {ReplyTo} in {Name}", replayTo, Name);
            link.RejectMessage(message, new AmqpException(AmqpErrorCode.NotAllowed,
                $"Can't find the reply link with address '{replayTo}'"));
            return;
        }

        var response = AmqpMessage.Create();
        response.ApplicationProperties.Map[Constants.CbsConstants.PutToken.StatusCode] = 200;
        response.Properties.CorrelationId = message.Properties?.MessageId;
        response.Settled = true;

        // the link gets its credit back only when the message is settled
        link.AcceptMessage(message, true);
        sender.SendMessageNoWait(response, AmqpConstants.EmptyBinary, AmqpConstants.NullBinary);
    }
}
