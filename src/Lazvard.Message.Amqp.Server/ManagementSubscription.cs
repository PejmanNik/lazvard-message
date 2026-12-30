using Lazvard.Message.Amqp.Server.Constants;
using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Extensions.Logging;

namespace Lazvard.Message.Amqp.Server;

public sealed class ManagementSubscription : SubscriptionBase
{
    private readonly IMessageQueue subjectMessageQueue;

    public ManagementSubscription(
        IMessageQueue subjectMessageQueue,
        TopicSubscriptionConfig config,
        IMessageQueue messageQueue,
        ConsumerFactory consumerFactory,
        ILoggerFactory loggerFactory,
        CancellationToken stopToken) :
        base(config, messageQueue, consumerFactory, loggerFactory, stopToken)
    {
        this.subjectMessageQueue = subjectMessageQueue;
    }

    // the replies are sent to the link with this address
    protected override string GetConsumerId(SendingAmqpLink link) =>
        (link.Settings.Target as Target)?.Address?.ToString() ?? link.Name;

    // the reply can be sent without waiting for the credit
    protected override bool CanProcessMessages() => true;

    protected override void ProcessIncomingMessage(AmqpMessage message, CancellationToken stopToken)
    {
        // a request is processed only once
        messageQueue.TryRemove(message);

        try
        {
            if (!message.GetAppProperties(ManagementConstants.Request.Operation, out var operation))
            {
                logger.LogWarning("can't parse the management message");
                DeliverArgumentErrorResponse(message, "required `operation` parameters is missing");
                return;
            }

            ProcessOperation(operation, message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "error in processing the management message {MessageSeqNo}", message.GetTraceId());
            DeliverMessage(ResponseMessageBuilder.Failed(AmqpResponseStatusCode.InternalServerError)
                .WithError(AmqpErrorCode.InternalError, ex.Message)
                .ReplyTo(message)
                .Build());
        }
    }

    private void ProcessOperation(string operation, AmqpMessage message)
    {
        logger.LogTrace("process management operation {Operation}", operation);

        switch (operation)
        {
            case ManagementConstants.Operations.RenewLockOperation:
                RenewLock(message);
                break;
            case ManagementConstants.Operations.ReceiveBySequenceNumberOperation:
                ReceiveBySequenceNumber(message);
                break;
            case ManagementConstants.Operations.UpdateDispositionOperation:
                UpdateDispositionOperation(message);
                break;
            case ManagementConstants.Operations.PeekMessageOperation:
                PeekMessages(message);
                break;
            default:
                DeliverArgumentErrorResponse(message, $"The operation `{operation}` is invalid.");
                break;
        }
    }

    private bool TryHandleDisposition(string status, Guid lockToken, string linkName, KeyValuePair<string, object>[] properties)
    {
        return status switch
        {
            ManagementConstants.DispositionStatus.Completed => subjectMessageQueue.TryRemove(lockToken, linkName),
            ManagementConstants.DispositionStatus.Suspended => subjectMessageQueue.TryDeadletter(lockToken, linkName, properties),
            ManagementConstants.DispositionStatus.Abandoned => subjectMessageQueue.TryRelease(lockToken, linkName, properties),
            ManagementConstants.DispositionStatus.Defered => subjectMessageQueue.TryDefer(lockToken, linkName, properties),
            _ => throw new ArgumentException($"The disposition status `{status}` is invalid.")
        };
    }

    private void UpdateDispositionOperation(AmqpMessage message)
    {
        var lockTokens = message.ReadAsMap<Guid[]>(ManagementConstants.Properties.LockTokens);
        var status = message.ReadAsMap<string>(ManagementConstants.Properties.DispositionStatus);

        if (!message.GetAppProperties(ManagementConstants.Request.AssociatedLinkName, out var linkName)
            || !lockTokens.IsSuccess
            || !status.IsSuccess)
        {
            DeliverArgumentErrorResponse(message, "required parameters is missing");
            return;
        }

        var properties = message.ReadAsMap<AmqpMap>(ManagementConstants.Properties.PropertiesToModify).Value
            .ToProperties()
            .Concat(DeadLetterProperties.Create(
                message.ReadAsMap<string>(ManagementConstants.Properties.DeadLetterReason).Value,
                message.ReadAsMap<string>(ManagementConstants.Properties.DeadLetterDescription).Value))
            .ToArray();

        // don't settle any of the messages if one of the locks is lost
        var isSettled = lockTokens.Value.All(x => subjectMessageQueue.IsLocked(x, linkName));
        foreach (var lockToken in isSettled ? lockTokens.Value : [])
        {
            isSettled &= TryHandleDisposition(status.Value, lockToken, linkName, properties);
        }

        if (!isSettled)
        {
            DeliverLockLostResponse(message);
            return;
        }

        DeliverMessage(ResponseMessageBuilder.Success()
           .ReplyTo(message)
           .Build());
    }

    private void ReceiveBySequenceNumber(AmqpMessage message)
    {
        var sequenceNumbers = message.ReadAsMap<long[]>(ManagementConstants.Properties.SequenceNumbers);
        var settleMode = message.ReadAsMap<uint>(ManagementConstants.Properties.ReceiverSettleMode);
        var hasLinkName = message.GetAppProperties(ManagementConstants.Request.AssociatedLinkName, out var linkName);
        //var sessionId = ReadFromMap<string>(message, ManagementConstants.Properties.SessionId);

        var isReceiveAndDelete = (SettleMode)settleMode.Value == SettleMode.SettleOnSend;
        if (!sequenceNumbers.IsSuccess
            || !settleMode.IsSuccess
            || (!hasLinkName && !isReceiveAndDelete))
        {
            DeliverArgumentErrorResponse(message, "required parameters is missing");
            return;
        }

        var messages = isReceiveAndDelete
            ? subjectMessageQueue.TryRemoveDeferred(sequenceNumbers.Value)
            : subjectMessageQueue.TryLockDeferred(sequenceNumbers.Value, linkName!);

        if (!messages.IsSuccess)
        {
            DeliverMessage(ResponseMessageBuilder.Failed(AmqpResponseStatusCode.BadRequest)
                .WithError(ManagementConstants.Errors.MessageNotFoundError, "can not find messages or messages are not deferred")
                .ReplyTo(message)
                .Build());
            return;
        }

        DeliverMessage(ResponseMessageBuilder.Success()
            .WithMessages(messages.Value)
            .ReplyTo(message)
            .Build());
    }

    private void PeekMessages(AmqpMessage message)
    {
        var fromSequenceNumber = message.ReadAsMap<long>(ManagementConstants.Properties.FromSequenceNumber);
        var messageCount = message.ReadAsMap<int>(ManagementConstants.Properties.MessageCount);

        if (!fromSequenceNumber.IsSuccess || !messageCount.IsSuccess)
        {
            DeliverArgumentErrorResponse(message, "required parameters are missing");
            return;
        }

        var messages = subjectMessageQueue.Peek(messageCount.Value, fromSequenceNumber.Value);

        DeliverMessage(ResponseMessageBuilder.Success()
            .WithMessages(messages)
            .ReplyTo(message)
            .Build());
    }

    private void DeliverArgumentErrorResponse(AmqpMessage message, string statusDescription)
    {
        DeliverMessage(ResponseMessageBuilder.Failed(AmqpResponseStatusCode.BadRequest)
            .WithError(ManagementConstants.Errors.ArgumentError, statusDescription)
            .ReplyTo(message)
            .Build());
    }

    private void DeliverLockLostResponse(AmqpMessage message)
    {
        DeliverMessage(ResponseMessageBuilder.Failed(AmqpResponseStatusCode.Gone)
            .WithError(ManagementConstants.Errors.MessageLockLostError, "The lock supplied is invalid. Either the lock expired, or the message has already been removed from the queue, or was received by a different receiver instance.")
            .ReplyTo(message)
            .Build());
    }

    private void RenewLock(AmqpMessage message)
    {
        var lockTokens = message.ReadAsMap<Guid[]>(ManagementConstants.Properties.LockTokens);

        if (!message.GetAppProperties(ManagementConstants.Request.AssociatedLinkName, out var linkName)
            || !lockTokens.IsSuccess
            || lockTokens.Value.Length == 0)
        {
            DeliverArgumentErrorResponse(message, "required parameters is missing");
            return;
        }

        logger.LogTrace("renewing lock with tokens {LockTokens} in link {Link}", lockTokens.Value, linkName);

        var lockedUntil = subjectMessageQueue.TryRenewLocks(lockTokens.Value, linkName);
        if (!lockedUntil.IsSuccess)
        {
            logger.LogTrace("renewing lock in link {Link} failed", linkName);
            DeliverLockLostResponse(message);
            return;
        }

        // one expiration for each lock
        DeliverMessage(ResponseMessageBuilder.Success()
            .WithProperty(ManagementConstants.Properties.Expirations,
                Enumerable.Repeat(lockedUntil.Value, lockTokens.Value.Length).ToArray())
            .ReplyTo(message)
            .Build());
    }

    private void DeliverMessage(AmqpMessage message)
    {
        var replyTo = message.Properties.To?.ToString() ?? "";

        if (!consumers.TryGetValue(replyTo, out var consumer))
        {
            logger.LogError("can't find the reply link {ReplyTo} in subscription {Subscription}", replyTo, config.FullName);
            return;
        }

        consumer.SendResponse(message);
        logger.LogTrace("delivered management response to {Link} in subscription {Subscription}",
            consumer.LinkName, config.FullName);
    }
}
