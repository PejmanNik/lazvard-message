using Lazvard.Message.Amqp.Server.Constants;
using System.Collections.Concurrent;

namespace Lazvard.Message.Amqp.Server.Management;

/// <summary>
/// Processes the management requests of an entity when they are received, and sends the responses to their reply link
/// </summary>
internal sealed class ManagementEndpoint
{
    private readonly string name;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<string, ReplyLink> replyLinks = new();

    // each of them is null when the entity doesn't support its operations
    private readonly MessageOperations? messages;
    private readonly SessionOperations? sessions;
    private readonly ScheduleOperations? schedule;

    /// <param name="queue">The queue that the clients receive from, or null for a topic</param>
    /// <param name="target">The entity that the clients send to, or null for a subscription or a dead-letter queue</param>
    public ManagementEndpoint(string name, ISessionMessageQueue? queue, IMessageTarget? target, ILoggerFactory loggerFactory)
    {
        this.name = name;
        logger = loggerFactory.CreateLogger<ManagementEndpoint>();

        var sessionQueue = queue is { RequiresSession: true } ? queue : null;
        messages = queue is null ? null : new MessageOperations(queue, sessionQueue);
        sessions = sessionQueue is null ? null : new SessionOperations(sessionQueue);
        schedule = target is null ? null : new ScheduleOperations(target);
    }

    public void OnAttachReplyLink(SendingAmqpLink link)
    {
        // the replies are sent to the link with this address
        var address = (link.Settings.Target as Target)?.Address?.ToString() ?? link.Name;

        if (!replyLinks.TryAdd(address, new ReplyLink(link)))
        {
            link.SafeClose(new AmqpException(AmqpErrorCode.NotAllowed,
                $"A link with address '{address}' already exists on '{name}'"));
            return;
        }

        link.SafeAddClosed((_, _) => replyLinks.TryRemove(address, out _));
    }

    public void OnAttachRequestLink(ReceivingAmqpLink link)
    {
        link.RegisterMessageListener(message => OnRequest(link, message));
    }

    private void OnRequest(ReceivingAmqpLink link, AmqpMessage message)
    {
        try
        {
            var replyTo = message.Properties?.ReplyTo;
            if (replyTo is null || !replyLinks.TryGetValue(replyTo.ToString() ?? "", out var replyLink))
            {
                link.RejectMessage(message, new AmqpException(AmqpErrorCode.NotAllowed,
                    $"Can't find the reply link with address '{replyTo}'"));
                return;
            }

            // the queue can keep some parts of the request, but the received buffer goes back to the pool
            var request = message.CreateStoredMessage().CreateReadableCopy();
            link.AcceptMessage(message, true);

            var response = Process(new ManagementRequest(request, replyLink.Link));
            replyLink.Send(response.ReplyTo(request).Build());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "can't process the management request received from link '{Link}' in {Name}", link.Name, name);
            link.RejectMessage(message, new AmqpException(AmqpErrorCode.InternalError, ex.Message));
        }
    }

    private ResponseMessageBuilder Process(ManagementRequest request)
    {
        try
        {
            logger.LogTrace("process management operation {Operation} in {Name}", request.Operation, name);

            return Execute(request);
        }
        catch (AmqpException ex)
        {
            logger.LogWarning("the management operation is rejected in {Name}: {Reason}", name, ex.Message);

            return ManagementError.Rejected(ex.Error.Condition, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "error in processing the management operation in {Name}", name);

            return ManagementError.Internal(ex.Message);
        }
    }

    private ResponseMessageBuilder Execute(ManagementRequest request) => request.Operation switch
    {
        ManagementConstants.Operations.RenewLockOperation =>
            messages?.RenewLocks(request) ?? NotReceivable(),
        ManagementConstants.Operations.ReceiveBySequenceNumberOperation =>
            messages?.ReceiveBySequenceNumber(request) ?? NotReceivable(),
        ManagementConstants.Operations.UpdateDispositionOperation =>
            messages?.UpdateDisposition(request) ?? NotReceivable(),
        ManagementConstants.Operations.PeekMessageOperation =>
            messages?.Peek(request) ?? NotReceivable(),

        ManagementConstants.Operations.RenewSessionLockOperation =>
            sessions?.RenewLock(request) ?? SessionsNotSupported(),
        ManagementConstants.Operations.GetSessionStateOperation =>
            sessions?.GetState(request) ?? SessionsNotSupported(),
        ManagementConstants.Operations.SetSessionStateOperation =>
            sessions?.SetState(request) ?? SessionsNotSupported(),
        ManagementConstants.Operations.GetMessageSessionsOperation =>
            sessions?.GetSessions(request) ?? SessionsNotSupported(),

        ManagementConstants.Operations.ScheduleMessageOperation =>
            schedule?.Schedule(request) ?? SchedulingNotSupported(),
        ManagementConstants.Operations.CancelScheduledMessageOperation =>
            schedule?.Cancel(request) ?? SchedulingNotSupported(),

        null => ManagementError.InvalidArgument("required `operation` parameters is missing"),
        var operation => ManagementError.InvalidArgument($"The operation `{operation}` is invalid."),
    };

    private static ResponseMessageBuilder NotReceivable() =>
        ManagementError.NotAllowed("The messages can't be received from a topic, use one of its subscriptions.");

    private static ResponseMessageBuilder SessionsNotSupported() =>
        ManagementError.NotAllowed("The operation is only supported by the entities that require sessions.");

    private static ResponseMessageBuilder SchedulingNotSupported() =>
        ManagementError.NotAllowed("The messages can only be scheduled in a queue or a topic.");

    private sealed class ReplyLink
    {
        private uint deliveryTag;

        public SendingAmqpLink Link { get; }

        public ReplyLink(SendingAmqpLink link)
        {
            Link = link;
            // nobody waits for the settlement of the responses
            link.RegisterDispositionListener(delivery =>
            {
                if (link.Settings.SettleType != SettleMode.SettleOnSend)
                {
                    link.DisposeDelivery(delivery, true, AmqpConstants.AcceptedOutcome);
                }
            });
        }

        /// <summary>
        /// The link holds the message until it gets a credit
        /// </summary>
        public void Send(AmqpMessage message)
        {
            var tag = BitConverter.GetBytes(Interlocked.Increment(ref deliveryTag));
            Link.SendMessageNoWait(message, new ArraySegment<byte>(tag), AmqpConstants.NullBinary);
        }
    }
}
