using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;
using System.Diagnostics.CodeAnalysis;

namespace Lazvard.Message.Amqp.Server;

public sealed class ManagementSubscription : SubscriptionBase
{
    private readonly IMessageQueue subjectMessageQueue;
    // null when the subject doesn't require sessions
    private readonly ISessionMessageQueue? sessionQueue;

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
        sessionQueue = subjectMessageQueue is ISessionMessageQueue { RequiresSession: true } queue ? queue : null;
    }

    // the replies are sent to the link with this address
    protected override string GetConsumerId(SendingAmqpLink link) =>
        (link.Settings.Target as Target)?.Address?.ToString() ?? link.Name;

    // the reply can be sent without waiting for the credit
    protected override bool CanProcessMessages() => true;

    protected override void ProcessIncomingMessage(AmqpMessage message)
    {
        // a request is processed only once
        messageQueue.TryRemove(message);
        message = message.CreateReadableCopy();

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
            logger.LogError(ex, "error in processing the management message {MessageSeqNo}", message.GetSequenceNumber());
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
            case ManagementConstants.Operations.RenewSessionLockOperation:
                RenewSessionLock(message);
                break;
            case ManagementConstants.Operations.GetSessionStateOperation:
                GetSessionState(message);
                break;
            case ManagementConstants.Operations.SetSessionStateOperation:
                SetSessionState(message);
                break;
            case ManagementConstants.Operations.GetMessageSessionsOperation:
                GetMessageSessions(message);
                break;
            default:
                DeliverArgumentErrorResponse(message, $"The operation `{operation}` is invalid.");
                break;
        }
    }

    private bool TryHandleDisposition(string status, Guid lockToken, string linkName, AmqpMap? properties)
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

    /// <summary>
    /// Read the name of the link that holds the locks
    /// </summary>
    private bool TryGetLinkName(AmqpMessage message, [NotNullWhen(true)] out string? linkName)
    {
        if (!message.GetAppProperties(ManagementConstants.Request.AssociatedLinkName, out linkName))
        {
            return false;
        }

        // the clients send the requests in the same connection as the session receiver
        if (sessionQueue is not null && TryGetConsumer(message.Properties.ReplyTo?.ToString() ?? "", out var replyConsumer))
        {
            linkName = replyConsumer.GetSessionHolderName(linkName);
        }

        return true;
    }

    private void UpdateDispositionOperation(AmqpMessage message)
    {
        var lockTokens = message.ReadAsMap<Guid[]>(ManagementConstants.Properties.LockTokens);
        var status = message.ReadAsMap<string>(ManagementConstants.Properties.DispositionStatus);

        if (!TryGetLinkName(message, out var linkName)
            || !lockTokens.IsSuccess
            || !status.IsSuccess)
        {
            DeliverArgumentErrorResponse(message, "required parameters is missing");
            return;
        }

        var properties = DeadLetterProperties.AddTo(
            message.ReadAsMap<AmqpMap>(ManagementConstants.Properties.PropertiesToModify).Value,
            message.ReadAsMap<string>(ManagementConstants.Properties.DeadLetterReason).Value,
            message.ReadAsMap<string>(ManagementConstants.Properties.DeadLetterDescription).Value);

        // don't settle any of the messages if one of the locks is lost
        var isSettled = true;
        foreach (var lockToken in lockTokens.Value)
        {
            isSettled &= subjectMessageQueue.IsLocked(lockToken, linkName);
        }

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
        var hasLinkName = TryGetLinkName(message, out var linkName);

        var isReceiveAndDelete = (SettleMode)settleMode.Value == SettleMode.SettleOnSend;
        if (!sequenceNumbers.IsSuccess
            || !settleMode.IsSuccess
            || (!hasLinkName && !isReceiveAndDelete))
        {
            DeliverArgumentErrorResponse(message, "required parameters is missing");
            return;
        }

        // the deferred messages of a session are only available to the receiver that holds it
        if (sessionQueue is not null && !sessionQueue.IsSessionLocked(linkName ?? ""))
        {
            DeliverLockLostResponse(message);
            return;
        }

        var messages = isReceiveAndDelete
            ? subjectMessageQueue.TryRemoveDeferred(sequenceNumbers.Value, linkName ?? "")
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

        // it's only set by the session receivers
        var sessionId = message.ReadAsMap<string>(ManagementConstants.Properties.SessionId).Value;
        var messages = subjectMessageQueue.Peek(messageCount.Value, fromSequenceNumber.Value, sessionId);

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
        if (sessionQueue is not null)
        {
            DeliverMessage(ResponseMessageBuilder.Failed(AmqpResponseStatusCode.Gone)
                .WithError(ManagementConstants.Errors.SessionLockLostError, "The session lock has expired on the session, or the session is locked by a different receiver instance. Accept the session again.")
                .ReplyTo(message)
                .Build());
            return;
        }

        DeliverMessage(ResponseMessageBuilder.Failed(AmqpResponseStatusCode.Gone)
            .WithError(ManagementConstants.Errors.MessageLockLostError, "The lock supplied is invalid. Either the lock expired, or the message has already been removed from the queue, or was received by a different receiver instance.")
            .ReplyTo(message)
            .Build());
    }

    private void RenewLock(AmqpMessage message)
    {
        var lockTokens = message.ReadAsMap<Guid[]>(ManagementConstants.Properties.LockTokens);

        if (!TryGetLinkName(message, out var linkName)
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

    /// <summary>
    /// Read the session and the link that should hold it, and send the error response if they are not valid
    /// </summary>
    private bool TryReadSession(
        AmqpMessage message,
        [NotNullWhen(true)] out ISessionMessageQueue? queue,
        [NotNullWhen(true)] out string? sessionId,
        [NotNullWhen(true)] out string? linkName)
    {
        sessionId = message.ReadAsMap<string>(ManagementConstants.Properties.SessionId).Value;
        linkName = null;

        if (!TryGetSessionQueue(message, out queue))
        {
            return false;
        }

        if (sessionId is null || !TryGetLinkName(message, out linkName))
        {
            DeliverArgumentErrorResponse(message, "required parameters are missing");
            return false;
        }

        return true;
    }

    private bool TryGetSessionQueue(AmqpMessage message, [NotNullWhen(true)] out ISessionMessageQueue? queue)
    {
        queue = sessionQueue;
        if (queue is not null)
        {
            return true;
        }

        DeliverMessage(ResponseMessageBuilder.Failed(AmqpResponseStatusCode.BadRequest)
            .WithError(AmqpErrorCode.NotAllowed, "The operation is only supported by the entities that require sessions.")
            .ReplyTo(message)
            .Build());
        return false;
    }

    private void RenewSessionLock(AmqpMessage message)
    {
        if (!TryReadSession(message, out var queue, out var sessionId, out var linkName)) return;

        var lockedUntil = queue.TryRenewSessionLock(sessionId, linkName);
        if (!lockedUntil.IsSuccess)
        {
            DeliverLockLostResponse(message);
            return;
        }

        DeliverMessage(ResponseMessageBuilder.Success()
            .WithProperty(ManagementConstants.Properties.Expiration, lockedUntil.Value)
            .ReplyTo(message)
            .Build());
    }

    private void GetSessionState(AmqpMessage message)
    {
        if (!TryReadSession(message, out var queue, out var sessionId, out var linkName)) return;

        var state = queue.TryGetSessionState(sessionId, linkName);
        if (!state.IsSuccess)
        {
            DeliverLockLostResponse(message);
            return;
        }

        // the clients expect the state even if it's null
        DeliverMessage(ResponseMessageBuilder.Success()
            .WithProperty(ManagementConstants.Properties.SessionState,
                state.Value.Data is { } data ? new ArraySegment<byte>(data) : (object?)null)
            .ReplyTo(message)
            .Build());
    }

    private void SetSessionState(AmqpMessage message)
    {
        if (!TryReadSession(message, out var queue, out var sessionId, out var linkName)) return;

        var state = message.ReadAsMap<ArraySegment<byte>>(ManagementConstants.Properties.SessionState);
        if (!state.IsSuccess)
        {
            DeliverArgumentErrorResponse(message, "required parameters are missing");
            return;
        }

        // the buffer of the request goes back to the pool, so the state should be copied
        var data = state.Value.Array is null ? null : state.Value.ToArray();
        if (!queue.TrySetSessionState(sessionId, linkName, new SessionState(data)))
        {
            DeliverLockLostResponse(message);
            return;
        }

        DeliverMessage(ResponseMessageBuilder.Success()
            .ReplyTo(message)
            .Build());
    }

    private void GetMessageSessions(AmqpMessage message)
    {
        if (!TryGetSessionQueue(message, out var queue)) return;

        var lastUpdatedTime = message.ReadAsMap<DateTime>(ManagementConstants.Properties.LastUpdatedTime);
        var skip = message.ReadAsMap<int>(ManagementConstants.Properties.Skip);
        var top = message.ReadAsMap<int>(ManagementConstants.Properties.Top);

        if (!lastUpdatedTime.IsSuccess || !skip.IsSuccess || !top.IsSuccess)
        {
            DeliverArgumentErrorResponse(message, "required parameters are missing");
            return;
        }

        // the maximum value means every session, it loses its precision in the AMQP encoding
        var isEverySession = lastUpdatedTime.Value >= DateTime.MaxValue.AddSeconds(-1);
        var sessionIds = queue.GetSessionIds(isEverySession ? null : lastUpdatedTime.Value)
            .Skip(skip.Value)
            .Take(top.Value)
            .ToArray();

        // there is no content after the last page
        var response = sessionIds.Length == 0
            ? ResponseMessageBuilder.Failed(AmqpResponseStatusCode.NoContent)
            : ResponseMessageBuilder.Success().WithProperty(ManagementConstants.Properties.SessionIds, sessionIds);

        DeliverMessage(response.ReplyTo(message).Build());
    }

    private void DeliverMessage(AmqpMessage message)
    {
        var replyTo = message.Properties.To?.ToString() ?? "";

        if (!TryGetConsumer(replyTo, out var consumer))
        {
            logger.LogError("can't find the reply link {ReplyTo} in subscription {Subscription}", replyTo, name);
            return;
        }

        consumer.SendResponse(message);
        logger.LogTrace("delivered management response to {Link} in subscription {Subscription}",
            consumer.LinkName, name);
    }
}
