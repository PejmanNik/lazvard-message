using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server;

public enum DeliveryResult
{
    Delivered,
    /// <summary>
    /// The message is still available and can be delivered to another consumer
    /// </summary>
    NoCredit,
    /// <summary>
    /// The message is removed or locked in the meantime
    /// </summary>
    MessageNotAvailable,
}

public sealed class Consumer
{
    private readonly Lock syncLock = new();
    private readonly ILogger<Consumer> logger;
    private readonly SendingAmqpLink link;
    private readonly IMessageQueue messageQueue;
    private readonly Action onCreditAvailable;
    private readonly AmqpSymbol lockLostError;
    // the name of the link for the locks of the queue
    private readonly string lockHolder;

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
        // the messages of a session don't have their own lock, they are locked as long as the session is
        var requiresSession = messageQueue is ISessionMessageQueue { RequiresSession: true };
        lockLostError = requiresSession
            ? ManagementConstants.Errors.SessionLockLostError
            : ManagementConstants.Errors.MessageLockLostError;
        lockHolder = requiresSession ? GetSessionHolderName(link.Name) : link.Name;
        this.link.RegisterCreditListener(OnCredit);
        this.link.RegisterDispositionListener(OnDisposition);
    }

    /// <inheritdoc cref="LinkExtension.GetSessionHolderName"/>
    public string GetSessionHolderName(string linkName) => link.GetSessionHolderName(linkName);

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
        Accepted => messageQueue.TryRemove(lockToken, lockHolder),
        // the reason, the description and the modified properties are in the error info
        Rejected rejected => messageQueue.TryDeadletter(lockToken, lockHolder, rejected.Error?.Info),
        Modified { UndeliverableHere: true } modified =>
            messageQueue.TryDefer(lockToken, lockHolder, modified.MessageAnnotations),
        Modified modified =>
            messageQueue.TryRelease(lockToken, lockHolder, modified.MessageAnnotations),
        _ => false,
    };

    private void ProcessDisposition(Delivery delivery)
    {
        // the library reports the messages that are settled by sending them, there is nothing left to do
        if (isReceiveAndDelete)
        {
            return;
        }

        if (!delivery.TryGetLockToken(out var lockToken))
        {
            logger.LogWarning("invalid delivery tag received in disposition {DeliveryTag}", delivery.DeliveryTag);
            link.DisposeDelivery(delivery, true, AmqpConstants.AcceptedOutcome);
            return;
        }

        Log.ProcessingDisposition(logger, lockToken, delivery.State.DescriptorName.Value);

        if (!TryDisposeMessage(lockToken, delivery.State))
        {
            Log.DispositionProcessed(logger, lockToken, "failed");

            var state = new Rejected
            {
                Error = new Error() { Condition = lockLostError }
            };

            link.DisposeDelivery(delivery, false, state);
            return;
        }

        Log.DispositionProcessed(logger, lockToken, "successful");

        link.DisposeDelivery(delivery, true, AmqpConstants.AcceptedOutcome);
    }

    private void OnCredit(uint credit, bool drain, ArraySegment<byte> txnId)
    {
        Log.CreditReceived(logger, credit, LinkName);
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
        link.SendMessageNoWait(message, GetNextTag(), AmqpConstants.NullBinary);
    }

    /// <summary>
    /// Lock and send the message
    /// </summary>
    public DeliveryResult TryToDeliver(AmqpMessage message)
    {
        // only one message at a time, otherwise more than one message can be sent for the last credit
        lock (syncLock)
        {
            if (!HasCredit)
            {
                return DeliveryResult.NoCredit;
            }

            var lockedMessage = messageQueue.TryLock(message, lockHolder);
            if (!lockedMessage.IsSuccess)
            {
                return DeliveryResult.MessageNotAvailable;
            }

            Send(lockedMessage.Value);
            return DeliveryResult.Delivered;
        }
    }

    private void Send(AmqpMessage message)
    {
        if (!message.TryGetLockToken(out var lockToken))
        {
            throw new InvalidOperationException($"The locked message {message.GetSequenceNumber()} doesn't have a lock token.");
        }

        try
        {
            if (isReceiveAndDelete)
            {
                message.DeliveryTag = GetNextTag();
                message.MessageAnnotations.Map.TryRemoveValue<object>(AmqpMessageConstants.LockedUntil, out _);
                message.DeliveryAnnotations.Map.TryRemoveValue<object>(AmqpMessageConstants.LockToken, out _);
            }

            link.SendMessageNoWait(message, message.DeliveryTag, AmqpConstants.NullBinary);
            ReceivedMessages++;

            if (isReceiveAndDelete)
            {
                messageQueue.TryRemove(lockToken, lockHolder);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "error in delivering message {MessageSeqNo} to {Link}",
                 message.GetSequenceNumber(), LinkName);

            // it counts as a delivery, so a message that can't be sent ends up in the dead-letter queue
            messageQueue.TryRelease(lockToken, lockHolder);
        }
    }
}
