using Lazvard.Message.Amqp.Server.Constants;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// Each link locks one session and receives only its messages, in the order that they are sent
/// </summary>
public sealed class SessionSubscription : ISubscription
{
    private readonly ISessionMessageQueue messageQueue;
    private readonly ConsumerFactory consumerFactory;
    private readonly ILogger logger;
    private readonly string name;

    public string Name { get; }

    public SessionSubscription(
        TopicSubscriptionConfig config,
        ISessionMessageQueue messageQueue,
        ConsumerFactory consumerFactory,
        ILoggerFactory loggerFactory)
    {
        Name = config.Name;
        name = config.FullName;
        this.messageQueue = messageQueue;
        this.consumerFactory = consumerFactory;
        logger = loggerFactory.CreateLogger<SessionSubscription>();
    }

    // only the management links are found by their address
    public bool HasAddress(Address address) => false;

    public void Write(AmqpMessage message)
    {
        var sequenceNumber = messageQueue.Enqueue(message);
        Log.MessageWritten(logger, sequenceNumber, name);
    }

    public async Task OnAttachSendingLinkAsync(SendingAmqpLink link)
    {
        if (!SessionFilter.TryRead(link, out var sessionId))
        {
            throw new AmqpException(AmqpErrorCode.NotAllowed,
                $"It is not possible for an entity that requires sessions to create a non-sessionful message receiver. Entity: '{name}'");
        }

        // the link removes it from the settings if it's closed while waiting for a session
        var source = (Source)link.Settings.Source;

        var sessionLock = sessionId is null
            ? await AcceptNextSessionAsync(link)
            : AcceptSession(link, sessionId);

        // it runs immediately if the link is already closed
        link.SafeAddClosed((_, _) => messageQueue.ReleaseSession(sessionLock));
        sessionLock.Released.Register(() => link.SafeClose(new AmqpException(
            ManagementConstants.Errors.SessionLockLostError,
            $"The session lock was lost. Request a new session receiver. SessionId: '{sessionLock.SessionId}'")));

        SessionFilter.Write(source, sessionLock.SessionId);
        link.Settings.AddProperty(SessionConstants.LockedUntilUtc, sessionLock.LockedUntil.Ticks);

        var consumer = consumerFactory.Create(link, messageQueue, sessionLock.Signal);
        // the messages can't be sent before the attach response
        link.Opened += (_, _) => _ = Task.Run(() => DeliverMessagesAsync(consumer, sessionLock));
    }

    private SessionLock AcceptSession(SendingAmqpLink link, string sessionId)
    {
        var sessionLock = messageQueue.TryAcceptSession(sessionId, link.GetSessionHolderName(link.Name));

        ThrowIfInvalid(sessionLock);

        return sessionLock.IsSuccess
            ? sessionLock.Value
            : throw new AmqpException(ManagementConstants.Errors.SessionCannotBeLockedError,
                $"The requested session '{sessionId}' cannot be accepted. It may be locked by another receiver.");
    }

    /// <summary>
    /// There is an error only when the request is not valid, not when the session is not available
    /// </summary>
    private static void ThrowIfInvalid(Result<SessionLock> sessionLock)
    {
        if (!sessionLock.IsSuccess && !string.IsNullOrEmpty(sessionLock.Error))
        {
            throw new AmqpException(AmqpErrorCode.NotAllowed, sessionLock.Error);
        }
    }

    private async Task<SessionLock> AcceptNextSessionAsync(SendingAmqpLink link)
    {
        var timeout = link.Settings.Properties?.TryGetValue(SessionConstants.Timeout, out uint milliseconds) == true
            ? TimeSpan.FromMilliseconds(milliseconds)
            : SessionConstants.DefaultTimeout;

        var closed = new CancellationTokenSource();
        EventHandler onClosed = (_, _) => closed.Cancel();
        link.SafeAddClosed(onClosed);

        try
        {
            var sessionLock = await messageQueue.AcceptNextSessionAsync(
                link.GetSessionHolderName(link.Name), timeout, closed.Token);

            ThrowIfInvalid(sessionLock);

            return sessionLock.IsSuccess
                ? sessionLock.Value
                : throw new AmqpException(ManagementConstants.Errors.TimeoutError,
                    $"There is no available session in '{name}' to accept within the specified timeout.");
        }
        finally
        {
            link.Closed -= onClosed;
        }
    }

    private async Task DeliverMessagesAsync(Consumer consumer, SessionLock sessionLock)
    {
        try
        {
            // only this task delivers the messages of the session, so they stay in order
            while (true)
            {
                while (consumer.HasCredit && messageQueue.TryGetNext(sessionLock) is { IsSuccess: true } message)
                {
                    var result = consumer.TryToDeliver(message.Value);
                    Log.MessageDelivered(logger, message.Value.GetSequenceNumber(), consumer.LinkName, result);
                }

                await sessionLock.WaitAsync();
            }
        }
        catch (OperationCanceledException) when (sessionLock.Released.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "delivering the messages of session {SessionId} in subscription {Subscription} failed",
                sessionLock.SessionId, name);

            // the client can accept the session again
            messageQueue.ReleaseSession(sessionLock);
        }
    }
}
