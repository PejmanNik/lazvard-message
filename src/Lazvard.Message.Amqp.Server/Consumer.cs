using Lazvard.Message.Amqp.Server.Constants;
using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Extensions.Logging;

namespace Lazvard.Message.Amqp.Server;

public sealed class Consumer
{
    private readonly object syncLock = new();
    private readonly ILogger<Consumer> logger;
    private readonly SendingAmqpLink link;
    private readonly IMessageQueue messageQueue;
    private readonly Action onCreditAvailable;

    private bool isReceiveAndDelete => link.Settings.SettleType == SettleMode.SettleOnSend;

    // the offset to last received message
    private uint deliveryTag;

    /// <summary>
    /// The link keeps track of the credits, it consumes one for each sent message
    /// </summary>
    public bool HasCredit => link.LinkCredit > 0 && !link.IsClosing();
    public int ReceivedMessages { get; private set; }
    public string LinkName => link.Name;

    public Consumer(
        SendingAmqpLink link,
        IMessageQueue messageQueue,
        Action onCreditAvailable,
        ILoggerFactory loggerFactory)
    {
        logger = loggerFactory.CreateLogger<Consumer>();
        this.link = link;
        this.messageQueue = messageQueue;
        this.onCreditAvailable = onCreditAvailable;
        this.link.RegisterCreditListener(OnCredit);
        this.link.RegisterDispositionListener(OnDisposition);
    }

    private void OnDisposition(Delivery delivery)
    {
        try
        {
            ProcessDisposition(delivery);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "error in processing the disposition in {Link}", LinkName);
            link.DisposeDelivery(delivery, false, new Rejected
            {
                Error = new Error { Condition = AmqpErrorCode.InternalError, Description = ex.Message }
            });
        }
    }

    private bool TryDisposeMessage(Guid lockToken, DeliveryState state) => state switch
    {
        Accepted => messageQueue.TryRemove(lockToken, link.Name),
        // the reason, the description and the modified properties are in the error info
        Rejected rejected => messageQueue.TryDeadletter(lockToken, link.Name, rejected.Error?.Info.ToProperties()),
        Modified { UndeliverableHere: true } modified =>
            messageQueue.TryDefer(lockToken, link.Name, modified.MessageAnnotations.ToProperties()),
        Modified modified =>
            messageQueue.TryRelease(lockToken, link.Name, modified.MessageAnnotations.ToProperties()),
        _ => false,
    };

    private void ProcessDisposition(Delivery delivery)
    {
        // the library reports the messages that are settled by sending them, there is nothing left to do
        if (isReceiveAndDelete)
        {
            return;
        }

        if (delivery.DeliveryTag.Array is null || delivery.DeliveryTag.Array.Length != 16)
        {
            logger.LogWarning("invalid delivery tag received in disposition {DeliveryTag}", delivery.DeliveryTag);
            link.DisposeDelivery(delivery, true, new Accepted());
            return;
        }

        var lockToken = new Guid(delivery.DeliveryTag.Array);
        logger.LogTrace("process delivery tag in disposition {DeliveryTag} with status {State}",
            lockToken, delivery.State.DescriptorName);


        if (!TryDisposeMessage(lockToken, delivery.State))
        {
            logger.LogTrace("process delivery tag in disposition {DeliveryTag} was failed",
                lockToken);

            var state = new Rejected
            {
                Error = new Error() { Condition = ManagementConstants.Errors.MessageLockLostError }
            };

            link.DisposeDelivery(delivery, false, state);
            return;
        }

        logger.LogTrace("process delivery tag in disposition {DeliveryTag} was successful",
            lockToken);

        link.DisposeDelivery(delivery, true, new Accepted());
    }

    private void OnCredit(uint credit, bool drain, ArraySegment<byte> txnId)
    {
        logger.LogTrace("process credit {credit} for link {Link}",
            credit, link.Name);

        onCreditAvailable();
    }

    private ArraySegment<byte> GetNextTag()
    {
        return new ArraySegment<byte>(BitConverter.GetBytes(Interlocked.Increment(ref deliveryTag)));
    }

    /// <summary>
    /// Send a message that doesn't belong to the queue, the link holds it until it gets a credit
    /// </summary>
    public void SendResponse(AmqpMessage message)
    {
        link.SendMessageNoWait(message, GetNextTag(), new ArraySegment<byte>());
    }

    /// <summary>
    /// Lock and send the message
    /// </summary>
    /// <returns>false if the message is still available and should be delivered to another consumer</returns>
    public bool TryToDeliver(AmqpMessage message)
    {
        logger.LogTrace("trying to deliver message {MessageSeqNo} to {Link}",
            message.GetSequenceNumber(), LinkName);

        // only one message at a time, otherwise more than one message can be sent for the last credit
        lock (syncLock)
        {
            if (!HasCredit)
            {
                logger.LogTrace("consumer {Link} doesn't have any credit", LinkName);
                return false;
            }

            var lockedMessage = messageQueue.TryLock(message, LinkName);
            if (!lockedMessage.IsSuccess)
            {
                return false;
            }

            Send(lockedMessage.Value);
            return true;
        }
    }

    private void Send(AmqpMessage message)
    {
        var lockToken = new Guid(message.DeliveryTag.Array!);
        try
        {
            if (isReceiveAndDelete)
            {
                message.DeliveryTag = GetNextTag();
                message.MessageAnnotations.Map.TryRemoveValue<object>(AmqpMessageConstants.LockedUntil, out _);
                message.DeliveryAnnotations.Map.TryRemoveValue<object>(AmqpMessageConstants.LockToken, out _);
            }

            link.SendMessageNoWait(message, message.DeliveryTag, new ArraySegment<byte>());
            ReceivedMessages++;

            if (isReceiveAndDelete)
            {
                messageQueue.TryRemove(lockToken, LinkName);
            }

            logger.LogTrace("delivered message {MessageSeqNo} to {Link} with DeliveryTag {DeliveryTag}, DeliveryCount {DeliveryCount}",
                message.GetSequenceNumber(), LinkName, message.DeliveryTag, message.Header.DeliveryCount ?? 0);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "error in delivering message {MessageSeqNo} to {Link}",
                 message.GetSequenceNumber(), LinkName);

            // it counts as a delivery, so a message that can't be sent ends up in the dead-letter queue
            messageQueue.TryRelease(lockToken, LinkName);
        }
    }
}
